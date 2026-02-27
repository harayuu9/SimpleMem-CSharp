namespace SimpleMem.Models;

/// <summary>
/// 元の対話エントリ。
/// </summary>
public sealed record Dialogue(int DialogueId, string Speaker, string Content, string? Timestamp = null)
{
    public override string ToString()
    {
        var timeStr = Timestamp is not null ? $"[{Timestamp}] " : "";
        return $"{timeStr}{Speaker}: {Content}";
    }
}
