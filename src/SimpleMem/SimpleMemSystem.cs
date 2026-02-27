using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using SimpleMem.Core;
using SimpleMem.Database;
using SimpleMem.Models;
using SimpleMem.Services;

namespace SimpleMem;

/// <summary>
/// SimpleMemメインシステム - 全コンポーネントを統合する公開インターフェース。
///
/// 3ステージパイプライン:
/// 1. セマンティック構造化圧縮 (Section 3.1): AddDialogue → MemoryBuilder → VectorStore
/// 2. オンラインセマンティック統合 (Section 3.2): 書込時のセッション内統合
/// 3. インテント認識型検索プランニング (Section 3.3): Ask → HybridRetriever → AnswerGenerator
/// </summary>
public sealed class SimpleMemSystem : IAsyncDisposable
{
    private readonly MemoryBuilder _memoryBuilder;
    private readonly HybridRetriever _hybridRetriever;
    private readonly AnswerGenerator _answerGenerator;
    private readonly VectorStore _vectorStore;
    private readonly SqliteSchemaManager _schemaManager;
    private readonly ILogger<SimpleMemSystem> _logger;

    private SimpleMemSystem(
        MemoryBuilder memoryBuilder,
        HybridRetriever hybridRetriever,
        AnswerGenerator answerGenerator,
        VectorStore vectorStore,
        SqliteSchemaManager schemaManager,
        ILogger<SimpleMemSystem> logger)
    {
        _memoryBuilder = memoryBuilder;
        _hybridRetriever = hybridRetriever;
        _answerGenerator = answerGenerator;
        _vectorStore = vectorStore;
        _schemaManager = schemaManager;
        _logger = logger;
    }

    /// <summary>SimpleMemSystemインスタンスを作成・初期化する。</summary>
    public static Task<SimpleMemSystem> CreateAsync(
        SimpleMemOptions options,
        bool clearDb = false,
        ILoggerFactory? loggerFactory = null,
        CancellationToken ct = default)
    {
        loggerFactory ??= NullLoggerFactory.Instance;

        var logger = loggerFactory.CreateLogger<SimpleMemSystem>();
        logger.LogInformation("Initializing SimpleMem System");

        // エンベディングモデルを作成
        IEmbeddingModel embeddingModel = options.EmbeddingProvider switch
        {
            EmbeddingProvider.Api => new ApiEmbeddingModel(options, loggerFactory.CreateLogger<ApiEmbeddingModel>()),
            EmbeddingProvider.Onnx => new OnnxEmbeddingModel(options, loggerFactory.CreateLogger<OnnxEmbeddingModel>()),
            EmbeddingProvider.Gemini => new GeminiEmbeddingModel(options, loggerFactory.CreateLogger<GeminiEmbeddingModel>()),
            _ => throw new ArgumentOutOfRangeException(nameof(options), "Unknown embedding provider")
        };

        // データベースコンポーネントを作成
        var schemaManager = new SqliteSchemaManager(options, loggerFactory.CreateLogger<SqliteSchemaManager>());
        var vectorStore = new VectorStore(options, embeddingModel, schemaManager,
            loggerFactory.CreateLogger<VectorStore>());

        if (clearDb)
        {
            logger.LogInformation("Clearing existing database...");
            vectorStore.Clear(schemaManager);
        }

        // LLMクライアントを作成
        ILlmClient llmClient = options.LlmProvider switch
        {
            LlmProvider.OpenAi => new LlmClient(options, loggerFactory.CreateLogger<LlmClient>()),
            LlmProvider.Gemini => new GeminiLlmClient(options, loggerFactory.CreateLogger<GeminiLlmClient>()),
            _ => throw new ArgumentOutOfRangeException(nameof(options), "Unknown LLM provider")
        };

        // コアモジュールを作成
        var memoryBuilder = new MemoryBuilder(llmClient, vectorStore, options, loggerFactory.CreateLogger<MemoryBuilder>());
        var hybridRetriever = new HybridRetriever(llmClient, vectorStore, options, loggerFactory.CreateLogger<HybridRetriever>());
        var answerGenerator = new AnswerGenerator(llmClient, options, loggerFactory.CreateLogger<AnswerGenerator>());

        logger.LogInformation("System initialization complete!");

        return Task.FromResult(new SimpleMemSystem(
            memoryBuilder, hybridRetriever, answerGenerator,
            vectorStore, schemaManager, logger));
    }

    /// <summary>単一の対話を追加する。タイムスタンプ未指定時は現在時刻を自動付与する。</summary>
    public async Task AddDialogueAsync(string speaker, string content, string? timestamp = null, CancellationToken ct = default)
    {
        timestamp ??= DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
        var dialogueId = _memoryBuilder.ProcessedCount + _memoryBuilder.BufferCount + 1;
        var dialogue = new Dialogue(dialogueId, speaker, content, timestamp);
        await _memoryBuilder.AddDialogueAsync(dialogue, ct: ct);
    }

    /// <summary>対話をバッチ追加する。</summary>
    public async Task AddDialoguesAsync(IReadOnlyList<Dialogue> dialogues, CancellationToken ct = default)
    {
        await _memoryBuilder.AddDialoguesAsync(dialogues, ct: ct);
    }

    /// <summary>対話入力を確定し、残りのバッファを処理する。</summary>
    public async Task FinalizeAsync(CancellationToken ct = default)
    {
        await _memoryBuilder.ProcessRemainingAsync(ct);
    }

    /// <summary>質問する - コアQ&amp;Aインターフェース。</summary>
    public async Task<string> AskAsync(string question, CancellationToken ct = default)
    {
        _logger.LogInformation("Question: {Question}", question);

        // ステージ3: インテント認識型検索プランニング
        var contexts = await _hybridRetriever.RetrieveAsync(question, ct: ct);

        // 検索結果コンテキスト C_q から回答を生成
        var answer = await _answerGenerator.GenerateAnswerAsync(question, contexts, ct);

        _logger.LogInformation("Answer: {Answer}", answer);
        return answer;
    }

    /// <summary>会話する - 記憶を参考にしつつキャラクターとして自然に応答する。</summary>
    public async Task<string> ChatAsync(string message, CancellationToken ct = default)
    {
        _logger.LogInformation("Chat: {Message}", message);

        // 関連する記憶を検索（ヒットしなくても会話は続行）
        var contexts = await _hybridRetriever.RetrieveAsync(message, ct: ct);

        var response = await _answerGenerator.GenerateChatResponseAsync(message, contexts, ct);

        _logger.LogInformation("Response: {Response}", response);
        return response;
    }

    /// <summary>全メモリエントリを取得する（デバッグ用）。</summary>
    public Task<IReadOnlyList<MemoryEntry>> GetAllMemoriesAsync(CancellationToken ct = default)
    {
        return Task.FromResult(_vectorStore.GetAllEntries());
    }

    /// <summary>大量データ挿入後にデータベースを最適化する。</summary>
    public Task OptimizeAsync(CancellationToken ct = default)
    {
        _vectorStore.Optimize();
        return Task.CompletedTask;
    }

    /// <summary>全メモリエントリをログ出力する（デバッグ用）。</summary>
    public void PrintMemories(TextWriter? writer = null)
    {
        writer ??= Console.Out;
        var memories = _vectorStore.GetAllEntries();

        writer.WriteLine(new string('=', 60));
        writer.WriteLine($"All Memory Entries ({memories.Count} total)");
        writer.WriteLine(new string('=', 60));

        for (var i = 0; i < memories.Count; i++)
        {
            var m = memories[i];
            writer.WriteLine($"\n[Entry {i + 1}]");
            writer.WriteLine($"ID: {m.EntryId}");
            writer.WriteLine($"Restatement: {m.LosslessRestatement}");
            if (m.Timestamp is not null) writer.WriteLine($"Time: {m.Timestamp}");
            if (m.Location is not null) writer.WriteLine($"Location: {m.Location}");
            if (m.Persons.Count > 0) writer.WriteLine($"Persons: {string.Join(", ", m.Persons)}");
            if (m.Entities.Count > 0) writer.WriteLine($"Entities: {string.Join(", ", m.Entities)}");
            if (m.Topic is not null) writer.WriteLine($"Topic: {m.Topic}");
            writer.WriteLine($"Keywords: {string.Join(", ", m.Keywords)}");
        }

        writer.WriteLine("\n" + new string('=', 60));
    }

    /// <summary>全データを消去して再初期化する。</summary>
    public Task ClearAsync(CancellationToken ct = default)
    {
        _vectorStore.Clear(_schemaManager);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _vectorStore.DisposeAsync();
    }
}
