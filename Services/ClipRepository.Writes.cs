using System.Text;
using Microsoft.Data.Sqlite;
using DittoFlow.Models;

namespace DittoFlow.Services;

public sealed partial class ClipRepository
{
    /// <summary>每新增这么多条才做一次按上限清理：清理要扫描全部非收藏记录，没必要每次复制都跑。</summary>
    private const int TrimInterval = 20;
    private int _insertsSinceTrim;

    public Task<ClipItem?> GetClipAsync(long id, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ListColumns}
            FROM clips c LEFT JOIN clip_thumbs t ON t.clip_id = c.id
            WHERE c.id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadItem(reader) : null;
    }, cancellationToken);

    public Task<ClipWriteResult> AddSnapshotAsync(
        ClipboardSnapshot snapshot,
        int historyLimit,
        CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            var result = await InsertSnapshotAsync(connection, transaction, snapshot, null, false, cancellationToken);
            var trimmed = false;
            if (result.IsNew && Interlocked.Increment(ref _insertsSinceTrim) >= TrimInterval)
            {
                Interlocked.Exchange(ref _insertsSinceTrim, 0);
                await TrimAsync(connection, transaction, historyLimit, cancellationToken);
                trimmed = true;
            }
            return (result, trimmed);
        }, cancellationToken);

    /// <summary>导入一批旧 Ditto 记录。迁移按批流式调用，只有最后一批 markComplete 才写完成标记并清理。</summary>
    public Task<int> ImportLegacyBatchAsync(
        IReadOnlyList<(ClipboardSnapshot Snapshot, long LegacyId, bool Favorite)> snapshots,
        int historyLimit,
        bool markComplete = true,
        CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            var imported = 0;
            foreach (var entry in snapshots)
            {
                var write = await InsertSnapshotAsync(connection, transaction, entry.Snapshot, entry.LegacyId, entry.Favorite, cancellationToken);
                if (write.IsNew) imported++;
            }
            if (markComplete)
            {
                await SetSettingAsync(connection, transaction, "ditto_migration_v1", "complete", cancellationToken);
                await TrimAsync(connection, transaction, historyLimit, cancellationToken);
            }
            return imported;
        }, cancellationToken: cancellationToken);

    public Task TouchClipAsync(long id, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            var maxCreatedAt = await GetMaxCreatedAtAsync(connection, transaction, cancellationToken);
            var nextCreatedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), maxCreatedAt + 1);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE clips SET created_at = $created WHERE id = $id;";
            command.Parameters.AddWithValue("$created", nextCreatedAt);
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken: cancellationToken);

    public Task SetFavoriteAsync(long clipId, bool isFavorite) =>
        ExecuteAsync("UPDATE clips SET is_favorite = $value WHERE id = $id;", clipId, isFavorite ? 1 : 0);

    public async Task<bool> IsFavoriteAsync(long clipId) =>
        await ReadFlagAsync("SELECT is_favorite FROM clips WHERE id = $id;", clipId);

    public Task SetPinnedAsync(long clipId, bool isPinned) =>
        ExecuteAsync("UPDATE clips SET is_pinned = $value WHERE id = $id;", clipId, isPinned ? 1 : 0);

    public async Task<bool> IsPinnedAsync(long clipId) =>
        await ReadFlagAsync("SELECT is_pinned FROM clips WHERE id = $id;", clipId);

    public Task DeleteAsync(long clipId) =>
        ExecuteAsync("DELETE FROM clips WHERE id = $id;", clipId, null);

    public Task<int> ClearUnfavoritedAsync() =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM clips WHERE is_favorite = 0 AND is_pinned = 0 AND kind <> 'snippet';";
            return await command.ExecuteNonQueryAsync();
        }, vacuumAfterCommit: true);

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
    }

    public Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            (connection, transaction) => SetSettingAsync(connection, transaction, key, value, cancellationToken),
            cancellationToken: cancellationToken);

    public Task TrimAsync(int historyLimit, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            (connection, transaction) => TrimAsync(connection, transaction, historyLimit, cancellationToken),
            vacuumAfterCommit: true,
            cancellationToken: cancellationToken);

    public async Task<string> QuickCheckAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "unknown";
    }

    /// <summary>新建或更新片段模板。片段是 kind = 'snippet' 的记录：不参与去重、不会被上限清理。</summary>
    public Task<long> SaveSnippetAsync(long? id, string title, string body) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            var pinyin = PinyinIndex.Build(title + " " + body);
            long clipId;
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                if (id is null)
                {
                    command.CommandText = """
                        INSERT INTO clips (content_hash, text, kind, source_app, created_at, title, pinyin)
                        VALUES ($hash, $text, 'snippet', '片段', $created, $title, $pinyin);
                        SELECT last_insert_rowid();
                        """;
                    command.Parameters.AddWithValue("$hash", "snippet:" + Guid.NewGuid().ToString("N"));
                    command.Parameters.AddWithValue("$created", DateTimeOffset.Now.ToUnixTimeMilliseconds());
                }
                else
                {
                    command.CommandText = "UPDATE clips SET text = $text, title = $title, pinyin = $pinyin WHERE id = $id AND kind = 'snippet'; SELECT $id;";
                    command.Parameters.AddWithValue("$id", id.Value);
                }
                command.Parameters.AddWithValue("$text", body);
                command.Parameters.AddWithValue("$title", title);
                command.Parameters.AddWithValue("$pinyin", pinyin);
                clipId = Convert.ToInt64(await command.ExecuteScalarAsync());
            }
            await using (var format = connection.CreateCommand())
            {
                format.Transaction = transaction;
                format.CommandText = "INSERT OR REPLACE INTO clip_formats (clip_id, format, data) VALUES ($id, 'UnicodeText', $data);";
                format.Parameters.AddWithValue("$id", clipId);
                format.Parameters.Add("$data", SqliteType.Blob).Value = Encoding.UTF8.GetBytes(body);
                await format.ExecuteNonQueryAsync();
            }
            return clipId;
        });

    private sealed record ClipMatch(long Id, bool IsPinned, bool IsFavorite);

    private static bool IsTextKind(ClipKind kind) =>
        kind is ClipKind.Text or ClipKind.Code or ClipKind.Link or ClipKind.Color;

    private static async Task<ClipWriteResult> InsertSnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ClipboardSnapshot snapshot,
        long? legacyId,
        bool favorite,
        CancellationToken cancellationToken)
    {
        if (legacyId is not null)
        {
            return await InsertLegacySnapshotAsync(connection, transaction, snapshot, legacyId.Value, favorite, cancellationToken);
        }

        var maxCreatedAt = await GetMaxCreatedAtAsync(connection, transaction, cancellationToken);
        var nextCreatedAt = Math.Max(snapshot.CreatedAt.ToUnixTimeMilliseconds(), maxCreatedAt + 1);
        var pinyin = PinyinIndex.Build(snapshot.Text);

        var matches = await FindMatchesByHashAsync(connection, transaction, snapshot.ContentHash, cancellationToken);
        if (matches.Count == 0 && IsTextKind(snapshot.Kind) && !string.IsNullOrEmpty(snapshot.Text))
        {
            matches = await FindLegacyTextMatchesAsync(connection, transaction, snapshot.Text, cancellationToken);
        }

        if (matches.Count > 0)
        {
            var primaryId = matches[0].Id;
            var isPinned = matches.Any(match => match.IsPinned);
            var isFavorite = favorite || matches.Any(match => match.IsFavorite);

            if (matches.Count > 1)
            {
                await DeleteDuplicateRowsAsync(connection, transaction, matches.Skip(1).Select(match => match.Id), cancellationToken);
            }

            await using (var updateCommand = connection.CreateCommand())
            {
                updateCommand.Transaction = transaction;
                updateCommand.CommandText = """
                    UPDATE clips
                    SET content_hash = $hash,
                        text = $text,
                        kind = $kind,
                        source_app = $source,
                        created_at = $created,
                        is_pinned = $pinned,
                        is_favorite = $fav,
                        pinyin = $pinyin
                    WHERE id = $id;
                    """;
                updateCommand.Parameters.AddWithValue("$hash", snapshot.ContentHash);
                updateCommand.Parameters.AddWithValue("$text", snapshot.Text);
                updateCommand.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
                updateCommand.Parameters.AddWithValue("$source", snapshot.SourceApp);
                updateCommand.Parameters.AddWithValue("$created", nextCreatedAt);
                updateCommand.Parameters.AddWithValue("$pinned", isPinned ? 1 : 0);
                updateCommand.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
                updateCommand.Parameters.AddWithValue("$pinyin", pinyin);
                updateCommand.Parameters.AddWithValue("$id", primaryId);
                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var cleanCommand = connection.CreateCommand())
            {
                cleanCommand.Transaction = transaction;
                cleanCommand.CommandText = """
                    DELETE FROM clip_formats WHERE clip_id = $id;
                    DELETE FROM clip_thumbs WHERE clip_id = $id;
                    """;
                cleanCommand.Parameters.AddWithValue("$id", primaryId);
                await cleanCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertFormatsAndThumbnailAsync(connection, transaction, primaryId, snapshot, cancellationToken);
            return new ClipWriteResult(primaryId, false);
        }

        long id;
        await using (var insertCommand = connection.CreateCommand())
        {
            insertCommand.Transaction = transaction;
            insertCommand.CommandText = """
                INSERT INTO clips
                    (content_hash, text, kind, source_app, created_at, is_favorite, legacy_id, pinyin)
                VALUES ($hash, $text, $kind, $source, $created, $favorite, NULL, $pinyin);
                SELECT last_insert_rowid();
                """;
            insertCommand.Parameters.AddWithValue("$hash", snapshot.ContentHash);
            insertCommand.Parameters.AddWithValue("$text", snapshot.Text);
            insertCommand.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
            insertCommand.Parameters.AddWithValue("$source", snapshot.SourceApp);
            insertCommand.Parameters.AddWithValue("$created", nextCreatedAt);
            insertCommand.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
            insertCommand.Parameters.AddWithValue("$pinyin", pinyin);
            id = Convert.ToInt64(await insertCommand.ExecuteScalarAsync(cancellationToken));
        }

        await InsertFormatsAndThumbnailAsync(connection, transaction, id, snapshot, cancellationToken);
        return new ClipWriteResult(id, true);
    }

    private static async Task<ClipWriteResult> InsertLegacySnapshotAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ClipboardSnapshot snapshot,
        long legacyId,
        bool favorite,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO clips
                (content_hash, text, kind, source_app, created_at, is_favorite, legacy_id, pinyin)
            VALUES ($hash, $text, $kind, $source, $created, $favorite, $legacy, $pinyin);
            """;
        command.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        command.Parameters.AddWithValue("$text", snapshot.Text);
        command.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
        command.Parameters.AddWithValue("$source", snapshot.SourceApp);
        command.Parameters.AddWithValue("$created", snapshot.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
        command.Parameters.AddWithValue("$legacy", legacyId);
        command.Parameters.AddWithValue("$pinyin", PinyinIndex.Build(snapshot.Text));
        var isNew = await command.ExecuteNonQueryAsync(cancellationToken) == 1;

        long id;
        if (!isNew)
        {
            await using var existingCommand = connection.CreateCommand();
            existingCommand.Transaction = transaction;
            existingCommand.CommandText = "SELECT id FROM clips WHERE content_hash = $hash OR legacy_id = $legacy LIMIT 1;";
            existingCommand.Parameters.AddWithValue("$hash", snapshot.ContentHash);
            existingCommand.Parameters.AddWithValue("$legacy", legacyId);
            id = Convert.ToInt64(await existingCommand.ExecuteScalarAsync(cancellationToken));
            return new ClipWriteResult(id, false);
        }

        await using (var idCommand = connection.CreateCommand())
        {
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid();";
            id = Convert.ToInt64(await idCommand.ExecuteScalarAsync(cancellationToken));
        }

        await InsertFormatsAndThumbnailAsync(connection, transaction, id, snapshot, cancellationToken);
        return new ClipWriteResult(id, true);
    }

    private static async Task<long> GetMaxCreatedAtAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(created_at), 0) FROM clips;";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? 0L : Convert.ToInt64(value);
    }

    private static async Task<List<ClipMatch>> FindMatchesByHashAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string contentHash,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, is_pinned, is_favorite
            FROM clips
            WHERE content_hash = $hash
            ORDER BY is_pinned DESC, created_at DESC, id DESC;
            """;
        command.Parameters.AddWithValue("$hash", contentHash);
        return await ReadMatchesAsync(command, cancellationToken);
    }

    private static async Task<List<ClipMatch>> FindLegacyTextMatchesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string text,
        CancellationToken cancellationToken)
    {
        var normText = text.Replace("\r\n", "\n").Replace("\r", "\n");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, is_pinned, is_favorite
            FROM clips
            WHERE kind NOT IN ('image', 'file', 'snippet')
              AND replace(replace(text, char(13) || char(10), char(10)), char(13), char(10)) = $normText
            ORDER BY is_pinned DESC, created_at DESC, id DESC;
            """;
        command.Parameters.AddWithValue("$normText", normText);
        return await ReadMatchesAsync(command, cancellationToken);
    }

    private static async Task<List<ClipMatch>> ReadMatchesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var matches = new List<ClipMatch>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            matches.Add(new ClipMatch(
                reader.GetInt64(0),
                reader.GetInt64(1) == 1,
                reader.GetInt64(2) == 1));
        }
        return matches;
    }

    private static async Task DeleteDuplicateRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<long> duplicateIds,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in duplicateIds.Chunk(500))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var placeholders = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                var paramName = $"$dup_{i}";
                placeholders[i] = paramName;
                command.Parameters.AddWithValue(paramName, chunk[i]);
            }
            command.CommandText = $"DELETE FROM clips WHERE id IN ({string.Join(", ", placeholders)});";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertFormatsAndThumbnailAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long clipId,
        ClipboardSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        foreach (var format in snapshot.Formats.GroupBy(item => item.Format, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
        {
            await using var formatCommand = connection.CreateCommand();
            formatCommand.Transaction = transaction;
            formatCommand.CommandText = "INSERT INTO clip_formats (clip_id, format, data) VALUES ($id, $format, $data);";
            formatCommand.Parameters.AddWithValue("$id", clipId);
            formatCommand.Parameters.AddWithValue("$format", format.Format);
            formatCommand.Parameters.Add("$data", SqliteType.Blob).Value = format.Data;
            await formatCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        if (snapshot.Thumbnail is { } thumbnail)
        {
            await InsertThumbnailAsync(connection, transaction, clipId, thumbnail, cancellationToken);
        }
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
            WHERE is_favorite = 0 AND is_pinned = 0 AND kind <> 'snippet'
              AND id NOT IN (
                  SELECT id FROM clips
                  WHERE is_favorite = 0 AND is_pinned = 0 AND kind <> 'snippet'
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

    private Task ExecuteAsync(string sql, long id, object? value) =>
        ExecuteWriteAsync(async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            if (value is not null) command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync();
        });

    private async Task<bool> ReadFlagAsync(string sql, long id)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        var value = await command.ExecuteScalarAsync();
        return value is not null && value is not DBNull && Convert.ToInt64(value) == 1;
    }
}
