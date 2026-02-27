namespace SimpleMem.Models;

/// <summary>
/// メモリユニット - マルチビューインデックスで索引化された自己完結型エントリ (Section 3.1)
/// インデックス: I(m_k) = {s_k (セマンティック), l_k (レキシカル), r_k (シンボリック)}
/// </summary>
public sealed record MemoryEntry
{
    public string EntryId { get; init; } = Guid.NewGuid().ToString();

    /// <summary>
    /// [セマンティック層] 共参照解消・絶対時刻変換済みの自己完結型事実文。
    /// </summary>
    public required string LosslessRestatement { get; init; }

    /// <summary>
    /// [レキシカル層] BM25スタイルの完全一致検索用コアキーワード。
    /// </summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>
    /// [シンボリック層] ISO 8601形式の標準化時刻。
    /// </summary>
    public string? Timestamp { get; init; }

    /// <summary>
    /// [シンボリック層] 自然言語での場所記述。
    /// </summary>
    public string? Location { get; init; }

    /// <summary>
    /// [シンボリック層] 抽出された人物名のリスト。
    /// </summary>
    public IReadOnlyList<string> Persons { get; init; } = [];

    /// <summary>
    /// [シンボリック層] 抽出されたエンティティ（企業、製品など）のリスト。
    /// </summary>
    public IReadOnlyList<string> Entities { get; init; } = [];

    /// <summary>
    /// LLMが要約したトピックフレーズ。
    /// </summary>
    public string? Topic { get; init; }
}
