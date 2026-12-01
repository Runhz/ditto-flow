using System.IO;
using Microsoft.Data.Sqlite;

namespace DittoFlow.Services;

public sealed partial class ClipRepository
{
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // auto_vacuum 只能在建第一张表之前设置：新库直接用增量模式，删除后空间可以逐步归还给文件系统
        using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            if (Convert.ToInt64(probe.ExecuteScalar()) == 0)
            {
                probe.CommandText = "PRAGMA auto_vacuum = INCREMENTAL;";
                probe.ExecuteNonQuery();
            }
        }

        Execute(connection, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS clips (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                content_hash TEXT NOT NULL UNIQUE,
                text TEXT NOT NULL DEFAULT '',
                kind TEXT NOT NULL,
                source_app TEXT NOT NULL DEFAULT '',
                created_at INTEGER NOT NULL,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                legacy_id INTEGER UNIQUE
            );
            CREATE TABLE IF NOT EXISTS clip_formats (
                clip_id INTEGER NOT NULL REFERENCES clips(id) ON DELETE CASCADE,
                format TEXT NOT NULL,
                data BLOB NOT NULL,
                PRIMARY KEY (clip_id, format)
            );
            CREATE TABLE IF NOT EXISTS clip_thumbs (
                clip_id INTEGER PRIMARY KEY REFERENCES clips(id) ON DELETE CASCADE,
                width INTEGER NOT NULL,
                height INTEGER NOT NULL,
                data BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS clips_order ON clips(created_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS clips_kind ON clips(kind, created_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS clips_favorite ON clips(is_favorite, created_at DESC, id DESC);
            """);

        // 旧版库逐列补齐；索引和 FTS 依赖这些列，必须在补列之后再建，否则升级时启动即崩溃
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = connection.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(clips);";
            using var reader = info.ExecuteReader();
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        foreach (var (column, definition) in new[]
                 {
                     ("is_pinned", "INTEGER NOT NULL DEFAULT 0"),
                     ("pinyin", "TEXT"),
                     ("ocr_text", "TEXT"),
                     ("title", "TEXT NOT NULL DEFAULT ''")
                 })
        {
            if (!columns.Contains(column)) Execute(connection, $"ALTER TABLE clips ADD COLUMN {column} {definition};");
        }
        Execute(connection, "CREATE INDEX IF NOT EXISTS clips_pinned ON clips(is_pinned DESC, created_at DESC, id DESC);");

        FullTextSearchEnabled = TryInitializeFullText(connection);
    }

    private const string UpdateFtsTriggerSql = """
        CREATE TRIGGER clips_fts_au AFTER UPDATE OF text, pinyin, ocr_text, source_app, title ON clips
        WHEN old.text IS NOT new.text
          OR old.pinyin IS NOT new.pinyin
          OR old.ocr_text IS NOT new.ocr_text
          OR old.source_app IS NOT new.source_app
          OR old.title IS NOT new.title
        BEGIN
            INSERT INTO clips_fts(clips_fts, rowid, text, pinyin, ocr_text, source_app, title)
            VALUES ('delete', old.id, old.text, old.pinyin, old.ocr_text, old.source_app, old.title);
            INSERT INTO clips_fts(rowid, text, pinyin, ocr_text, source_app, title)
            VALUES (new.id, new.text, new.pinyin, new.ocr_text, new.source_app, new.title);
        END;
        """;

    private static bool TryInitializeFullText(SqliteConnection connection)
    {
        try
        {
            using var probe = connection.CreateCommand();
            probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'clips_fts';";
            var exists = Convert.ToInt64(probe.ExecuteScalar()) > 0;
            if (exists)
            {
                EnsureUpdatedFtsTrigger(connection);
                return true;
            }

            using var transaction = connection.BeginTransaction();
            // 外部内容表：索引不重复存正文，触发器保持与 clips 同步；trigram 支持中英文任意子串匹配
            Execute(connection, $"""
                CREATE VIRTUAL TABLE clips_fts USING fts5(
                    text, pinyin, ocr_text, source_app, title,
                    content='clips', content_rowid='id', tokenize='trigram');
                CREATE TRIGGER clips_fts_ai AFTER INSERT ON clips BEGIN
                    INSERT INTO clips_fts(rowid, text, pinyin, ocr_text, source_app, title)
                    VALUES (new.id, new.text, new.pinyin, new.ocr_text, new.source_app, new.title);
                END;
                CREATE TRIGGER clips_fts_ad AFTER DELETE ON clips BEGIN
                    INSERT INTO clips_fts(clips_fts, rowid, text, pinyin, ocr_text, source_app, title)
                    VALUES ('delete', old.id, old.text, old.pinyin, old.ocr_text, old.source_app, old.title);
                END;
                {UpdateFtsTriggerSql}
                INSERT INTO clips_fts(clips_fts) VALUES ('rebuild');
                """, transaction);
            transaction.Commit();
            return true;
        }
        catch (SqliteException exception)
        {
            App.LogDebug($"FTS5 unavailable, falling back to LIKE search: {exception.Message}");
            return false;
        }
    }

    private static void EnsureUpdatedFtsTrigger(SqliteConnection connection)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'clips_fts_au';";
        var existingSql = Convert.ToString(check.ExecuteScalar());
        if (existingSql is not null && existingSql.Contains("WHEN old.text IS NOT new.text", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        Execute(connection, $"""
            DROP TRIGGER IF EXISTS clips_fts_au;
            {UpdateFtsTriggerSql}
            """, transaction);
        transaction.Commit();
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 旧库（auto_vacuum = NONE）大量删除后会留下巨量空闲页：线上库 254MB 里 96% 是空闲页，真实数据不到 10MB。
    /// 首次检测到时先 VACUUM INTO 做一份完整备份，再整库压缩并切到增量模式，之后每次清理都会顺手归还空间。
    /// VACUUM 本身是事务性的，中途失败原库保持不变。
    /// </summary>
    public Task<(bool Compacted, long BytesBefore, long BytesAfter)> CompactIfNeededAsync() => Task.Run(async () =>
    {
        await using var connection = await OpenAsync();
        var autoVacuum = await ScalarAsync(connection, "PRAGMA auto_vacuum;");
        var pages = await ScalarAsync(connection, "PRAGMA page_count;");
        var free = await ScalarAsync(connection, "PRAGMA freelist_count;");
        var before = new FileInfo(DatabasePath).Length;
        if (autoVacuum != 0 || free < 256 || free * 4 < pages) return (false, before, before);

        var backupDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!, "backup");
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, $"history-before-compact-{DateTime.Now:yyyyMMdd-HHmmss}.db");
        await using (var backup = connection.CreateCommand())
        {
            backup.CommandText = "VACUUM INTO $path;";
            backup.Parameters.AddWithValue("$path", backupPath);
            await backup.ExecuteNonQueryAsync();
        }

        Execute(connection, "PRAGMA auto_vacuum = INCREMENTAL;");
        Execute(connection, "VACUUM;");
        Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        var after = new FileInfo(DatabasePath).Length;
        App.LogDebug($"Database compacted: {before} -> {after} bytes, backup at {backupPath}");
        return (true, before, after);
    });

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
