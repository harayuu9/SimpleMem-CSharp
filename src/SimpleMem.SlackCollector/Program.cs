using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SimpleMem;
using SimpleMem.Configuration;
using SimpleMem.SlackCollector;

// ── 設定読み込み ──
var config = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables("SIMPLEMEM_")
    .Build();

var memOptions = new SimpleMemOptions();
config.GetSection("SimpleMem").Bind(memOptions);

var slackOptions = new SlackCollectorOptions();
config.GetSection("Slack").Bind(slackOptions);

// 環境変数フォールバック
if (string.IsNullOrEmpty(slackOptions.BotToken))
    slackOptions.BotToken = Environment.GetEnvironmentVariable("SLACK_BOT_TOKEN");

if (string.IsNullOrEmpty(memOptions.ApiKey))
    memOptions.ApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";

if (string.IsNullOrEmpty(memOptions.GeminiApiKey))
    memOptions.GeminiApiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");

// ── コマンドライン引数 ──
var clearDb = args.Contains("--clear");
var daysOverride = GetArgValue(args, "--days");
var channelsOverride = GetArgValue(args, "--channels");

if (daysOverride is not null && int.TryParse(daysOverride, out var days))
    slackOptions.DaysToLookBack = days;

if (channelsOverride is not null)
    slackOptions.ChannelFilter = channelsOverride.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

// ── バリデーション ──
if (string.IsNullOrEmpty(slackOptions.BotToken))
{
    Console.Error.WriteLine("Error: Slack Bot Token が必要です。appsettings.json の Slack:BotToken か環境変数 SLACK_BOT_TOKEN を設定してください。");
    return 1;
}

if (string.IsNullOrEmpty(memOptions.ApiKey) && memOptions.LlmProvider == LlmProvider.OpenAi)
{
    Console.Error.WriteLine("Error: API key が必要です。appsettings.json か環境変数 OPENAI_API_KEY を設定してください。");
    return 1;
}

// ── ロギング ──
using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddConsole();
    builder.SetMinimumLevel(LogLevel.Information);
});

var logger = loggerFactory.CreateLogger("SlackCollector");

// ── Graceful shutdown ──
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
    logger.LogInformation("シャットダウン要求を受け取りました...");
};

try
{
    Console.WriteLine("============================================================");
    Console.WriteLine("SimpleMem Slack Collector");
    Console.WriteLine($"  対象期間: 過去 {slackOptions.DaysToLookBack} 日間");
    Console.WriteLine($"  チャンネルフィルタ: {(slackOptions.ChannelFilter.Count > 0 ? string.Join(", ", slackOptions.ChannelFilter) : "全可視チャンネル")}");
    Console.WriteLine($"  DB: {memOptions.DatabasePath}");
    Console.WriteLine("============================================================");

    // SimpleMem システム初期化
    await using var system = await SimpleMemSystem.CreateAsync(memOptions, clearDb, loggerFactory, cts.Token);

    // Slack クライアント初期化
    using var slack = new SlackClient(slackOptions.BotToken, logger);

    // 増分状態ロード
    var state = CollectorState.Load(slackOptions.StatePath);

    // カットオフタイムスタンプ（Unix秒）
    var cutoff = DateTimeOffset.UtcNow.AddDays(-slackOptions.DaysToLookBack);
    var cutoffTs = cutoff.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    // カットオフより古い処理済みキーを削除（state ファイル肥大化防止）
    state.PurgeOldKeys(cutoffTs);

    var totalMessages = 0;
    var totalChannels = 0;
    var channelFilter = slackOptions.ChannelFilter
        .Select(c => c.TrimStart('#'))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ── チャンネルループ ──
    await foreach (var channel in slack.ListChannelsAsync(cts.Token))
    {
        if (channelFilter.Count > 0 && !channelFilter.Contains(channel.Name))
            continue;

        logger.LogInformation("チャンネル処理開始: #{Channel} ({Id})", channel.Name, channel.Id);

        // 常に cutoffTs から取得し、重複は IsProcessed() で弾く
        // （DaysToLookBack を広げたときに古いメッセージも取得できるようにするため）
        var oldest = cutoffTs;
        var maxTs = state.LastTimestampPerChannel.TryGetValue(channel.Id, out var lastTs) ? lastTs : oldest;

        try
        {
            // ── Phase 1: Slack からメッセージを一括収集（重複スキップ） ──
            var channelDialogues = new List<SimpleMem.Models.Dialogue>();
            var collectedTimestamps = new List<string>();
            var dialogueId = 0;
            var skippedDuplicates = 0;

            await foreach (var msg in slack.GetChannelHistoryAsync(channel.Id, oldest, null, cts.Token))
            {
                cts.Token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(msg.Text))
                    continue;

                if (!slackOptions.IncludeBotMessages && msg.BotId is not null && msg.User is null)
                    continue;

                // 処理済みメッセージをスキップ
                if (state.IsProcessed(channel.Id, msg.Ts))
                {
                    skippedDuplicates++;
                    // maxTs は更新（state の oldest 計算に必要）
                    if (string.Compare(msg.Ts, maxTs, StringComparison.Ordinal) > 0)
                        maxTs = msg.Ts;
                    continue;
                }

                var speaker = msg.User is not null
                    ? await slack.ResolveUserNameAsync(msg.User, cts.Token)
                    : msg.BotId ?? "unknown";

                channelDialogues.Add(new SimpleMem.Models.Dialogue(
                    dialogueId++, speaker, $"[#{channel.Name}] {msg.Text}", SlackTsToIso8601(msg.Ts)));
                collectedTimestamps.Add(msg.Ts);

                if (string.Compare(msg.Ts, maxTs, StringComparison.Ordinal) > 0)
                    maxTs = msg.Ts;

                // スレッド返信の取得
                if (msg.ReplyCount is > 0 && msg.ThreadTs == msg.Ts)
                {
                    await foreach (var reply in slack.GetThreadRepliesAsync(channel.Id, msg.Ts, cts.Token))
                    {
                        cts.Token.ThrowIfCancellationRequested();

                        if (string.IsNullOrWhiteSpace(reply.Text))
                            continue;

                        if (!slackOptions.IncludeBotMessages && reply.BotId is not null && reply.User is null)
                            continue;

                        if (state.IsProcessed(channel.Id, reply.Ts))
                        {
                            skippedDuplicates++;
                            continue;
                        }

                        var replySpeaker = reply.User is not null
                            ? await slack.ResolveUserNameAsync(reply.User, cts.Token)
                            : reply.BotId ?? "unknown";

                        channelDialogues.Add(new SimpleMem.Models.Dialogue(
                            dialogueId++, replySpeaker, $"[#{channel.Name} thread] {reply.Text}", SlackTsToIso8601(reply.Ts)));
                        collectedTimestamps.Add(reply.Ts);

                        if (string.Compare(reply.Ts, maxTs, StringComparison.Ordinal) > 0)
                            maxTs = reply.Ts;
                    }
                }
            }

            if (skippedDuplicates > 0)
                logger.LogInformation("  #{Channel}: {Count} 件の処理済みメッセージをスキップ", channel.Name, skippedDuplicates);

            // ── Phase 2: 一括で SimpleMem に投入（並列処理パス発動） ──
            if (channelDialogues.Count > 0)
            {
                logger.LogInformation("  #{Channel}: {Count} メッセージ収集完了 → メモリ構築開始", channel.Name, channelDialogues.Count);
                await system.AddDialoguesAsync(channelDialogues, cts.Token);

                // 処理成功後にのみ処理済みマークをつける
                state.MarkProcessed(channel.Id, collectedTimestamps);
            }

            // チャンネル完了 → 状態保存
            state.LastTimestampPerChannel[channel.Id] = maxTs;
            state.Save(slackOptions.StatePath);

            totalMessages += channelDialogues.Count;
            totalChannels++;
            logger.LogInformation("  #{Channel}: {Count} メッセージ処理完了", channel.Name, channelDialogues.Count);
        }
        catch (OperationCanceledException)
        {
            // state は更新しない → 次回実行時にこのチャンネルを再取得（ロスト防止）
            logger.LogWarning("  #{Channel}: キャンセルされました。このチャンネルは次回再取得されます。", channel.Name);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "チャンネル #{Channel} の処理中にエラーが発生しました。スキップします。", channel.Name);
        }
    }

    // ── ファイナライズ ──
    logger.LogInformation("メモリ構築中...");
    await system.FinalizeAsync(cts.Token);
    await system.OptimizeAsync(cts.Token);

    Console.WriteLine("============================================================");
    Console.WriteLine($"完了: {totalChannels} チャンネル, {totalMessages} メッセージを処理しました");
    Console.WriteLine("============================================================");

    return 0;
}
catch (OperationCanceledException)
{
    logger.LogInformation("処理がキャンセルされました。状態は保存済みです。");
    return 130;
}
catch (Exception ex)
{
    logger.LogCritical(ex, "予期しないエラーが発生しました");
    return 1;
}

// ── ヘルパー ──

static string SlackTsToIso8601(string ts)
{
    var seconds = double.Parse(ts, CultureInfo.InvariantCulture);
    var dto = DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
    return dto.ToString("yyyy-MM-ddTHH:mm:sszzz");
}

static string? GetArgValue(string[] arguments, string name)
{
    var index = Array.IndexOf(arguments, name);
    return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
}

// ── オプションクラス ──

namespace SimpleMem.SlackCollector
{
    internal sealed class SlackCollectorOptions
    {
        public string? BotToken { get; set; }
        public int DaysToLookBack { get; set; } = 7;
        public List<string> ChannelFilter { get; set; } = [];
        public string StatePath { get; set; } = "./collector-state.json";
        public bool IncludeBotMessages { get; set; }
    }
}
