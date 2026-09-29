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
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        var trimmed = false;
        ClipWriteResult result;
        await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            result = await InsertSnapshotAsync(connection, transaction, snapshot, null, false, cancellationToken);
            if (result.IsNew && Interlocked.Increment(ref _insertsSinceTrim) >= TrimInterval)
            {
                Interlocked.Exchange(ref _insertsSinceTrim, 0);
                await TrimAsync(connection, transaction, historyLimit, cancellationToken);
                trimmed = true;
            }
            await transaction.CommitAsync(cancellationToken);
        }
        if (trimmed) Execute(connection, "PRAGMA incremental_vacuum;");
        return result;
    }, cancellationToken);

    /// <summary>导入一批旧 Ditto 记录。迁移按批流式调用，只有最后一批 markComplete 才写完成标记并清理。</summary>
    public Task<int> ImportLegacyBatchAsync(
        IReadOnlyList<(ClipboardSnapshot Snapshot, long LegacyId, bool Favorite)> snapshots,
        int historyLimit,
        bool markComplete = true,
        CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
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
        await transaction.CommitAsync(cancellationToken);
        return imported;
    }, cancellationToken);

    public async Task SetFavoriteAsync(long clipId, bool isFavorite) =>
        await ExecuteAsync("UPDATE clips SET is_favorite = $value WHERE id = $id;", clipId, isFavorite ? 1 : 0);

    public async Task<bool> IsFavoriteAsync(long clipId) =>
        await ReadFlagAsync("SELECT is_favorite FROM clips WHERE id = $id;", clipId);

    public async Task SetPinnedAsync(long clipId, bool isPinned) =>
        await ExecuteAsync("UPDATE clips SET is_pinned = $value WHERE id = $id;", clipId, isPinned ? 1 : 0);

    public async Task<bool> IsPinnedAsync(long clipId) =>
        await ReadFlagAsync("SELECT is_pinned FROM clips WHERE id = $id;", clipId);

    public Task DeleteAsync(long clipId) =>
        Task.Run(() => ExecuteAsync("DELETE FROM clips WHERE id = $id;", clipId, null));

    public Task<int> ClearUnfavoritedAsync() => Task.Run(async () =>
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clips WHERE is_favorite = 0 AND is_pinned = 0 AND kind <> 'snippet';";
        var removed = await command.ExecuteNonQueryAsync();
        Execute(connection, "PRAGMA incremental_vacuum;");
        return removed;
    });

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await SetSettingAsync(connection, transaction, key, value, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task TrimAsync(int historyLimit, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await TrimAsync(connection, transaction, historyLimit, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        Execute(connection, "PRAGMA incremental_vacuum;");
    }, cancellationToken);

    public async Task<string> QuickCheckAsync()
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "unknown";
    }

    /// <summary>新建或更新片段模板。片段是 kind = 'snippet' 的记录：不参与去重、不会被上限清理。</summary>
    public Task<long> SaveSnippetAsync(long? id, string title, string body) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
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
        await transaction.CommitAsync();
        return clipId;
    });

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
                (content_hash, text, kind, source_app, created_at, is_favorite, legacy_id, pinyin)
            VALUES ($hash, $text, $kind, $source, $created, $favorite, $legacy, $pinyin);
            """;
        command.Parameters.AddWithValue("$hash", snapshot.ContentHash);
        command.Parameters.AddWithValue("$text", snapshot.Text);
        command.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
        command.Parameters.AddWithValue("$source", snapshot.SourceApp);
        command.Parameters.AddWithValue("$created", snapshot.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
        command.Parameters.AddWithValue("$legacy", legacyId is null ? DBNull.Value : legacyId.Value);
        command.Parameters.AddWithValue("$pinyin", PinyinIndex.Build(snapshot.Text));
        var isNew = await command.ExecuteNonQueryAsync(cancellationToken) == 1;

        long id;
        if (!isNew)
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
                // 同哈希意味着内容相同：只刷新来源与时间把它顶到最前，不重写正文，避免无谓地重建全文索引
                await using var updateCommand = connection.CreateCommand();
                updateCommand.Transaction = transaction;
                updateCommand.CommandText = "UPDATE clips SET kind = $kind, source_app = $source, created_at = $created WHERE id = $id;";
                updateCommand.Parameters.AddWithValue("$kind", KindToStorage(snapshot.Kind));
                updateCommand.Parameters.AddWithValue("$source", snapshot.SourceApp);
                updateCommand.Parameters.AddWithValue("$created", snapshot.CreatedAt.ToUnixTimeMilliseconds());
                updateCommand.Parameters.AddWithValue("$id", id);
                await updateCommand.ExecuteNonQueryAsync(cancellationToken);
            }
            return new ClipWriteResult(id, false);
        }

        await using (var idCommand = connection.CreateCommand())
        {
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid();";
            id = Convert.ToInt64(await idCommand.ExecuteScalarAsync(cancellationToken));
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
        if (snapshot.Thumbnail is { } thumbnail)
        {
            await InsertThumbnailAsync(connection, transaction, id, thumbnail, cancellationToken);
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

    private async Task ExecuteAsync(string sql, long id, object? value)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        if (value is not null) command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync();
    }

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
