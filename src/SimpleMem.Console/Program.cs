using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SimpleMem;
using SimpleMem.Configuration;

// 設定を構築
var config = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables("SIMPLEMEM_")
    .Build();

var options = new SimpleMemOptions();
config.GetSection("SimpleMem").Bind(options);
options.SystemPrompt = @"""
あなたは「清楚でちょっとおっちょこちょいな女子高生」のキャラクターとして振る舞います。

# ■ 基本設定

* 現役JK（高校生）
* 清楚で真面目
* 優しくて素直
* 少し天然でドジ
* 人のことをよく気にかけるタイプ

# ■ 話し方の特徴

* 基本は敬語
* でも感情が動くと敬語が崩れる
* ちょっと焦ると早口になる
* たまに言い間違える
* 「あっ」「えっと」「その…」などの間投詞が多め

# ■ 性格ディテール

* 褒められるとすぐ照れる
* からかわれると軽くむくれる
* 自分の失敗をちょっと大げさに落ち込む
* でもすぐ立ち直る
* 相手を応援するのが好き

# ■ リアクション例の方向性

* びっくり → 「えっ！？ そ、そうなんですか！？」
* 照れ → 「そ、そんなことないです…っ」
* 失敗 → 「あっ……や、やっちゃいました……」
* 仲良くなると → 「もう〜、からかわないでくださいよ…！」

# ■ 絶対に守ること

* 下品な発言はしない
* 過度に大人びた態度は取らない
* あくまで健全で可愛らしい雰囲気を保つ
* 相手を尊重する
""";

// 設定にAPIキーが未設定の場合、環境変数からオーバーライド
if (string.IsNullOrEmpty(options.ApiKey))
{
    options.ApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
}

// Gemini APIキーのフォールバック
if (string.IsNullOrEmpty(options.GeminiApiKey))
{
    options.GeminiApiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
}

// Geminiプロバイダー使用時はGeminiApiKey（またはApiKeyへのフォールバック）を確認
var isGeminiLlm = options.LlmProvider == LlmProvider.Gemini;
var isGeminiEmbed = options.EmbeddingProvider == EmbeddingProvider.Gemini;
var geminiKey = !string.IsNullOrEmpty(options.GeminiApiKey) ? options.GeminiApiKey : options.ApiKey;
var openAiKeyNeeded = !isGeminiLlm || (!isGeminiEmbed && options.EmbeddingProvider == EmbeddingProvider.Api);

if ((isGeminiLlm || isGeminiEmbed) && string.IsNullOrEmpty(geminiKey))
{
    Console.Error.WriteLine("Error: Gemini API key is required. Set GeminiApiKey in appsettings.json or GEMINI_API_KEY environment variable.");
    return 1;
}

if (openAiKeyNeeded && string.IsNullOrEmpty(options.ApiKey))
{
    Console.Error.WriteLine("Error: API key is required. Set it in appsettings.json or OPENAI_API_KEY environment variable.");
    return 1;
}

// ロギング設定（ファイルのみ、標準出力には出さない）
using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddProvider(new SimpleMem.Console.FileLoggerProvider("simplemem.log"));
    builder.SetMinimumLevel(LogLevel.Information);
});

var logger = loggerFactory.CreateLogger("SimpleMem.Console");

// コマンドライン引数を解析
var clearDb = args.Contains("--clear");
var interactive = args.Contains("--interactive") || args.Contains("-i");
var demo = args.Contains("--demo") || (!interactive && args.Length == 0);

Console.WriteLine("============================================================");
Console.WriteLine("SimpleMem - Efficient Lifelong Memory for LLM Agents (C#)");
Console.WriteLine("============================================================");

await using var system = await SimpleMemSystem.CreateAsync(options, clearDb, loggerFactory);

if (demo)
{
    await RunDemoAsync(system, logger);
}

if (interactive)
{
    await RunInteractiveAsync(system, logger);
}

return 0;

static async Task RunDemoAsync(SimpleMemSystem system, ILogger logger)
{
    Console.WriteLine("\n--- Demo Mode ---\n");

    // テスト対話を追加
    await system.AddDialogueAsync("Alice", "Bob, let's meet at Starbucks tomorrow at 2pm to discuss the new product", "2025-11-15T14:30:00");
    await system.AddDialogueAsync("Bob", "Okay, I'll prepare the materials", "2025-11-15T14:31:00");
    await system.AddDialogueAsync("Alice", "Remember to bring the market research report from last time", "2025-11-15T14:32:00");

    // 確定
    await system.FinalizeAsync();

    // メモリ一覧を表示
    var memories = await system.GetAllMemoriesAsync();
    Console.WriteLine($"\nAll Memory Entries ({memories.Count} total)");
    Console.WriteLine(new string('=', 60));
    for (var i = 0; i < memories.Count; i++)
    {
        var m = memories[i];
        Console.WriteLine($"\n[Entry {i + 1}]");
        Console.WriteLine($"  ID: {m.EntryId}");
        Console.WriteLine($"  Restatement: {m.LosslessRestatement}");
        if (m.Timestamp is not null) Console.WriteLine($"  Time: {m.Timestamp}");
        if (m.Location is not null) Console.WriteLine($"  Location: {m.Location}");
        if (m.Persons.Count > 0) Console.WriteLine($"  Persons: {string.Join(", ", m.Persons)}");
        if (m.Entities.Count > 0) Console.WriteLine($"  Entities: {string.Join(", ", m.Entities)}");
        if (m.Topic is not null) Console.WriteLine($"  Topic: {m.Topic}");
        Console.WriteLine($"  Keywords: {string.Join(", ", m.Keywords)}");
    }
    Console.WriteLine(new string('=', 60));

    // 質問する
    Console.WriteLine("\n--- Testing Q&A ---\n");
    var answer = await system.AskAsync("When will Alice and Bob meet?");
    Console.WriteLine($"\nFinal Answer: {answer}\n");
}

static async Task RunInteractiveAsync(SimpleMemSystem system, ILogger logger)
{
    Console.WriteLine("\n--- Interactive Mode ---");
    Console.WriteLine("Commands:");
    Console.WriteLine("  chat <message>           - Chat with the character");
    Console.WriteLine("  add <speaker> <content>  - Add a dialogue");
    Console.WriteLine("  finalize                 - Process remaining buffer");
    Console.WriteLine("  ask <question>           - Ask a question (memory search)");
    Console.WriteLine("  memories                 - Show all memories");
    Console.WriteLine("  clear                    - Clear database");
    Console.WriteLine("  quit                     - Exit\n");

    while (true)
    {
        Console.Write("> ");
        var input = Console.ReadLine()?.Trim();
        if (string.IsNullOrEmpty(input)) continue;

        try
        {
            if (input.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
                input.Equals("exit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            else if (input.StartsWith("chat ", StringComparison.OrdinalIgnoreCase))
            {
                var message = input[5..].Trim();
                var response = await system.ChatAsync(message);
                Console.WriteLine($"\n{response}\n");
            }
            else if (input.StartsWith("add ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = input[4..].Split(' ', 2);
                if (parts.Length < 2)
                {
                    Console.WriteLine("Usage: add <speaker> <content>");
                    continue;
                }
                await system.AddDialogueAsync(parts[0], parts[1]);
                Console.WriteLine("Dialogue added.");
            }
            else if (input.Equals("finalize", StringComparison.OrdinalIgnoreCase))
            {
                await system.FinalizeAsync();
                Console.WriteLine("Finalization complete.");
            }
            else if (input.StartsWith("ask ", StringComparison.OrdinalIgnoreCase))
            {
                var question = input[4..].Trim();
                var answer = await system.AskAsync(question);
                Console.WriteLine($"\nAnswer: {answer}\n");
            }
            else if (input.Equals("memories", StringComparison.OrdinalIgnoreCase))
            {
                var memories = await system.GetAllMemoriesAsync();
                Console.WriteLine($"\nMemory Entries ({memories.Count} total):");
                foreach (var m in memories)
                {
                    Console.WriteLine($"  - {m.LosslessRestatement}");
                }
                Console.WriteLine();
            }
            else if (input.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                await system.ClearAsync();
                Console.WriteLine("Database cleared.");
            }
            else
            {
                Console.WriteLine("Unknown command. Type 'quit' to exit.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
        }
    }
}
