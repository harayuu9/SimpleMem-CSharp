using System.Text.Json;
using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using SimpleMem.Database;
using SimpleMem.Models;

namespace SimpleMem.Core;

/// <summary>
/// メモリビルダー - ステージ1: セマンティック構造化圧縮 (Section 3.1)
///                &amp; ステージ2: オンラインセマンティック統合 (Section 3.2)
/// 実装内容:
/// - 暗黙的セマンティック密度ゲーティング: Φ_gate(W) → {m_k}
/// - スライディングウィンドウによる対話セグメンテーション
/// - 共参照解消・絶対時刻変換済みのコンパクトなメモリユニット生成
/// </summary>
public sealed class MemoryBuilder
{
    private readonly ILlmClient _llmClient;
    private readonly VectorStore _vectorStore;
    private readonly SimpleMemOptions _options;
    private readonly ILogger<MemoryBuilder> _logger;

    private readonly int _windowSize;
    private readonly int _overlapSize;
    private readonly int _stepSize;

    private readonly List<Dialogue> _dialogueBuffer = [];
    private List<MemoryEntry> _previousEntries = [];

    public int ProcessedCount { get; private set; }
    public int BufferCount => _dialogueBuffer.Count;

    public MemoryBuilder(
        ILlmClient llmClient,
        VectorStore vectorStore,
        SimpleMemOptions options,
        ILogger<MemoryBuilder> logger)
    {
        _llmClient = llmClient;
        _vectorStore = vectorStore;
        _options = options;
        _logger = logger;

        _windowSize = options.WindowSize;
        _overlapSize = options.OverlapSize;
        _stepSize = Math.Max(1, _windowSize - _overlapSize);
    }

    public async Task AddDialogueAsync(Dialogue dialogue, bool autoProcess = true, CancellationToken ct = default)
    {
        _dialogueBuffer.Add(dialogue);

        if (autoProcess && _dialogueBuffer.Count >= _windowSize)
        {
            await ProcessWindowAsync(ct);
        }
    }

    public async Task AddDialoguesAsync(IReadOnlyList<Dialogue> dialogues, bool autoProcess = true, CancellationToken ct = default)
    {
        if (_options.EnableParallelProcessing && dialogues.Count > _windowSize * 2)
        {
            await AddDialoguesParallelAsync(dialogues, ct);
        }
        else
        {
            foreach (var dialogue in dialogues)
            {
                _dialogueBuffer.Add(dialogue);
            }

            if (autoProcess)
            {
                while (_dialogueBuffer.Count >= _windowSize)
                {
                    await ProcessWindowAsync(ct);
                }
            }
        }
    }

    private async Task AddDialoguesParallelAsync(IReadOnlyList<Dialogue> dialogues, CancellationToken ct)
    {
        var preExisting = new List<Dialogue>(_dialogueBuffer);
        var windowsToProcess = new List<List<Dialogue>>();

        try
        {
            _dialogueBuffer.AddRange(dialogues);

            var pos = 0;
            while (pos + _windowSize <= _dialogueBuffer.Count)
            {
                windowsToProcess.Add(_dialogueBuffer.GetRange(pos, _windowSize));
                pos += _stepSize;
            }

            var remaining = _dialogueBuffer.GetRange(pos, _dialogueBuffer.Count - pos);
            if (remaining.Count > 0)
                windowsToProcess.Add(remaining);

            _dialogueBuffer.Clear();

            if (windowsToProcess.Count > 0)
            {
                _logger.LogInformation("[Parallel Processing] Processing {Count} batches with {Workers} workers", windowsToProcess.Count, _options.MaxParallelWorkers);

                await ProcessWindowsParallelAsync(windowsToProcess, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Parallel Processing] Failed: {Error}. Falling back to sequential...", ex.Message);
            if (_dialogueBuffer.Count == 0)
            {
                _dialogueBuffer.AddRange(preExisting);
                _dialogueBuffer.AddRange(dialogues);
            }
            while (_dialogueBuffer.Count >= _windowSize)
            {
                await ProcessWindowAsync(ct);
            }
        }
    }

    public async Task ProcessWindowAsync(CancellationToken ct = default)
    {
        if (_dialogueBuffer.Count == 0) return;

        var window = _dialogueBuffer.GetRange(0, Math.Min(_windowSize, _dialogueBuffer.Count));
        var removeCount = Math.Min(_stepSize, _dialogueBuffer.Count);
        _dialogueBuffer.RemoveRange(0, removeCount);

        _logger.LogInformation("Processing window: {Count} dialogues (processed {Processed} so far)", window.Count, ProcessedCount);

        var entries = await GenerateMemoryEntriesAsync(window, ct);

        if (entries.Count > 0)
        {
            await _vectorStore.AddEntriesAsync(entries, ct);
            _previousEntries = entries;
            ProcessedCount += window.Count;
        }

        _logger.LogInformation("Generated {Count} memory entries", entries.Count);
    }

    public async Task ProcessRemainingAsync(CancellationToken ct = default)
    {
        if (_dialogueBuffer.Count == 0) return;

        _logger.LogInformation("Processing remaining dialogues: {Count}", _dialogueBuffer.Count);
        var entries = await GenerateMemoryEntriesAsync(_dialogueBuffer, ct);
        if (entries.Count > 0)
        {
            await _vectorStore.AddEntriesAsync(entries, ct);
            ProcessedCount += _dialogueBuffer.Count;
        }
        _dialogueBuffer.Clear();
        _logger.LogInformation("Generated {Count} memory entries", entries.Count);
    }

    private async Task<List<MemoryEntry>> GenerateMemoryEntriesAsync(List<Dialogue> dialogues, CancellationToken ct)
    {
        var dialogueText = string.Join("\n", dialogues.Select(d => d.ToString()));

        // 既存記憶をセマンティック検索して参照コンテキストを構築
        var context = await BuildReferenceContextAsync(dialogues, ct);
        if (_previousEntries.Count > 0)
        {
            context += "\n[Previous Window Memory Entries (for reference to avoid duplication)]\n";
            foreach (var entry in _previousEntries.Take(3))
            {
                context += $"- {entry.LosslessRestatement}\n";
            }
        }

        var prompt = BuildExtractionPrompt(dialogueText, context);
        var messages = new List<ChatMessage>
        {
            new("system", "You are a professional information extraction assistant, skilled at extracting structured, unambiguous information from conversations. You must output valid JSON format."),
            new("user", prompt)
        };

        const int maxRetries = 3;
        string? response = null;

        for (var attempt = 0; attempt < maxRetries; attempt++)
        {
            try
            {
                response = await _llmClient.ChatCompletionAsync(messages, temperature: 0.1f, useJsonFormat: _options.UseJsonFormat, ct: ct);

                return ParseLlmResponse(response);
            }
            catch (Exception ex)
            {
                if (attempt < maxRetries - 1)
                {
                    _logger.LogWarning("Attempt {Attempt}/{Max} failed to parse LLM response: {Error}. Retrying...", attempt + 1, maxRetries, ex.Message);
                }
                else
                {
                    _logger.LogError("All {Max} attempts failed: {Error}. Raw response: {Response}",
                        maxRetries, ex.Message, response?[..Math.Min(500, response?.Length ?? 0)] ?? "No response");
                    return [];
                }
            }
        }

        return [];
    }

    /// <summary>
    /// 現在ウィンドウの対話内容で既存記憶をセマンティック検索し、参照コンテキストを構築する。
    /// これにより別ウィンドウ・別セッションの情報もクロスリファレンスできる。
    /// </summary>
    private async Task<string> BuildReferenceContextAsync(List<Dialogue> dialogues, CancellationToken ct)
    {
        var summary = string.Join(" ", dialogues.Select(d => d.Content));
        if (string.IsNullOrWhiteSpace(summary))
            return "";

        var relatedMemories = await _vectorStore.SemanticSearchAsync(summary, topK: 5, ct: ct);
        if (relatedMemories.Count == 0)
            return "";

        var lines = new List<string> { "\n[Related Existing Memories (use to resolve references and avoid duplication)]" };
        foreach (var m in relatedMemories)
        {
            var parts = new List<string> { $"- {m.LosslessRestatement}" };
            if (m.Location is not null) parts.Add($"  Location: {m.Location}");
            if (m.Persons.Count > 0) parts.Add($"  Persons: {string.Join(", ", m.Persons)}");
            lines.Add(string.Join("\n", parts));
        }

        return string.Join("\n", lines) + "\n";
    }

    private static string BuildExtractionPrompt(string dialogueText, string context)
    {
        return $$"""
            Your task is to extract all valuable information from the following dialogues and convert them into structured memory entries.

            {{context}}

            [Current Window Dialogues]
            {{dialogueText}}

            [Requirements]
            1. **English Output**: ALL text fields (lossless_restatement, keywords, topic) MUST be written in English, even if the dialogues are in another language. Proper nouns (person names, place names, brand names) should be kept in their original form (e.g., "五反田" stays as "五反田", "アリス" stays as "アリス")
            2. **Complete Coverage**: Generate enough memory entries to ensure ALL information in the dialogues is captured
            3. **Force Disambiguation**: Absolutely PROHIBIT using pronouns (he, she, it, they, this, that) and relative time (yesterday, today, last week, tomorrow)
            4. **Cross-Reference Resolution**: When a dialogue references information from another dialogue or from the related existing memories (e.g., "the usual place", "the same cafe", "where we always meet"), resolve it to the specific name/location/entity
            5. **Lossless Information**: Each entry's lossless_restatement must be a complete, independent, understandable sentence
            6. **Precise Extraction**:
               - keywords: Core keywords (names, places, entities, topic words)
               - timestamp: Absolute time in ISO 8601 format (if explicit time mentioned in dialogue)
               - location: Specific location name (if mentioned)
               - persons: All person names mentioned
               - entities: Companies, products, organizations, etc.
               - topic: The topic of this information

            [Output Format]
            Return a JSON array, each element is a memory entry:

            ```json
            [
              {
                "lossless_restatement": "Complete unambiguous restatement (must include all subjects, objects, time, location, etc.)",
                "keywords": ["keyword1", "keyword2", ...],
                "timestamp": "YYYY-MM-DDTHH:MM:SS or null",
                "location": "location name or null",
                "persons": ["name1", "name2", ...],
                "entities": ["entity1", "entity2", ...],
                "topic": "topic phrase"
              },
              ...
            ]
            ```

            [Example]
            Dialogues:
            [2025-11-15T14:30:00] Alice: Bob, let's meet at Starbucks tomorrow at 2pm to discuss the new product
            [2025-11-15T14:31:00] Bob: Okay, I'll prepare the materials

            Output:
            ```json
            [
              {
                "lossless_restatement": "Alice suggested at 2025-11-15T14:30:00 to meet with Bob at Starbucks on 2025-11-16T14:00:00 to discuss the new product.",
                "keywords": ["Alice", "Bob", "Starbucks", "new product", "meeting"],
                "timestamp": "2025-11-16T14:00:00",
                "location": "Starbucks",
                "persons": ["Alice", "Bob"],
                "entities": ["new product"],
                "topic": "Product discussion meeting arrangement"
              },
              {
                "lossless_restatement": "Bob agreed to attend the meeting and committed to prepare relevant materials.",
                "keywords": ["Bob", "prepare materials", "agree"],
                "timestamp": null,
                "location": null,
                "persons": ["Bob"],
                "entities": [],
                "topic": "Meeting preparation confirmation"
              }
            ]
            ```

            Now process the above dialogues. Return ONLY the JSON array, no other explanations.
            """;
    }

    private List<MemoryEntry> ParseLlmResponse(string response)
    {
        var json = _llmClient.ExtractJson(response);

        if (json.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Expected JSON array but got: {json.ValueKind}");

        var entries = new List<MemoryEntry>();
        foreach (var item in json.EnumerateArray())
        {
            entries.Add(new MemoryEntry
            {
                LosslessRestatement = item.GetProperty("lossless_restatement").GetString()!,
                Keywords = GetStringList(item, "keywords"),
                Timestamp = GetOptionalString(item, "timestamp"),
                Location = GetOptionalString(item, "location"),
                Persons = GetStringList(item, "persons"),
                Entities = GetStringList(item, "entities"),
                Topic = GetOptionalString(item, "topic"),
            });
        }

        return entries;
    }

    private async Task ProcessWindowsParallelAsync(List<List<Dialogue>> windows, CancellationToken ct)
    {
        var allEntries = new List<MemoryEntry>();
        var semaphore = new SemaphoreSlim(_options.MaxParallelWorkers);

        var tasks = windows.Select(async (window, idx) =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                _logger.LogInformation("[Worker {Num}] Processing {Count} dialogues", idx + 1, window.Count);
                var entries = await GenerateMemoryEntriesAsync(window, ct);
                _logger.LogInformation("[Worker {Num}] Generated {Count} entries", idx + 1, entries.Count);
                return entries;
            }
            finally
            {
                semaphore.Release();
            }
        }).ToList();

        var results = await Task.WhenAll(tasks);
        foreach (var entries in results)
            allEntries.AddRange(entries);

        if (allEntries.Count > 0)
        {
            _logger.LogInformation("[Parallel Processing] Storing {Count} entries to database...", allEntries.Count);
            await _vectorStore.AddEntriesAsync(allEntries, ct);
            ProcessedCount += windows.Sum(w => w.Count);

            if (allEntries.Count > 0)
                _previousEntries = allEntries.TakeLast(10).ToList();
        }

        _logger.LogInformation("[Parallel Processing] Completed processing {Count} windows", windows.Count);
    }

    private static IReadOnlyList<string> GetStringList(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];
        return prop.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)
            .ToList();
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            return null;
        return prop.ValueKind == JsonValueKind.Null ? null : prop.GetString();
    }
}
