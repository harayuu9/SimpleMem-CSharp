using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;

namespace SimpleMem.Services;

/// <summary>
/// Google Gemini APIを使用したエンベディングモデル。
/// </summary>
public sealed class GeminiEmbeddingModel : IEmbeddingModel
{
    private readonly Client _client;
    private readonly string _model;
    private readonly ILogger<GeminiEmbeddingModel> _logger;

    public int Dimension { get; }

    public GeminiEmbeddingModel(SimpleMemOptions options, ILogger<GeminiEmbeddingModel> logger)
    {
        _logger = logger;
        Dimension = options.EmbeddingDimension;
        _model = options.EmbeddingModel;

        var apiKey = !string.IsNullOrEmpty(options.GeminiApiKey) ? options.GeminiApiKey : options.ApiKey;
        _client = new Client(apiKey: apiKey);

        _logger.LogInformation("Gemini Embedding model initialized: {Model} (dim={Dimension})", _model, Dimension);
    }

    public async Task<float[]> EncodeAsync(string text, bool isQuery = false, CancellationToken ct = default)
    {
        var config = new EmbedContentConfig
        {
            TaskType = isQuery ? "RETRIEVAL_QUERY" : "RETRIEVAL_DOCUMENT",
            OutputDimensionality = Dimension,
        };

        var response = await _client.Models.EmbedContentAsync(
            model: _model,
            contents: text,
            config: config,
            cancellationToken: ct);

        return response.Embeddings![0].Values!.Select(d => (float)d).ToArray();
    }

    public async Task<float[][]> EncodeBatchAsync(IReadOnlyList<string> texts, bool isQuery = false, CancellationToken ct = default)
    {
        // Gemini EmbedContent APIは単一テキストのみ受け付けるため、並列呼び出しでバッチ処理
        var tasks = texts.Select(text => EncodeAsync(text, isQuery, ct));
        return await Task.WhenAll(tasks);
    }
}
