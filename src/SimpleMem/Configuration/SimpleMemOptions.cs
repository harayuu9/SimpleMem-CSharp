namespace SimpleMem.Configuration;

public enum LlmProvider
{
    OpenAi,
    Gemini
}

public enum EmbeddingProvider
{
    Api,
    Onnx,
    Gemini
}

public sealed class SimpleMemOptions
{
    // LLM設定
    public LlmProvider LlmProvider { get; set; } = LlmProvider.OpenAi;
    public string ApiKey { get; set; } = "";
    public string? GeminiApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public string LlmModel { get; set; } = "gpt-5.2";
    public bool UseStreaming { get; set; } = true;
    public bool UseJsonFormat { get; set; } = false;

    /// <summary>Qwen互換モデルの deep thinking モードを有効化する。</summary>
    public bool EnableThinking { get; set; }

    // キャラクター設定（回答生成時のシステムプロンプト）
    public string? SystemPrompt { get; set; }

    // Embedding設定
    public EmbeddingProvider EmbeddingProvider { get; set; } = EmbeddingProvider.Api;
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";
    public int EmbeddingDimension { get; set; } = 1536;

    /// <summary>エンベディングモデルの最大コンテキスト長。</summary>
    public int EmbeddingContextLength { get; set; } = 32768;
    public string? OnnxModelPath { get; set; }
    public string? TokenizerVocabPath { get; set; }
    public string? EmbeddingApiKey { get; set; }
    public string? EmbeddingBaseUrl { get; set; }

    // メモリ構築設定
    public int WindowSize { get; set; } = 40;
    public int OverlapSize { get; set; } = 2;
    public bool EnableParallelProcessing { get; set; } = true;
    public int MaxParallelWorkers { get; set; } = 16;

    // 検索設定
    public int SemanticTopK { get; set; } = 25;
    public int KeywordTopK { get; set; } = 5;
    public int StructuredTopK { get; set; } = 5;
    public bool EnablePlanning { get; set; } = true;
    public bool EnableReflection { get; set; } = true;
    public int MaxReflectionRounds { get; set; } = 2;
    public bool EnableParallelRetrieval { get; set; } = true;
    public int MaxRetrievalWorkers { get; set; } = 8;

    // データベース設定
    public string DatabasePath { get; set; } = "./simplemem.db";
    public string TableName { get; set; } = "memory_entries";
}
