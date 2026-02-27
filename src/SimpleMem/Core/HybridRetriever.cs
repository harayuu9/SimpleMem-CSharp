using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using SimpleMem.Database;
using SimpleMem.Models;

namespace SimpleMem.Core;

/// <summary>
/// ハイブリッドリトリーバー - ステージ3: インテント認識型検索プランニング (Section 3.3)
/// 実装内容:
/// - 検索プランニング P(q, H) → {q_sem, q_lex, q_sym, d}
/// - セマンティック・レキシカル・シンボリック層の並列マルチビュー検索
/// - 結果マージ: C_q = R_sem ∪ R_lex ∪ R_sym
/// </summary>
public sealed class HybridRetriever(
    ILlmClient llmClient,
    VectorStore vectorStore,
    SimpleMemOptions options,
    ILogger<HybridRetriever> logger)
{
    public async Task<IReadOnlyList<MemoryEntry>> RetrieveAsync(
        string query, bool? enableReflection = null, CancellationToken ct = default)
    {
        if (options.EnablePlanning)
        {
            return await RetrieveWithPlanningAsync(query, enableReflection, ct);
        }
        else
        {
            return await vectorStore.SemanticSearchAsync(query, options.SemanticTopK, ct);
        }
    }

    private async Task<IReadOnlyList<MemoryEntry>> RetrieveWithPlanningAsync(string query, bool? enableReflection, CancellationToken ct)
    {
        logger.LogInformation("[Planning] Analyzing information requirements for: {Query}", query);

        // ステップ1: 情報要件を分析
        var informationPlan = await AnalyzeInformationRequirementsAsync(query, ct);

        // ステップ2: ターゲット検索クエリを生成
        var searchQueries = await GenerateTargetedQueriesAsync(query, informationPlan, ct);
        logger.LogInformation("[Planning] Generated {Count} targeted queries", searchQueries.Count);

        // ステップ3: セマンティック検索を実行
        List<MemoryEntry> allResults;
        if (options.EnableParallelRetrieval && searchQueries.Count > 1)
        {
            allResults = await ExecuteParallelSearchesAsync(searchQueries, ct);
        }
        else
        {
            allResults = [];
            for (var i = 0; i < searchQueries.Count; i++)
            {
                logger.LogInformation("[Search {Num}] {Query}", i + 1, searchQueries[i]);
                var results = await vectorStore.SemanticSearchAsync(searchQueries[i], options.SemanticTopK, ct);
                allResults.AddRange(results);
            }
        }

        // ステップ3.5: ハイブリッド検索 (キーワード + 構造化)
        var queryAnalysis = await AnalyzeQueryAsync(query, ct);

        var keywordResults = KeywordSearch(query, queryAnalysis);
        logger.LogInformation("[Keyword Search] Found {Count} results", keywordResults.Count);
        allResults.AddRange(keywordResults);

        var structuredResults = StructuredSearch(queryAnalysis);
        logger.LogInformation("[Structured Search] Found {Count} results", structuredResults.Count);
        allResults.AddRange(structuredResults);

        // ステップ4: マージと重複排除
        var mergedResults = MergeAndDeduplicateEntries(allResults);
        logger.LogInformation("[Planning] Found {Count} unique results (semantic + keyword + structured)",
            mergedResults.Count);

        // ステップ5: オプションのリフレクション
        var shouldReflect = enableReflection ?? options.EnableReflection;
        if (shouldReflect)
        {
            mergedResults = await RetrieveWithIntelligentReflectionAsync(
                query, mergedResults, informationPlan, ct);
        }

        return mergedResults;
    }

    private async Task<JsonElement> AnalyzeQueryAsync(string query, CancellationToken ct)
    {
        var prompt = $$"""
            Analyze the following query and extract key information:

            Query: {{query}}

            Please extract:
            1. keywords: List of keywords (names, places, topic words, etc.)
            2. persons: Person names mentioned
            3. time_expression: Time expression (if any)
            4. location: Location (if any)
            5. entities: Entities (companies, products, etc.)

            Return in JSON format:
            ```json
            {
              "keywords": ["keyword1", "keyword2", ...],
              "persons": ["name1", "name2", ...],
              "time_expression": "time expression or null",
              "location": "location or null",
              "entities": ["entity1", ...]
            }
            ```

            Return ONLY JSON, no other content.
            """;

        var messages = new List<ChatMessage>
        {
            new("system", "You are a query analysis assistant. You must output valid JSON format."),
            new("user", prompt)
        };

        try
        {
            var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.1f,
                useJsonFormat: options.UseJsonFormat, ct: ct);
            return llmClient.ExtractJson(response);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Query analysis failed: {Error}", ex.Message);
            // デフォルト値を返す
            var fallback = JsonSerializer.SerializeToElement(new
            {
                keywords = new[] { query },
                persons = Array.Empty<string>(),
                time_expression = (string?)null,
                location = (string?)null,
                entities = Array.Empty<string>()
            });
            return fallback;
        }
    }

    private IReadOnlyList<MemoryEntry> KeywordSearch(string query, JsonElement queryAnalysis)
    {
        var keywords = new List<string>();
        if (queryAnalysis.TryGetProperty("keywords", out var kw) && kw.ValueKind == JsonValueKind.Array)
        {
            keywords.AddRange(kw.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!));
        }
        if (keywords.Count == 0)
            keywords.Add(query);

        return vectorStore.KeywordSearch(keywords, options.KeywordTopK);
    }

    private IReadOnlyList<MemoryEntry> StructuredSearch(JsonElement queryAnalysis)
    {
        var persons = GetStringArray(queryAnalysis, "persons");
        var location = GetNullableString(queryAnalysis, "location");
        var entities = GetStringArray(queryAnalysis, "entities");
        var timeExpression = GetNullableString(queryAnalysis, "time_expression");

        (string Start, string End)? timestampRange = null;
        if (!string.IsNullOrEmpty(timeExpression))
        {
            timestampRange = ParseTimeRange(timeExpression);
        }

        if (persons.Count == 0 && string.IsNullOrEmpty(location) && entities.Count == 0 && timestampRange is null)
            return [];

        return vectorStore.StructuredSearch(
            persons: persons.Count > 0 ? persons : null,
            timestampRange: timestampRange,
            location: location,
            entities: entities.Count > 0 ? entities : null,
            topK: options.StructuredTopK);
    }

    private (string Start, string End)? ParseTimeRange(string timeExpression)
    {
        try
        {
            // まず Chronic で自然言語パースを試行（過去日優先）
            var parser = new Chronic.Core.Parser(new Chronic.Core.Options
            {
                Context = Chronic.Core.Tags.Pointer.Type.Past
            });
            var span = parser.Parse(timeExpression);

            if (span != null)
            {
                var startTime = span.Start ?? span.End ?? DateTime.Now;
                var endTime = span.End ?? span.Start ?? DateTime.Now;

                // "week" を含む場合は前後7日に拡張
                if (timeExpression.Contains("week", StringComparison.OrdinalIgnoreCase))
                {
                    startTime = startTime.AddDays(-7);
                    endTime = endTime.AddDays(7);
                }

                return (startTime.ToString("s"), endTime.ToString("s"));
            }

            // フォールバック: 標準DateTime.TryParse
            if (DateTime.TryParse(timeExpression, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed))
            {
                var start = parsed.Date;
                var end = parsed.Date.AddDays(1).AddSeconds(-1);
                return (start.ToString("s"), end.ToString("s"));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Time parsing failed: {Error}", ex.Message);
        }

        return null;
    }

    private async Task<JsonElement> AnalyzeInformationRequirementsAsync(string query, CancellationToken ct)
    {
        var prompt = $$"""
            Analyze the following question and determine what specific information is required to answer it comprehensively.

            Question: {{query}}

            Think step by step:
            1. What type of question is this? (factual, temporal, relational, explanatory, etc.)
            2. What key entities, events, or concepts need to be identified?
            3. What relationships or connections need to be established?
            4. What minimal set of information pieces would be sufficient to answer this question?

            Return your analysis in JSON format:
            ```json
            {
              "question_type": "type of question",
              "key_entities": ["entity1", "entity2", ...],
              "required_info": [
                {
                  "info_type": "what kind of information",
                  "description": "specific information needed",
                  "priority": "high/medium/low"
                }
              ],
              "relationships": ["relationship1", "relationship2", ...],
              "minimal_queries_needed": 2
            }
            ```

            Focus on identifying the minimal essential information needed, not exhaustive details.

            Return ONLY the JSON, no other text.
            """;

        var messages = new List<ChatMessage>
        {
            new("system", "You are an intelligent information requirement analyst. You must output valid JSON format."),
            new("user", prompt)
        };

        try
        {
            var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.2f,
                useJsonFormat: options.UseJsonFormat, ct: ct);
            return llmClient.ExtractJson(response);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to analyze information requirements: {Error}", ex.Message);
            return JsonSerializer.SerializeToElement(new
            {
                question_type = "general",
                key_entities = new[] { query },
                required_info = new[] { new { info_type = "general", description = "relevant information", priority = "high" } },
                relationships = Array.Empty<string>(),
                minimal_queries_needed = 1
            });
        }
    }

    private async Task<IReadOnlyList<string>> GenerateTargetedQueriesAsync(
        string originalQuery, JsonElement informationPlan, CancellationToken ct)
    {
        var questionType = GetNullableString(informationPlan, "question_type") ?? "general";
        var keyEntities = GetStringArray(informationPlan, "key_entities");
        var requiredInfo = informationPlan.TryGetProperty("required_info", out var ri) ? ri.ToString() : "[]";
        var relationships = GetStringArray(informationPlan, "relationships");
        var minQueries = informationPlan.TryGetProperty("minimal_queries_needed", out var mq) ? mq.GetInt32() : 1;

        var prompt = $$"""
            Based on the information requirements analysis, generate the minimal set of targeted search queries needed to gather the required information.

            Original Question: {{originalQuery}}

            Information Requirements Analysis:
            - Question Type: {{questionType}}
            - Key Entities: {{JsonSerializer.Serialize(keyEntities)}}
            - Required Information: {{requiredInfo}}
            - Relationships: {{JsonSerializer.Serialize(relationships)}}
            - Minimal Queries Needed: {{minQueries}}

            Generate the minimal set of search queries that would efficiently gather all the required information. Each query should be focused and specific to retrieve distinct types of information.

            Guidelines:
            1. Always include the original query as one option
            2. Generate only the minimal necessary queries (usually 1-3)
            3. Each query should target a specific information requirement
            4. Avoid redundant or overlapping queries
            5. Focus on efficiency - fewer, more targeted queries are better

            Return your response in JSON format:
            ```json
            {
              "reasoning": "Brief explanation of the query strategy",
              "queries": [
                "targeted query 1",
                "targeted query 2",
                ...
              ]
            }
            ```

            Return ONLY the JSON, no other text.
            """;

        var messages = new List<ChatMessage>
        {
            new("system", "You are a query generation specialist. You must output valid JSON format."),
            new("user", prompt)
        };

        try
        {
            var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.3f,
                useJsonFormat: options.UseJsonFormat, ct: ct);
            var result = llmClient.ExtractJson(response);

            var queries = GetStringArray(result, "queries");
            if (queries.Count == 0)
                queries = [originalQuery];
            else if (!queries.Contains(originalQuery))
                queries = new List<string> { originalQuery }.Concat(queries).ToList();

            // 最大4クエリに制限
            if (queries.Count > 4)
                queries = queries.Take(4).ToList();

            if (result.TryGetProperty("reasoning", out var reasoning))
                logger.LogInformation("[Planning] Strategy: {Reasoning}", reasoning.GetString());

            return queries;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to generate targeted queries: {Error}", ex.Message);
            return [originalQuery];
        }
    }

    private async Task<List<MemoryEntry>> RetrieveWithIntelligentReflectionAsync(
        string query, List<MemoryEntry> initialResults, JsonElement informationPlan, CancellationToken ct)
    {
        var currentResults = initialResults;

        for (var round = 0; round < options.MaxReflectionRounds; round++)
        {
            logger.LogInformation("[Intelligent Reflection Round {Round}] Analyzing information completeness...", round + 1);

            string completenessStatus;
            if (currentResults.Count == 0)
            {
                completenessStatus = "no_results";
            }
            else
            {
                completenessStatus = await AnalyzeInformationCompletenessAsync(
                    query, currentResults, informationPlan, ct);
            }

            if (completenessStatus == "complete")
            {
                logger.LogInformation("[Intelligent Reflection Round {Round}] Information is complete", round + 1);
                break;
            }
            else if (completenessStatus == "incomplete")
            {
                logger.LogInformation("[Intelligent Reflection Round {Round}] Information is incomplete, generating targeted queries...", round + 1);

                var additionalQueries = await GenerateMissingInfoQueriesAsync(
                    query, currentResults, informationPlan, ct);
                logger.LogInformation("[Intelligent Reflection Round {Round}] Generated {Count} targeted queries",
                    round + 1, additionalQueries.Count);

                List<MemoryEntry> additionalResults;
                if (options.EnableParallelRetrieval && additionalQueries.Count > 1)
                {
                    additionalResults = await ExecuteParallelSearchesAsync(additionalQueries, ct);
                }
                else
                {
                    additionalResults = [];
                    foreach (var addQuery in additionalQueries)
                    {
                        var results = await vectorStore.SemanticSearchAsync(addQuery, options.SemanticTopK, ct);
                        additionalResults.AddRange(results);
                    }
                }

                var allResults = new List<MemoryEntry>(currentResults);
                allResults.AddRange(additionalResults);
                currentResults = MergeAndDeduplicateEntries(allResults);
                logger.LogInformation("[Intelligent Reflection Round {Round}] Total results: {Count}",
                    round + 1, currentResults.Count);
            }
            else // "no_results"
            {
                logger.LogInformation("[Intelligent Reflection Round {Round}] No results found, cannot continue", round + 1);
                break;
            }
        }

        return currentResults;
    }

    private async Task<string> AnalyzeInformationCompletenessAsync(
        string query, IReadOnlyList<MemoryEntry> currentResults,
        JsonElement informationPlan, CancellationToken ct)
    {
        var contextStr = FormatContextsForCheck(currentResults);
        var requiredInfo = informationPlan.TryGetProperty("required_info", out var ri) ? ri.ToString() : "[]";

        var prompt = $$"""
            Analyze whether the provided information is sufficient to completely answer the original question, based on the identified information requirements.

            Original Question: {{query}}

            Required Information Types: {{requiredInfo}}

            Current Available Information:
            {{contextStr}}

            Evaluate whether:
            1. All required information types are addressed
            2. The information is complete enough to provide a comprehensive answer
            3. Any critical gaps remain that would prevent a satisfactory answer

            Return your evaluation in JSON format:
            ```json
            {
              "assessment": "complete" OR "incomplete",
              "reasoning": "Brief explanation of completeness assessment",
              "missing_info_types": ["list", "of", "missing", "information", "types"],
              "coverage_percentage": 85
            }
            ```

            Return ONLY the JSON, no other text.
            """;

        var messages = new List<ChatMessage>
        {
            new("system", "You are an information completeness evaluator. You must output valid JSON format."),
            new("user", prompt)
        };

        try
        {
            var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.1f,
                useJsonFormat: options.UseJsonFormat, ct: ct);
            var result = llmClient.ExtractJson(response);

            var assessment = GetNullableString(result, "assessment") ?? "incomplete";
            var coverage = result.TryGetProperty("coverage_percentage", out var cp) ? cp.GetInt32() : 0;
            var reasoning = GetNullableString(result, "reasoning") ?? "";

            logger.LogInformation("[Intelligent Reflection] Coverage: {Coverage}% - {Reasoning}", coverage, reasoning);
            return assessment;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to analyze information completeness: {Error}", ex.Message);
            return "incomplete";
        }
    }

    private async Task<IReadOnlyList<string>> GenerateMissingInfoQueriesAsync(
        string originalQuery, IReadOnlyList<MemoryEntry> currentResults,
        JsonElement informationPlan, CancellationToken ct)
    {
        var contextStr = FormatContextsForCheck(currentResults);
        var requiredInfo = informationPlan.TryGetProperty("required_info", out var ri) ? ri.ToString() : "[]";

        var prompt = $$"""
            Based on the original question, required information types, and currently available information, generate targeted search queries to find the missing information needed to answer the question completely.

            Original Question: {{originalQuery}}

            Required Information Types: {{requiredInfo}}

            Currently Available Information:
            {{contextStr}}

            Generate 1-3 specific search queries that would help find the missing information. Focus on:
            1. Information gaps identified in the current context
            2. Specific missing details needed to answer the original question
            3. Different search angles that might retrieve the missing information

            Return your response in JSON format:
            ```json
            {
              "missing_analysis": "Brief analysis of what specific information is missing",
              "targeted_queries": [
                "specific query 1 for missing info",
                "specific query 2 for missing info",
                ...
              ]
            }
            ```

            Return ONLY the JSON, no other text.
            """;

        var messages = new List<ChatMessage>
        {
            new("system", "You are a missing information query generator. You must output valid JSON format."),
            new("user", prompt)
        };

        try
        {
            var response = await llmClient.ChatCompletionAsync(messages, temperature: 0.3f,
                useJsonFormat: options.UseJsonFormat, ct: ct);
            var result = llmClient.ExtractJson(response);

            var queries = GetStringArray(result, "targeted_queries");
            if (result.TryGetProperty("missing_analysis", out var ma))
                logger.LogInformation("[Intelligent Reflection] Missing info: {Analysis}", ma.GetString());

            return queries;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Failed to generate missing info queries: {Error}", ex.Message);
            return [];
        }
    }

    private async Task<List<MemoryEntry>> ExecuteParallelSearchesAsync(
        IReadOnlyList<string> searchQueries, CancellationToken ct)
    {
        logger.LogInformation("[Parallel Search] Executing {Count} queries with {Workers} workers",
            searchQueries.Count, options.MaxRetrievalWorkers);

        var semaphore = new SemaphoreSlim(options.MaxRetrievalWorkers);
        var allResults = new List<MemoryEntry>();
        var lockObj = new object();

        try
        {
            var tasks = searchQueries.Select(async (query, idx) =>
            {
                await semaphore.WaitAsync(ct);
                try
                {
                    logger.LogInformation("[Search {Num}] {Query}", idx + 1, query);
                    var results = await vectorStore.SemanticSearchAsync(query, options.SemanticTopK, ct);
                    logger.LogInformation("[Search {Num}] completed: {Count} results", idx + 1, results.Count);
                    lock (lockObj)
                    {
                        allResults.AddRange(results);
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            logger.LogWarning("[Parallel Search] Failed: {Error}. Falling back to sequential...", ex.Message);
            allResults.Clear();
            foreach (var query in searchQueries)
            {
                var results = await vectorStore.SemanticSearchAsync(query, options.SemanticTopK, ct);
                allResults.AddRange(results);
            }
        }

        return allResults;
    }

    private static List<MemoryEntry> MergeAndDeduplicateEntries(IEnumerable<MemoryEntry> entries)
    {
        var seen = new HashSet<string>();
        var merged = new List<MemoryEntry>();
        foreach (var entry in entries)
        {
            if (seen.Add(entry.EntryId))
                merged.Add(entry);
        }
        return merged;
    }

    private static string FormatContextsForCheck(IReadOnlyList<MemoryEntry> contexts)
    {
        var parts = new List<string>();
        for (var i = 0; i < contexts.Count; i++)
        {
            var entry = contexts[i];
            var line = $"[Info {i + 1}] {entry.LosslessRestatement}";
            if (entry.Timestamp is not null)
                line += $" | Time: {entry.Timestamp}";
            parts.Add(line);
        }
        return string.Join("\n", parts);
    }

    private static List<string> GetStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];
        return prop.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)
            .ToList();
    }

    private static string? GetNullableString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            return null;
        return prop.ValueKind == JsonValueKind.Null ? null : prop.GetString();
    }
}
