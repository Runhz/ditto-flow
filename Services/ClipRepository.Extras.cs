using System.Text.Json;
using Microsoft.Data.Sqlite;
using DittoFlow.Models;

namespace DittoFlow.Services;

public sealed partial class ClipRepository
{
    public Task<IReadOnlyList<ClipboardFormatData>> GetFormatsAsync(
        long clipId,
        CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<ClipboardFormatData>>(async () =>
    {
        var formats = new List<ClipboardFormatData>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT format, data FROM clip_formats WHERE clip_id = $id ORDER BY format;";
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            formats.Add(new ClipboardFormatData(reader.GetString(0), (byte[])reader[1]));
        }
        return formats;
    }, cancellationToken);

    public Task<ClipboardFormatData?> GetImageDataAsync(long clipId, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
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
    }, cancellationToken);

    /// <summary>读取完整正文。列表只持有 300 字前缀，粘贴、预览、转换前都要走这里。</summary>
    public Task<string> GetTextAsync(long clipId, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT text FROM clips WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken)) ?? string.Empty;
    }, cancellationToken);

    /// <summary>文件类记录的真实路径列表（FileDrop 格式），旧数据没有该格式时按正文逐行解析。</summary>
    public Task<string[]> GetFilePathsAsync(long clipId, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT data FROM clip_formats WHERE clip_id = $id AND format = 'FileDrop'),
                   (SELECT text FROM clips WHERE id = $id);
            """;
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return [];
        if (!reader.IsDBNull(0))
        {
            try
            {
                var paths = JsonSerializer.Deserialize<string[]>((byte[])reader[0]);
                if (paths is { Length: > 0 }) return paths;
            }
            catch (JsonException) { }
        }
        var text = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }, cancellationToken);

    public Task<ClipThumbnail?> GetThumbnailAsync(long clipId, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT width, height, data FROM clip_thumbs WHERE clip_id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ClipThumbnail(reader.GetInt32(0), reader.GetInt32(1), (byte[])reader[2])
            : null;
    }, cancellationToken);

    /// <summary>补存旧记录的缩略图：下次打开面板就只需读几 KB，而不是整张原图。</summary>
    public Task SaveThumbnailAsync(long clipId, ClipThumbnail thumbnail) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await InsertThumbnailAsync(connection, transaction, clipId, thumbnail, CancellationToken.None);
        await transaction.CommitAsync();
    });

    private static async Task InsertThumbnailAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long clipId,
        ClipThumbnail thumbnail,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 记录可能在缩略图生成期间被删除：用 SELECT 限定只写仍存在的记录，避免外键报错
        command.CommandText = """
            INSERT OR REPLACE INTO clip_thumbs (clip_id, width, height, data)
            SELECT $id, $width, $height, $data WHERE EXISTS (SELECT 1 FROM clips WHERE id = $id);
            """;
        command.Parameters.AddWithValue("$id", clipId);
        command.Parameters.AddWithValue("$width", thumbnail.SourceWidth);
        command.Parameters.AddWithValue("$height", thumbnail.SourceHeight);
        command.Parameters.Add("$data", SqliteType.Blob).Value = thumbnail.Data;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>尚未做过文字识别的图片（ocr_text 为 NULL），新图优先。</summary>
    public Task<IReadOnlyList<long>> GetPendingOcrIdsAsync(int limit) => Task.Run<IReadOnlyList<long>>(async () =>
    {
        var ids = new List<long>();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM clips WHERE kind = 'image' AND ocr_text IS NULL ORDER BY created_at DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        return ids;
    });

    public Task SetOcrTextAsync(long clipId, string text) =>
        Task.Run(async () =>
        {
            await using var connection = await OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE clips SET ocr_text = $text WHERE id = $id;";
            command.Parameters.AddWithValue("$id", clipId);
            command.Parameters.AddWithValue("$text", text);
            await command.ExecuteNonQueryAsync();
        });

    public Task<string?> GetOcrTextAsync(long clipId) => Task.Run(async () =>
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ocr_text FROM clips WHERE id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToString(value);
    });

    /// <summary>给升级前的记录补拼音索引（pinyin 为 NULL 的行），分批提交，不含中文的写空串以免重复处理。</summary>
    public Task<int> BackfillPinyinAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var total = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var connection = await OpenAsync(cancellationToken);
            var rows = new List<(long Id, string Source)>();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT id, substr(text, 1, 600), title FROM clips WHERE pinyin IS NULL LIMIT 200;";
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add((reader.GetInt64(0), reader.GetString(2) + " " + reader.GetString(1)));
                }
            }
            if (rows.Count == 0) break;

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (id, source) in rows)
            {
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE clips SET pinyin = $pinyin WHERE id = $id;";
                update.Parameters.AddWithValue("$id", id);
                update.Parameters.AddWithValue("$pinyin", PinyinIndex.Build(source));
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            total += rows.Count;
            if (rows.Count < 200) break;
        }
        return total;
    }, cancellationToken);
}
