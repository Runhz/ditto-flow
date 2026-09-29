using System.IO;
using Microsoft.Data.Sqlite;
using DittoFlow.Models;

namespace DittoFlow.Services;

/// <summary>
/// SQLite 存储层。Microsoft.Data.Sqlite 的 *Async 实际同步执行，所以对外的读写入口统一包在 Task.Run 里，
/// 保证 UI 线程永远不直接碰磁盘。拆成多个 partial：本文件是列表查询，Schema / Writes / Extras 各管一块。
/// </summary>
public sealed partial class ClipRepository
{
    /// <summary>列表只取文本前缀：长文本全文只在粘贴/预览时按需读取，避免每行常驻一份完整字符串。</summary>
    public const int ListTextPrefixLength = 300;
    private const string ListColumns = """
        c.id, substr(c.text, 1, 300), c.kind, c.source_app, c.created_at, c.is_favorite, c.is_pinned,
        length(c.text), t.width, t.height, c.title
        """;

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
            DefaultTimeout = 5,
            // foreign_keys 是连接级设置：写进连接串，连接池新开的物理连接也会启用级联删除
            ForeignKeys = true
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

    /// <summary>FTS5 trigram 索引是否可用；不可用时搜索自动退回 LIKE 全表扫描。</summary>
    public bool FullTextSearchEnabled { get; private set; }

    public Task<ClipPage> GetClipsAsync(
        string searchText,
        string filter,
        ClipCursor? cursor,
        int limit = 100,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => QueryClipsAsync(searchText, filter, cursor, limit, cancellationToken), cancellationToken);

    private async Task<ClipPage> QueryClipsAsync(
        string searchText,
        string filter,
        ClipCursor? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 200);
        var query = BuildFilter(searchText, filter);
        var where = query.Where;
        if (cursor is not null)
        {
            // 排序键是 (is_pinned, created_at, id)，游标必须包含 is_pinned，否则置顶项结束的页会漏掉较新的普通项
            where += " AND (c.is_pinned < $cursorPinned OR (c.is_pinned = $cursorPinned AND (c.created_at < $cursorTime OR (c.created_at = $cursorTime AND c.id < $cursorId))))";
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ListColumns}
            FROM clips c LEFT JOIN clip_thumbs t ON t.clip_id = c.id
            WHERE {where}
            ORDER BY c.is_pinned DESC, c.created_at DESC, c.id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit + 1);
        query.Bind(command);
        if (cursor is not null)
        {
            command.Parameters.AddWithValue("$cursorTime", cursor.Value.CreatedAtUnixMilliseconds);
            command.Parameters.AddWithValue("$cursorId", cursor.Value.Id);
            command.Parameters.AddWithValue("$cursorPinned", cursor.Value.IsPinned ? 1 : 0);
        }

        var items = new List<ClipItem>(limit + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) items.Add(ReadItem(reader));
        }

        ClipCursor? nextCursor = null;
        if (items.Count > limit)
        {
            items.RemoveAt(items.Count - 1);
            var last = items[^1];
            nextCursor = new ClipCursor(last.CreatedAt.ToUnixTimeMilliseconds(), last.Id, last.IsPinned);
        }

        // 翻页时总数不变，只在第一页统计
        var total = -1;
        if (cursor is null)
        {
            await using var countCommand = connection.CreateCommand();
            countCommand.CommandText = $"SELECT COUNT(*) FROM clips c WHERE {query.Where};";
            query.Bind(countCommand);
            total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));
        }
        return new ClipPage(items, nextCursor, total);
    }
}
