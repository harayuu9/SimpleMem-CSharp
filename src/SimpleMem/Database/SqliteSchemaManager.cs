using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SimpleMem.Configuration;

namespace SimpleMem.Database;

/// <summary>
/// メモリエントリ用SQLiteスキーマの初期化管理。sqlite-vec + FTS5対応。
/// </summary>
public sealed class SqliteSchemaManager(SimpleMemOptions options, ILogger<SqliteSchemaManager> logger)
{
    public void EnsureCreated(SqliteConnection connection)
    {
        var tableName = options.TableName;
        var dimension = options.EmbeddingDimension;

        // メインテーブル
        connection.Execute($"""
            CREATE TABLE IF NOT EXISTS {tableName} (
                rowid                INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id             TEXT NOT NULL UNIQUE,
                lossless_restatement TEXT NOT NULL,
                keywords             TEXT,
                timestamp            TEXT,
                location             TEXT,
                persons              TEXT,
                entities             TEXT,
                topic                TEXT
            )
            """);

        // インデックス
        connection.Execute($"CREATE INDEX IF NOT EXISTS idx_{tableName}_entry_id ON {tableName}(entry_id)");
        connection.Execute($"CREATE INDEX IF NOT EXISTS idx_{tableName}_timestamp ON {tableName}(timestamp)");

        // ベクトルインデックス (sqlite-vec)
        var vecTableName = $"{tableName}_vec";
        var exists = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name",
            new SqliteParameter("@name", vecTableName));

        if (exists == 0)
        {
            connection.Execute($"CREATE VIRTUAL TABLE {vecTableName} USING vec0(embedding float[{dimension}])");
            logger.LogInformation("Created vector table: {Table} (dim={Dimension})", vecTableName, dimension);
        }

        // FTS5全文検索インデックス
        var ftsTableName = $"{tableName}_fts";
        exists = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name",
            new SqliteParameter("@name", ftsTableName));

        if (exists == 0)
        {
            connection.Execute($"CREATE VIRTUAL TABLE {ftsTableName} USING fts5(lossless_restatement, content='{tableName}', content_rowid='rowid')");

            // FTS5同期用トリガー
            connection.Execute($"""
                CREATE TRIGGER IF NOT EXISTS {tableName}_ai AFTER INSERT ON {tableName} BEGIN
                    INSERT INTO {ftsTableName}(rowid, lossless_restatement) VALUES (new.rowid, new.lossless_restatement);
                END
                """);

            connection.Execute($"""
                CREATE TRIGGER IF NOT EXISTS {tableName}_ad AFTER DELETE ON {tableName} BEGIN
                    INSERT INTO {ftsTableName}({ftsTableName}, rowid, lossless_restatement) VALUES('delete', old.rowid, old.lossless_restatement);
                END
                """);

            connection.Execute($"""
                CREATE TRIGGER IF NOT EXISTS {tableName}_au AFTER UPDATE ON {tableName} BEGIN
                    INSERT INTO {ftsTableName}({ftsTableName}, rowid, lossless_restatement) VALUES('delete', old.rowid, old.lossless_restatement);
                    INSERT INTO {ftsTableName}(rowid, lossless_restatement) VALUES (new.rowid, new.lossless_restatement);
                END
                """);

            logger.LogInformation("Created FTS5 table with sync triggers: {Table}", ftsTableName);
        }

        logger.LogInformation("Schema initialized for table: {Table}", tableName);
    }

    public void DropAll(SqliteConnection connection)
    {
        var tableName = options.TableName;
        connection.Execute($"DROP TRIGGER IF EXISTS {tableName}_ai");
        connection.Execute($"DROP TRIGGER IF EXISTS {tableName}_ad");
        connection.Execute($"DROP TRIGGER IF EXISTS {tableName}_au");
        connection.Execute($"DROP TABLE IF EXISTS {tableName}_fts");
        connection.Execute($"DROP TABLE IF EXISTS {tableName}_vec");
        connection.Execute($"DROP TABLE IF EXISTS {tableName}");
        logger.LogInformation("Dropped all tables for: {Table}", tableName);
    }
}

/// <summary>
/// SqliteConnectionのコマンド実行を簡略化する拡張メソッド群。
/// </summary>
internal static class SqliteExtensions
{
    public static void Execute(this SqliteConnection connection, string sql, params SqliteParameter[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters)
            cmd.Parameters.Add(p);
        cmd.ExecuteNonQuery();
    }

    public static T ExecuteScalar<T>(this SqliteConnection connection, string sql, params SqliteParameter[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var p in parameters)
            cmd.Parameters.Add(p);
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T));
    }
}
