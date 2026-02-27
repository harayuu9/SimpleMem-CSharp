namespace SimpleMem.Abstractions;

/// <summary>
/// Embeddingモデルの抽象化インターフェース。
/// </summary>
public interface IEmbeddingModel
{
    /// <summary>ベクトルの次元数。</summary>
    int Dimension { get; }

    /// <summary>単一テキストをベクトルにエンコードする。</summary>
    Task<float[]> EncodeAsync(string text, bool isQuery = false, CancellationToken ct = default);

    /// <summary>複数テキストをバッチでベクトルにエンコードする。</summary>
    Task<float[][]> EncodeBatchAsync(IReadOnlyList<string> texts, bool isQuery = false, CancellationToken ct = default);
}
