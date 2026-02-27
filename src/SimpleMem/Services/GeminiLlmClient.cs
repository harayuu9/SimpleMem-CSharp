using System.Text.Json;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using ChatMessage = SimpleMem.Abstractions.ChatMessage;

namespace SimpleMem.Services;

/// <summary>
/// Google Gemini APIを使用したLLMクライアント。
/// </summary>
public sealed class GeminiLlmClient : ILlmClient
{
    private readonly Client _client;
    private readonly SimpleMemOptions _options;
    private readonly ILogger<GeminiLlmClient> _logger;

    public GeminiLlmClient(SimpleMemOptions options, ILogger<GeminiLlmClient> logger)
    {
        _options = options;
        _logger = logger;

        var apiKey = !string.IsNullOrEmpty(options.GeminiApiKey) ? options.GeminiApiKey : options.ApiKey;
        _client = new Client(apiKey: apiKey);

        _logger.LogInformation("Gemini LLM client initialized: {Model}", options.LlmModel);
    }

    public async Task<string> ChatCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        float temperature = 0.2f,
        bool useJsonFormat = false,
        CancellationToken ct = default)
    {
        // システムメッセージを抽出し、残りをContent形式に変換
        Content? systemInstruction = null;
        var contents = new List<Content>();

        foreach (var msg in messages)
        {
            if (msg.Role.Equals("system", StringComparison.OrdinalIgnoreCase))
            {
                // 複数のsystemメッセージがある場合は連結
                if (systemInstruction is null)
                {
                    systemInstruction = new Content
                    {
                        Parts = [new Part { Text = msg.Content }]
                    };
                }
                else
                {
                    systemInstruction.Parts!.Add(new Part { Text = msg.Content });
                }
            }
            else
            {
                var role = msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user";
                contents.Add(new Content
                {
                    Role = role,
                    Parts = [new Part { Text = msg.Content }]
                });
            }
        }

        var config = new GenerateContentConfig
        {
            Temperature = temperature,
            SystemInstruction = systemInstruction,
        };

        if (useJsonFormat || _options.UseJsonFormat)
        {
            config.ResponseMimeType = "application/json";
        }

        const int maxRetries = 3;
        Exception? lastException = null;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                if (_options.UseStreaming)
                {
                    return await HandleStreamingResponseAsync(contents, config, ct);
                }
                else
                {
                    var response = await _client.Models.GenerateContentAsync(
                        model: _options.LlmModel,
                        contents: contents,
                        config: config,
                        cancellationToken: ct);
                    return response.Candidates![0].Content!.Parts![0].Text!;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < maxRetries - 1)
                {
                    var waitTime = 1 << attempt; // 1s, 2s, 4s
                    _logger.LogWarning("Gemini API call failed (attempt {Attempt}/{Max}): {Error}. Retrying in {Wait}s...",
                        attempt + 1, maxRetries, ex.Message, waitTime);
                    await Task.Delay(TimeSpan.FromSeconds(waitTime), ct);
                }
                else
                {
                    _logger.LogError("Gemini API call failed after {Max} attempts: {Error}", maxRetries, ex.Message);
                }
            }
        }

        throw lastException!;
    }

    private async Task<string> HandleStreamingResponseAsync(
        List<Content> contents,
        GenerateContentConfig config,
        CancellationToken ct)
    {
        var fullContent = new List<string>();
        await foreach (var chunk in _client.Models.GenerateContentStreamAsync(
            model: _options.LlmModel,
            contents: contents,
            config: config,
            cancellationToken: ct))
        {
            if (chunk.Candidates is { Count: > 0 } &&
                chunk.Candidates[0].Content?.Parts is { Count: > 0 })
            {
                var text = chunk.Candidates[0].Content!.Parts![0].Text;
                if (text is not null)
                {
                    fullContent.Add(text);
                }
            }
        }

        return string.Join("", fullContent);
    }

    public T ExtractJson<T>(string text) => JsonExtractor.Extract<T>(text);

    public JsonElement ExtractJson(string text) => JsonExtractor.Extract(text);
}
