using System.ClientModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using ChatMessage = SimpleMem.Abstractions.ChatMessage;

namespace SimpleMem.Services;

/// <summary>
/// OpenAI .NET SDKを使用した統合LLMクライアント。
/// </summary>
public sealed class LlmClient : ILlmClient
{
    private readonly ChatClient _chatClient;
    private readonly SimpleMemOptions _options;
    private readonly ILogger<LlmClient> _logger;

    public LlmClient(SimpleMemOptions options, ILogger<LlmClient> logger)
    {
        _options = options;
        _logger = logger;

        var credential = new ApiKeyCredential(options.ApiKey);
        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrEmpty(options.BaseUrl))
        {
            clientOptions.Endpoint = new Uri(options.BaseUrl);
            _logger.LogInformation("Using custom OpenAI base URL: {BaseUrl}", options.BaseUrl);
        }

        var client = new OpenAIClient(credential, clientOptions);
        _chatClient = client.GetChatClient(options.LlmModel);
    }

    public async Task<string> ChatCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        float temperature = 0.2f,
        bool useJsonFormat = false,
        CancellationToken ct = default)
    {
        var chatMessages = new List<OpenAI.Chat.ChatMessage>();
        foreach (var msg in messages)
        {
            chatMessages.Add(msg.Role.ToLowerInvariant() switch
            {
                "system" => new SystemChatMessage(msg.Content),
                "user" => new UserChatMessage(msg.Content),
                "assistant" => new AssistantChatMessage(msg.Content),
                _ => new UserChatMessage(msg.Content)
            });
        }

        var completionOptions = new ChatCompletionOptions
        {
            Temperature = temperature,
        };

        if (useJsonFormat || _options.UseJsonFormat)
        {
            completionOptions.ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat();
        }

        // Qwen API 検出: dashscope.aliyuncs.com の場合 enable_thinking を設定
        var isQwenApi = !string.IsNullOrEmpty(_options.BaseUrl) && _options.BaseUrl.Contains("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase);

        if (isQwenApi)
        {
            var enableThinking = _options.UseStreaming && _options.EnableThinking && !useJsonFormat;
#pragma warning disable SCME0001 // Patch is experimental but needed for Qwen enable_thinking
            completionOptions.Patch.Set("$.enable_thinking"u8, enableThinking);
#pragma warning restore SCME0001
        }

        const int maxRetries = 3;
        Exception? lastException = null;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                if (_options.UseStreaming)
                {
                    return await HandleStreamingResponseAsync(chatMessages, completionOptions, ct);
                }
                else
                {
                    var response = await _chatClient.CompleteChatAsync(chatMessages, completionOptions, ct);
                    return response.Value.Content[0].Text;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < maxRetries - 1)
                {
                    var waitTime = 1 << attempt; // 1s, 2s, 4s
                    _logger.LogWarning("LLM API call failed (attempt {Attempt}/{Max}): {Error}. Retrying in {Wait}s...", attempt + 1, maxRetries, ex.Message, waitTime);
                    await Task.Delay(TimeSpan.FromSeconds(waitTime), ct);
                }
                else
                {
                    _logger.LogError("LLM API call failed after {Max} attempts: {Error}", maxRetries, ex.Message);
                }
            }
        }

        throw lastException!;
    }

    private async Task<string> HandleStreamingResponseAsync(
        List<OpenAI.Chat.ChatMessage> messages,
        ChatCompletionOptions options,
        CancellationToken ct)
    {
        var fullContent = new List<string>();
        await foreach (var update in _chatClient.CompleteChatStreamingAsync(messages, options, ct))
        {
            foreach (var part in update.ContentUpdate)
            {
                if (part.Text is not null)
                {
                    fullContent.Add(part.Text);
                }
            }
        }
        return string.Join("", fullContent);
    }

    public T ExtractJson<T>(string text) => JsonExtractor.Extract<T>(text);

    public JsonElement ExtractJson(string text) => JsonExtractor.Extract(text);
}
