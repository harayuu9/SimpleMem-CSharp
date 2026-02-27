using System.ClientModel;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Embeddings;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;

namespace SimpleMem.Services;

/// <summary>
/// OpenAI互換APIエンベディングモデルの実装。
/// </summary>
public sealed class ApiEmbeddingModel : IEmbeddingModel
{
    private readonly EmbeddingClient _client;
    private readonly ILogger<ApiEmbeddingModel> _logger;

    public int Dimension { get; }

    public ApiEmbeddingModel(SimpleMemOptions options, ILogger<ApiEmbeddingModel> logger)
    {
        _logger = logger;
        Dimension = options.EmbeddingDimension;

        var apiKey = string.IsNullOrEmpty(options.EmbeddingApiKey) ? options.ApiKey : options.EmbeddingApiKey;
        var credential = new ApiKeyCredential(apiKey);

        var clientOptions = new OpenAIClientOptions();
        var baseUrl =  string.IsNullOrEmpty(options.EmbeddingBaseUrl) ? options.BaseUrl : options.EmbeddingBaseUrl;
        if (!string.IsNullOrEmpty(baseUrl))
        {
            clientOptions.Endpoint = new Uri(baseUrl);
        }

        var client = new OpenAIClient(credential, clientOptions);
        _client = client.GetEmbeddingClient(options.EmbeddingModel);

        _logger.LogInformation("API Embedding model initialized: {Model} (dim={Dimension})", options.EmbeddingModel, Dimension);
    }

    public async Task<float[]> EncodeAsync(string text, bool isQuery = false, CancellationToken ct = default)
    {
        var options = new EmbeddingGenerationOptions
        {
            Dimensions = Dimension
        };
        var response = await _client.GenerateEmbeddingAsync(text, options, ct);
        return response.Value.ToFloats().ToArray();
    }

    public async Task<float[][]> EncodeBatchAsync(IReadOnlyList<string> texts, bool isQuery = false, CancellationToken ct = default)
    {
        var options = new EmbeddingGenerationOptions
        {
            Dimensions = Dimension
        };
        var response = await _client.GenerateEmbeddingsAsync(texts, options, ct);
        return response.Value.Select(e => e.ToFloats().ToArray()).ToArray();
    }
}
