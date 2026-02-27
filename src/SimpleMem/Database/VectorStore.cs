using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SimpleMem.Abstractions;
using SimpleMem.Configuration;
using SimpleMem.Models;

namespace SimpleMem.Database;

/// <summary>
/// メモリユニットのマルチビューインデクシングによる保存・検索 (Section 3.1)。
/// SQLite + sqlite-vec + FTS5による3層インデクシング:
///   1. セマンティック層: 密ベクトルによる概念的類似性検索
///   2. レキシカル層: FTS5 BM25によるキーワード完全一致検索
///   3. シンボリック層: json_eachによるSQLメタデータフィルタリング
/// </summary>
public sealed class VectorStore : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private readonly IEmbeddingModel _embeddingModel;
    private readonly SimpleMemOptions _options;
    private readonly ILogger<VectorStore> _logger;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public VectorStore(
        SimpleMemOptions options,
        IEmbeddingModel embeddingModel,
        SqliteSchemaManager schemaManager,
        ILogger<VectorStore> logger)
    {
        _options = options;
        _embeddingModel = embeddingModel;
        _logger = logger;

        var dbPath = Path.GetFullPath(options.DatabasePath);
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();

        // sqlite-vec拡張を読み込み
        SqliteVecLoad();

        // 並行読み取り性能向上のためWALモードを有効化
        _connection.Execute("PRAGMA journal_mode=WAL");

        schemaManager.EnsureCreated(_connection);

        _logger.LogInformation("VectorStore initialized: {DbPath}", dbPath);
    }

    private void SqliteVecLoad()
    {
        // sqlite-vec NuGetが提供するLoadVector()拡張メソッドを使用
        try
        {
            _connection.LoadVector();
            _logger.LogInformation("sqlite-vec extension loaded");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to load sqlite-vec extension: {Error}. Vector search will be unavailable.", ex.Message);
        }
    }

    /// <summary>メモリエントリをエンベディングと共にバッチ追加する。</summary>
    public async Task AddEntriesAsync(IReadOnlyList<MemoryEntry> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0) return;

        var restatements = entries.Select(e => e.LosslessRestatement).ToList();
        var vectors = await _embeddingModel.EncodeBatchAsync(restatements, isQuery: false, ct);

        await _writeLock.WaitAsync(ct);
        try
        {
            using var transaction = _connection.BeginTransaction();
            var tableName = _options.TableName;

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var vector = vectors[i];

                // メインテーブルに挿入
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = $"""
                    INSERT INTO {tableName}
                        (entry_id, lossless_restatement, keywords, timestamp, location, persons, entities, topic)
                    VALUES
                        (@entryId, @restatement, @keywords, @timestamp, @location, @persons, @entities, @topic)
                    """;
                cmd.Parameters.AddWithValue("@entryId", entry.EntryId);
                cmd.Parameters.AddWithValue("@restatement", entry.LosslessRestatement);
                cmd.Parameters.AddWithValue("@keywords", JsonSerializer.Serialize(entry.Keywords));
                cmd.Parameters.AddWithValue("@timestamp", (object?)entry.Timestamp ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@location", (object?)entry.Location ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@persons", JsonSerializer.Serialize(entry.Persons));
                cmd.Parameters.AddWithValue("@entities", JsonSerializer.Serialize(entry.Entities));
                cmd.Parameters.AddWithValue("@topic", (object?)entry.Topic ?? DBNull.Value);
                cmd.ExecuteNonQuery();

                // 挿入した行のrowidを取得
                var rowid = GetLastInsertRowId();

                // vecテーブルにベクトルを挿入
                InsertVector(rowid, vector);
            }

            transaction.Commit();
            _logger.LogInformation("Added {Count} memory entries", entries.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private long GetLastInsertRowId()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT last_insert_rowid()";
        return (long)cmd.ExecuteScalar()!;
    }

    private void InsertVector(long rowid, float[] vector)
    {
        var vecTableName = $"{_options.TableName}_vec";
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO {vecTableName}(rowid, embedding) VALUES (@rowid, @embedding)";
        cmd.Parameters.AddWithValue("@rowid", rowid);
        cmd.Parameters.AddWithValue("@embedding", VectorToBlob(vector));
        cmd.ExecuteNonQuery();
    }

    /// <summary>セマンティック層検索 - 密ベクトル類似性 (Section 3.1)。</summary>
    public async Task<IReadOnlyList<MemoryEntry>> SemanticSearchAsync(
        string query, int topK = 5, CancellationToken ct = default)
    {
        try
        {
            if (GetRowCount() == 0) return [];

            var queryVector = await _embeddingModel.EncodeAsync(query, isQuery: true, ct);
            var vecTableName = $"{_options.TableName}_vec";
            var tableName = _options.TableName;

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.* FROM {vecTableName} v
                INNER JOIN {tableName} m ON m.rowid = v.rowid
                WHERE v.embedding MATCH @query
                AND k = @topK
                ORDER BY v.distance
                """;
            cmd.Parameters.AddWithValue("@query", VectorToBlob(queryVector));
            cmd.Parameters.AddWithValue("@topK", topK);

            return ReadEntries(cmd);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error during semantic search: {Error}", ex.Message);
            return [];
        }
    }

    /// <summary>レキシカル層検索 - FTS5 BM25キーワードマッチング (Section 3.1)。</summary>
    public IReadOnlyList<MemoryEntry> KeywordSearch(IReadOnlyList<string> keywords, int topK = 3)
    {
        try
        {
            if (keywords.Count == 0 || GetRowCount() == 0) return [];

            var ftsTableName = $"{_options.TableName}_fts";
            var tableName = _options.TableName;

            // FTS5クエリ構築: 各キーワードをクォートしてORで結合
            var ftsQuery = string.Join(" OR ", keywords.Select(k => $"\"{EscapeFts(k)}\""));

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.* FROM {ftsTableName} f
                INNER JOIN {tableName} m ON m.rowid = f.rowid
                WHERE {ftsTableName} MATCH @query
                ORDER BY rank
                LIMIT @topK
                """;
            cmd.Parameters.AddWithValue("@query", ftsQuery);
            cmd.Parameters.AddWithValue("@topK", topK);

            return ReadEntries(cmd);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error during keyword search: {Error}", ex.Message);
            return [];
        }
    }

    /// <summary>シンボリック層検索 - SQLによるメタデータフィルタリング (Section 3.1)。</summary>
    public IReadOnlyList<MemoryEntry> StructuredSearch(
        IReadOnlyList<string>? persons = null,
        (string Start, string End)? timestampRange = null,
        string? location = null,
        IReadOnlyList<string>? entities = null,
        int topK = 5)
    {
        try
        {
            if (GetRowCount() == 0) return [];

            var hasAny = (persons is { Count: > 0 })
                         || timestampRange is not null
                         || !string.IsNullOrEmpty(location)
                         || (entities is { Count: > 0 });
            if (!hasAny) return [];

            var tableName = _options.TableName;
            var conditions = new List<string>();
            var parameters = new List<SqliteParameter>();

            if (persons is { Count: > 0 })
            {
                var placeholders = new List<string>();
                for (var i = 0; i < persons.Count; i++)
                {
                    var paramName = $"@person{i}";
                    placeholders.Add(paramName);
                    parameters.Add(new SqliteParameter(paramName, persons[i]));
                }
                conditions.Add(
                    $"EXISTS (SELECT 1 FROM json_each(m.persons) WHERE json_each.value IN ({string.Join(",", placeholders)}))");
            }

            if (!string.IsNullOrEmpty(location))
            {
                conditions.Add("m.location LIKE @location");
                parameters.Add(new SqliteParameter("@location", $"%{location}%"));
            }

            if (entities is { Count: > 0 })
            {
                var placeholders = new List<string>();
                for (var i = 0; i < entities.Count; i++)
                {
                    var paramName = $"@entity{i}";
                    placeholders.Add(paramName);
                    parameters.Add(new SqliteParameter(paramName, entities[i]));
                }
                conditions.Add(
                    $"EXISTS (SELECT 1 FROM json_each(m.entities) WHERE json_each.value IN ({string.Join(",", placeholders)}))");
            }

            if (timestampRange is not null)
            {
                conditions.Add("m.timestamp >= @startTime AND m.timestamp <= @endTime");
                parameters.Add(new SqliteParameter("@startTime", timestampRange.Value.Start));
                parameters.Add(new SqliteParameter("@endTime", timestampRange.Value.End));
            }

            var whereClause = string.Join(" AND ", conditions);

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = $"SELECT m.* FROM {tableName} m WHERE {whereClause} LIMIT @topK";
            cmd.Parameters.AddWithValue("@topK", topK);
            foreach (var p in parameters)
                cmd.Parameters.Add(p);

            return ReadEntries(cmd);
        }
        catch (Exception ex)
        {
            _logger.LogError("Error during structured search: {Error}", ex.Message);
            return [];
        }
    }

    /// <summary>全メモリエントリを取得する。</summary>
    public IReadOnlyList<MemoryEntry> GetAllEntries()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {_options.TableName}";
        return ReadEntries(cmd);
    }

    /// <summary>大量データ挿入後のクエリ性能を最適化する。</summary>
    public void Optimize()
    {
        _connection.Execute("ANALYZE");
        _logger.LogInformation("Database optimized (ANALYZE)");
    }

    /// <summary>全データを消去して再初期化する。</summary>
    public void Clear(SqliteSchemaManager schemaManager)
    {
        schemaManager.DropAll(_connection);
        schemaManager.EnsureCreated(_connection);
        _logger.LogInformation("Database cleared and reinitialized");
    }

    private int GetRowCount()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {_options.TableName}";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static List<MemoryEntry> ReadEntries(SqliteCommand cmd)
    {
        var entries = new List<MemoryEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new MemoryEntry
            {
                EntryId = reader.GetString(reader.GetOrdinal("entry_id")),
                LosslessRestatement = reader.GetString(reader.GetOrdinal("lossless_restatement")),
                Keywords = DeserializeStringList(reader, "keywords"),
                Timestamp = reader.IsDBNull(reader.GetOrdinal("timestamp"))
                    ? null : reader.GetString(reader.GetOrdinal("timestamp")),
                Location = reader.IsDBNull(reader.GetOrdinal("location"))
                    ? null : reader.GetString(reader.GetOrdinal("location")),
                Persons = DeserializeStringList(reader, "persons"),
                Entities = DeserializeStringList(reader, "entities"),
                Topic = reader.IsDBNull(reader.GetOrdinal("topic"))
                    ? null : reader.GetString(reader.GetOrdinal("topic"))
            });
        }
        return entries;
    }

    private static IReadOnlyList<string> DeserializeStringList(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        if (reader.IsDBNull(ordinal)) return [];
        var json = reader.GetString(ordinal);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static byte[] VectorToBlob(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static string EscapeFts(string text)
    {
        return text.Replace("\"", "\"\"");
    }

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        await _connection.DisposeAsync();
    }
}
