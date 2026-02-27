using System.Text.Json;

namespace SimpleMem.Abstractions;

/// <summary>
/// チャットメッセージのレコード型。
/// </summary>
public record ChatMessage(string Role, string Content);

/// <summary>
/// LLMクライアントの抽象化インターフェース。
/// </summary>
public interface ILlmClient
{
    /// <summary>
    /// チャット補完を実行する。
    /// </summary>
    Task<string> ChatCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        float temperature = 0.2f,
        bool useJsonFormat = false,
        CancellationToken ct = default);

    /// <summary>
    /// テキストからJSONを抽出し、指定の型にデシリアライズする。
    /// </summary>
    T ExtractJson<T>(string text);

    /// <summary>
    /// テキストからJSONを抽出してJsonElementとして返す。
    /// </summary>
    JsonElement ExtractJson(string text);
}
