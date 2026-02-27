using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;

namespace SimpleMem.Services;

/// <summary>
/// ONNX Runtimeローカルエンベディングモデルの実装。
/// all-MiniLM-L6-v2 (BERT系 WordPiece) に特化。
/// Input: input_ids (int64), attention_mask (int64), token_type_ids (int64)
/// Output: last_hidden_state (float32, [batch, seq_len, 384])
/// Pooling: attention_mask による mean pooling → L2 正規化
/// </summary>
public sealed class OnnxEmbeddingModel : IEmbeddingModel, IDisposable
{
    private readonly InferenceSession _session;
    private readonly Tokenizer _tokenizer;
    private readonly ILogger<OnnxEmbeddingModel> _logger;

    public int Dimension { get; }

    public OnnxEmbeddingModel(SimpleMemOptions options, ILogger<OnnxEmbeddingModel> logger)
    {
        _logger = logger;
        Dimension = options.EmbeddingDimension;

        if (string.IsNullOrEmpty(options.OnnxModelPath))
            throw new ArgumentException("OnnxModelPath is required for ONNX embedding provider.");

        if (string.IsNullOrEmpty(options.TokenizerVocabPath))
            throw new ArgumentException("TokenizerVocabPath is required for ONNX embedding provider.");

        _session = new InferenceSession(options.OnnxModelPath);

        // BertTokenizer を vocab.txt から初期化
        _tokenizer = BertTokenizer.Create(options.TokenizerVocabPath);

        _logger.LogInformation("ONNX model loaded: {Path} (dim={Dim})", options.OnnxModelPath, Dimension);
    }

    public Task<float[]> EncodeAsync(string text, bool isQuery = false, CancellationToken ct = default)
    {
        var result = Encode(text);
        return Task.FromResult(result);
    }

    public async Task<float[][]> EncodeBatchAsync(
        IReadOnlyList<string> texts, bool isQuery = false, CancellationToken ct = default)
    {
        var results = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            results[i] = await EncodeAsync(texts[i], isQuery, ct);
        }
        return results;
    }

    private float[] Encode(string text)
    {
        // トークナイズ
        var encoding = _tokenizer.EncodeToIds(text);
        var seqLen = encoding.Count;

        var inputIds = new long[seqLen];
        var attentionMask = new long[seqLen];
        var tokenTypeIds = new long[seqLen];

        for (var i = 0; i < seqLen; i++)
        {
            inputIds[i] = encoding[i];
            attentionMask[i] = 1;
            tokenTypeIds[i] = 0;
        }

        // OrtValue 作成 (shape: [1, seqLen])
        var shape = new long[] { 1, seqLen };
        using var inputIdsOrt = OrtValue.CreateTensorValueFromMemory(inputIds, shape);
        using var attentionMaskOrt = OrtValue.CreateTensorValueFromMemory(attentionMask, shape);
        using var tokenTypeIdsOrt = OrtValue.CreateTensorValueFromMemory(tokenTypeIds, shape);

        var inputs = new Dictionary<string, OrtValue>
        {
            { "input_ids", inputIdsOrt },
            { "attention_mask", attentionMaskOrt },
            { "token_type_ids", tokenTypeIdsOrt }
        };

        // 推論実行
        using var outputs = _session.Run(new RunOptions(), inputs, _session.OutputNames);

        // last_hidden_state を取得: shape [1, seqLen, hiddenSize]
        var outputTensor = outputs[0];
        var outputData = outputTensor.GetTensorDataAsSpan<float>();
        var hiddenSize = Dimension;

        // Mean pooling (attention_mask を考慮)
        var embedding = new float[hiddenSize];
        var tokenCount = 0;

        for (var t = 0; t < seqLen; t++)
        {
            if (attentionMask[t] == 0) continue;
            tokenCount++;
            var offset = t * hiddenSize;
            for (var d = 0; d < hiddenSize; d++)
            {
                embedding[d] += outputData[offset + d];
            }
        }

        if (tokenCount > 0)
        {
            for (var d = 0; d < hiddenSize; d++)
            {
                embedding[d] /= tokenCount;
            }
        }

        // L2 正規化
        var norm = 0f;
        for (var d = 0; d < hiddenSize; d++)
        {
            norm += embedding[d] * embedding[d];
        }
        norm = MathF.Sqrt(norm);

        if (norm > 0)
        {
            for (var d = 0; d < hiddenSize; d++)
            {
                embedding[d] /= norm;
            }
        }

        return embedding;
    }

    public void Dispose() => _session.Dispose();
}
