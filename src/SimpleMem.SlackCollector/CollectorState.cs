using System.Text.Json;

namespace SimpleMem.SlackCollector;

internal sealed class CollectorState
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public Dictionary<string, string> LastTimestampPerChannel { get; set; } = new();

    /// <summary>
    /// 処理済みメッセージの Slack ts を保持（チャンネルID:ts 形式）。
    /// 途中中断→再実行時の重複投入を防止する。
    /// </summary>
    public HashSet<string> ProcessedMessageKeys { get; set; } = [];

    public string MakeKey(string channelId, string ts) => $"{channelId}:{ts}";

    public bool IsProcessed(string channelId, string ts) => ProcessedMessageKeys.Contains(MakeKey(channelId, ts));

    public void MarkProcessed(string channelId, IEnumerable<string> timestamps)
    {
        foreach (var ts in timestamps)
            ProcessedMessageKeys.Add(MakeKey(channelId, ts));
    }

    /// <summary>
    /// 指定日数より古い処理済みキーを削除（state ファイル肥大化防止）。
    /// </summary>
    public void PurgeOldKeys(string cutoffTs)
    {
        ProcessedMessageKeys.RemoveWhere(key =>
        {
            var colonIdx = key.LastIndexOf(':');
            if (colonIdx < 0) return true;
            var ts = key[(colonIdx + 1)..];
            return string.Compare(ts, cutoffTs, StringComparison.Ordinal) < 0;
        });
    }

    public static CollectorState Load(string path)
    {
        if (!File.Exists(path))
            return new CollectorState();

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<CollectorState>(json, JsonOptions) ?? new CollectorState();
    }

    public void Save(string path)
    {
        var json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(path, json);
    }
}
