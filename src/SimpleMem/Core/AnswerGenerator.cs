using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using SimpleMem.Models;

namespace SimpleMem.Core;

/// <summary>
/// 回答ジェネレーター - 検索結果コンテキストからの最終合成 (Section 3.3)。
/// C_q = R_sem ∪ R_lex ∪ R_sym から回答を生成する。
/// </summary>
public sealed class AnswerGenerator(
    ILlmClient llmClient,
    SimpleMemOptions options,
    ILogger<AnswerGenerator> logger)
{
    public async Task<string> GenerateAnswerAsync(
        string query,
        IReadOnlyList<MemoryEntry> contexts,
        CancellationToken ct = default)
    {
        if (contexts.Count == 0)
            return "No relevant information found";

        var contextStr = FormatContexts(contexts);
        var prompt = BuildAnswerPrompt(query, contextStr);

        var systemMessage = string.IsNullOrWhiteSpace(options.SystemPrompt)
            ? "You are a professional Q&A assistant. Extract concise answers from context. You must output valid JSON format."
            : $"{options.SystemPrompt}\n\nYou must output valid JSON format.";

        var messages = new List<ChatMessage>
        {
            new("system", systemMessage),
            new("user", prompt)
        };

        const int maxRetries = 3;
        string? response = null;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                response = await llmClient.ChatCompletionAsync(messages, temperature: 0.1f,
                    useJsonFormat: options.UseJsonFormat, ct: ct);

                var result = llmClient.ExtractJson(response);
                if (result.TryGetProperty("answer", out var answer))
                    return answer.GetString() ?? response.Trim();
                return response.Trim();
            }
            catch (Exception ex)
            {
                if (attempt < maxRetries - 1)
                {
                    logger.LogWarning("Answer generation attempt {Attempt}/{Max} failed: {Error}. Retrying...",
                        attempt + 1, maxRetries, ex.Message);
                }
                else
                {
                    logger.LogWarning("Failed to parse JSON response after {Max} attempts: {Error}",
                        maxRetries, ex.Message);
                    if (response is not null)
                        return response.Trim();
                    return "Failed to generate answer";
                }
            }
        }

        return "Failed to generate answer";
    }

    /// <summary>
    /// 会話モード - キャラクターとして自然に応答する。記憶があれば参考にする。
    /// </summary>
    public async Task<string> GenerateChatResponseAsync(
        string query,
        IReadOnlyList<MemoryEntry> contexts,
        CancellationToken ct = default)
    {
        var systemMessage = string.IsNullOrWhiteSpace(options.SystemPrompt)
            ? "You are a friendly conversational assistant."
            : options.SystemPrompt;

        systemMessage += $"\n\n現在の日時: {DateTime.Now:yyyy年M月d日(ddd) HH:mm}";

        if (contexts.Count > 0)
        {
            var contextStr = FormatContexts(contexts);
            systemMessage += $"""


                以下はあなたの記憶です。会話に関連する場合は自然に活用してください。関連しない場合は無視して構いません。

                {contextStr}
                """;
        }

        var messages = new List<ChatMessage>
        {
            new("system", systemMessage),
            new("user", query)
        };

        var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.7f,
            useJsonFormat: false, ct: ct);

        return response.Trim();
    }

    private static string FormatContexts(IReadOnlyList<MemoryEntry> contexts)
    {
        var parts = new List<string>();
        for (var i = 0; i < contexts.Count; i++)
        {
            var entry = contexts[i];
            var lines = new List<string>
            {
                $"[Context {i + 1}]",
                $"Content: {entry.LosslessRestatement}"
            };

            if (entry.Timestamp is not null)
                lines.Add($"Time: {entry.Timestamp}");
            if (entry.Location is not null)
                lines.Add($"Location: {entry.Location}");
            if (entry.Persons.Count > 0)
                lines.Add($"Persons: {string.Join(", ", entry.Persons)}");
            if (entry.Entities.Count > 0)
                lines.Add($"Related Entities: {string.Join(", ", entry.Entities)}");
            if (entry.Topic is not null)
                lines.Add($"Topic: {entry.Topic}");

            parts.Add(string.Join("\n", lines));
        }
        return string.Join("\n\n", parts);
    }

    private static string BuildAnswerPrompt(string query, string contextStr)
    {
        return $$"""
            Answer the user's question based on the provided context.

            User Question: {{query}}

            Relevant Context:
            {{contextStr}}

            Requirements:
            1. First, think through the reasoning process
            2. Then provide a very CONCISE answer (short phrase about core information)
            3. Answer must be based ONLY on the provided context
            4. All dates in the response must be formatted as 'DD Month YYYY' but you can output more or less details if needed
            5. Return your response in JSON format

            Output Format:
            ```json
            {
              "reasoning": "Brief explanation of your thought process",
              "answer": "Concise answer in a short phrase"
            }
            ```

            Example:
            Question: "When will they meet?"
            Context: "Alice suggested meeting Bob at 2025-11-16T14:00:00..."

            Output:
            ```json
            {
              "reasoning": "The context explicitly states the meeting time as 2025-11-16T14:00:00",
              "answer": "16 November 2025 at 2:00 PM"
            }
            ```

            Now answer the question. Return ONLY the JSON, no other text.
            """;
    }
}
