using System.IO;
using Microsoft.Data.Sqlite;
using DittoFlow.Models;

namespace DittoFlow.Services;

public sealed class ClipRepository
{
    private readonly string _connectionString;

    public ClipRepository(string? databasePath = null)
    {
        DatabasePath = databasePath ?? ResolveDefaultDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 5
        }.ToString();
        InitializeDatabase();
    }

    public static string ResolveDefaultDatabasePath()
    {
        try
        {
            if (Directory.Exists(@"D:\"))
            {
                var dPath = @"D:\DittoFlowData\history.db";
                var roamingPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "DittoFlow",
                    "history.db");

                if (!File.Exists(dPath) && File.Exists(roamingPath))
                {
                    Directory.CreateDirectory(@"D:\DittoFlowData");
                    File.Copy(roamingPath, dPath, true);
                    if (File.Exists(roamingPath + "-wal")) File.Copy(roamingPath + "-wal", dPath + "-wal", true);
                    if (File.Exists(roamingPath + "-shm")) File.Copy(roamingPath + "-shm", dPath + "-shm", true);
                }
                return dPath;
            }
        }
        catch
        {
            // fallback
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DittoFlow",
            "history.db");
    }

    public string DatabasePath { get; }

    public async Task<ClipPage> GetClipsAsync(
        string searchText,
        string filter,
        ClipCursor? cursor,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var search = searchText.Trim();
        var clauses = new List<string> { "1 = 1" };
        if (!string.IsNullOrEmpty(search))
        {
            var keywords = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < keywords.Length; i++)
            {
                var kw = keywords[i];
                if (kw.StartsWith('@') && kw.Length > 1)
                {
                    clauses.Add($"c.source_app LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE");
                }
                else
                {
                    clauses.Add($"(c.text LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE OR c.source_app LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE)");
                }
            }
        }
        clauses.Add(filter switch
        {
            "text" => "c.kind NOT IN ('image', 'file')",
            "image" => "c.kind = 'image'",
            "file" => "c.kind = 'file'",
            "favorite" => "c.is_favorite = 1",
            "pinned" => "c.is_pinned = 1",
            _ => "1 = 1"
        });
        if (cursor is not null)
        {
            // 排序键是 (is_pinned, created_at, id)，游标必须包含 is_pinned，否则置顶项结束的页会漏掉较新的普通项
            clauses.Add("(c.is_pinned < $cursorPinned OR (c.is_pinned = $cursorPinned AND (c.created_at < $cursorTime OR (c.created_at = $cursorTime AND c.id < $cursorId))))");
        }

        var where = string.Join(" AND ", clauses);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT c.id, c.text, c.kind, c.source_app, c.created_at, c.is_favorite, c.is_pinned
            FROM clips c
            WHERE {where}
            ORDER BY c.is_pinned DESC, c.created_at DESC, c.id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);
        AddSearchParameters(command, search);
        if (cursor is not null)
        {
            command.Parameters.AddWithValue("$cursorTime", cursor.Value.CreatedAtUnixMilliseconds);
            command.Parameters.AddWithValue("$cursorId", cursor.Value.Id);
            command.Parameters.AddWithValue("$cursorPinned", cursor.Value.IsPinned ? 1 : 0);
        }

        var items = new List<ClipItem>(limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadItem(reader));
            }
        }

        ClipCursor? nextCursor = null;
        if (items.Count > limit)
        {
            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            nextCursor = new ClipCursor(last.CreatedAt.ToUnixTimeMilliseconds(), last.Id, last.IsPinned);
        }

        // 翻页时总数不变，只在第一页统计，避免每页都对全表做一次 LIKE 扫描
        var total = cursor is null ? await CountAsync(connection, search, filter, cancellationToken) : -1;
        return new ClipPage(items, nextCursor, total);
    }

    public async Task<ClipItem?> GetClipAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, text, kind, source_app, created_at, is_favorite, is_pinned
            FROM clips WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadItem(reader) : null;
    }

    public async Task<ClipWriteResult> AddSnapshotAsync(
        ClipboardSnapshot snapshot,
        int historyLimit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var result = await InsertSnapshotAsync(connection, transaction, snapshot, null, false, cancellationToken);
        await TrimAsync(connection, transaction, historyLimit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> ImportLegacyBatchAsync(
        IReadOnlyList<(ClipboardSnapshot Snapshot, long LegacyId, bool Favorite)> snapshots,
        int historyLimit,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var imported = 0;
        foreach (var entry in snapshots)
        {
            if ((await InsertSnapshotAsync(
                    connection,
                    transaction,
                    entry.Snapshot,
                    entry.LegacyId,
                    entry.Favorite,
                    cancellationToken)).IsNew)
            {
                imported++;
            }
        }
        await SetSettingAsync(connection, transaction, "ditto_migration_v1", "complete", cancellationToken);
        await TrimAsync(connection, transaction, historyLimit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return imported;
    }

    public async Task<IReadOnlyList<ClipboardFormatData>> GetFormatsAsync(
        long clipId,
        CancellationToken cancellationToken = default)
    {
        var formats = new List<ClipboardFormatData>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT format, data FROM clip_formats WHERE clip_id = $id ORDER BY format;";
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            formats.Add(new ClipboardFormatData(reader.GetString(0), (byte[])reader[1]));
        }
        return formats;
    }

    public async Task<ClipboardFormatData?> GetImageDataAsync(long clipId, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT format, data FROM clip_formats
            WHERE clip_id = $id AND format IN ('PNG', 'Bitmap', 'CF_DIB')
            ORDER BY CASE format WHEN 'PNG' THEN 0 WHEN 'Bitmap' THEN 1 ELSE 2 END
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ClipboardFormatData(reader.GetString(0), (byte[])reader[1])
            : null;
    }

    public ClipboardFormatData? GetImageData(long clipId)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT format, data FROM clip_formats
            WHERE clip_id = $id AND format IN ('PNG', 'Bitmap', 'CF_DIB')
            ORDER BY CASE format WHEN 'PNG' THEN 0 WHEN 'Bitmap' THEN 1 ELSE 2 END
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", clipId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ClipboardFormatData(reader.GetString(0), (byte[])reader[1])
            : null;
    }

    public async Task SetFavoriteAsync(long clipId, bool isFavorite)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE clips SET is_favorite = $favorite WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        command.Parameters.AddWithValue("$favorite", isFavorite ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> IsFavoriteAsync(long clipId)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_favorite FROM clips WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        var value = await command.ExecuteScalarAsync();
        return value is not null && value is not DBNull && Convert.ToInt64(value) == 1;
    }

    public async Task SetPinnedAsync(long clipId, bool isPinned)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE clips SET is_pinned = $pinned WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        command.Parameters.AddWithValue("$pinned", isPinned ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> IsPinnedAsync(long clipId)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_pinned FROM clips WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        var value = await command.ExecuteScalarAsync();
        return value is not null && value is not DBNull && Convert.ToInt64(value) == 1;
    }

    public async Task DeleteAsync(long clipId)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clips WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<int> ClearUnfavoritedAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clips WHERE is_favorite = 0 AND is_pinned = 0;";
        return await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await SetSettingAsync(connection, transaction, key, value, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task TrimAsync(int historyLimit, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await TrimAsync(connection, transaction, historyLimit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<string> QuickCheckAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "unknown";
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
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
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS clips_order ON clips(created_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS clips_kind ON clips(kind, created_at DESC, id DESC);
            CREATE INDEX IF NOT EXISTS clips_favorite ON clips(is_favorite, created_at DESC, id DESC);
            """;
        command.ExecuteNonQuery();

        try
        {
            using var alterCmd = connection.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE clips ADD COLUMN is_pinned INTEGER NOT NULL DEFAULT 0;";
            alterCmd.ExecuteNonQuery();
        }
        catch
        {
            // Column already exists
        }

        // 旧版数据库没有 is_pinned 列，索引必须在补列之后再建，否则升级时启动即崩溃
        using var indexCmd = connection.CreateCommand();
        indexCmd.CommandText = "CREATE INDEX IF NOT EXISTS clips_pinned ON clips(is_pinned DESC, created_at DESC, id DESC);";
        indexCmd.ExecuteNonQuery();
    }

    private static async Task<ClipWriteResult> InsertSnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ClipboardSnapshot snapshot,
        long? legacyId,
        bool favorite,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO clips
                (content_hash, text, kind, source_app, created_at, is_favorite, legacy_id)
            VALUES ($hash, $text, $kind, $source, $created, $favorite, $legacy);
            """;
        command.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        command.Parameters.AddWithValue("$text", snapshot.Text);
        command.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
        command.Parameters.AddWithValue("$source", snapshot.SourceApp);
        command.Parameters.AddWithValue("$created", snapshot.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
        command.Parameters.AddWithValue("$legacy", legacyId is null ? DBNull.Value : legacyId.Value);
        var isNew = await command.ExecuteNonQueryAsync(cancellationToken) == 1;

        long id;
        if (isNew)
        {
            await using var idCommand = connection.CreateCommand();
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid();";
            id = Convert.ToInt64(await idCommand.ExecuteScalarAsync(cancellationToken));
        }
        else
        {
            await using var existingCommand = connection.CreateCommand();
            existingCommand.Transaction = transaction;
            existingCommand.CommandText = legacyId is null
                ? "SELECT id FROM clips WHERE content_hash = $hash;"
                : "SELECT id FROM clips WHERE content_hash = $hash OR legacy_id = $legacy LIMIT 1;";
            existingCommand.Parameters.AddWithValue("$hash", snapshot.ContentHash);
            if (legacyId is not null) existingCommand.Parameters.AddWithValue("$legacy", legacyId.Value);
            id = Convert.ToInt64(await existingCommand.ExecuteScalarAsync(cancellationToken));
            if (legacyId is null)
            {
                await using var updateCommand = connection.CreateCommand();
                updateCommand.Transaction = transaction;
                updateCommand.CommandText = """
                    UPDATE clips
                    SET text = $text, kind = $kind, source_app = $source, created_at = $created
                    WHERE id = $id;
                    """;
                updateCommand.Parameters.AddWithValue("$text", snapshot.Text);
                updateCommand.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
                updateCommand.Parameters.AddWithValue("$source", snapshot.SourceApp);
                updateCommand.Parameters.AddWithValue("$created", snapshot.CreatedAt.ToUnixTimeMilliseconds());
                updateCommand.Parameters.AddWithValue("$id", id);
                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }
            return new ClipWriteResult(id, false);
        }

        foreach (var format in snapshot.Formats.GroupBy(item => item.Format, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
        {
            await using var formatCommand = connection.CreateCommand();
            formatCommand.Transaction = transaction;
            formatCommand.CommandText = "INSERT INTO clip_formats (clip_id, format, data) VALUES ($id, $format, $data);";
            formatCommand.Parameters.AddWithValue("$id", id);
            formatCommand.Parameters.AddWithValue("$format", format.Format);
            formatCommand.Parameters.Add("$data", SqliteType.Blob).Value = format.Data;
            await formatCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        return new ClipWriteResult(id, true);
    }

    private static async Task TrimAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int historyLimit,
        CancellationToken cancellationToken)
    {
        historyLimit = Math.Clamp(historyLimit, 100, 100000);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM clips
            WHERE is_favorite = 0 AND is_pinned = 0
              AND id NOT IN (
                  SELECT id FROM clips
                  WHERE is_favorite = 0 AND is_pinned = 0
                  ORDER BY created_at DESC, id DESC
                  LIMIT $limit
              );
            """;
        command.Parameters.AddWithValue("$limit", historyLimit);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SetSettingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> CountAsync(
        SqliteConnection connection,
        string search,
        string filter,
        CancellationToken cancellationToken)
    {
        var clauses = new List<string> { "1 = 1" };
        if (!string.IsNullOrEmpty(search))
        {
            var keywords = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < keywords.Length; i++)
            {
                var kw = keywords[i];
                if (kw.StartsWith('@') && kw.Length > 1)
                {
                    clauses.Add($"source_app LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE");
                }
                else
                {
                    clauses.Add($"(text LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE OR source_app LIKE $search_{i} ESCAPE '\\' COLLATE NOCASE)");
                }
            }
        }
        clauses.Add(filter switch
        {
            "text" => "kind NOT IN ('image', 'file')",
            "image" => "kind = 'image'",
            "file" => "kind = 'file'",
            "favorite" => "is_favorite = 1",
            "pinned" => "is_pinned = 1",
            _ => "1 = 1"
        });
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM clips WHERE {string.Join(" AND ", clauses)};";
        AddSearchParameters(command, search);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static void AddSearchParameters(SqliteCommand command, string search)
    {
        if (!string.IsNullOrEmpty(search))
        {
            var keywords = search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (var i = 0; i < keywords.Length; i++)
            {
                var kw = keywords[i];
                if (kw.StartsWith('@') && kw.Length > 1)
                {
                    kw = kw[1..];
                }
                var escaped = kw.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                command.Parameters.AddWithValue($"$search_{i}", $"%{escaped}%");
            }
        }
    }

    private static ClipItem ReadItem(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Text = reader.GetString(1),
        Kind = StorageToKind(reader.GetString(2)),
        SourceApp = string.IsNullOrWhiteSpace(reader.GetString(3)) ? "本机" : reader.GetString(3),
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
        IsFavorite = reader.GetInt64(5) == 1,
        IsPinned = reader.FieldCount > 6 && reader.GetInt64(6) == 1
    };

    private static string KindToStorage(ClipKind kind) => kind switch
    {
        ClipKind.Image => "image",
        ClipKind.File => "file",
        ClipKind.Code => "code",
        ClipKind.Link => "link",
        ClipKind.Color => "color",
        _ => "text"
    };

    private static ClipKind StorageToKind(string kind) => kind switch
    {
        "image" => ClipKind.Image,
        "file" => ClipKind.File,
        "code" => ClipKind.Code,
        "link" => ClipKind.Link,
        "color" => ClipKind.Color,
        _ => ClipKind.Text
    };
}
