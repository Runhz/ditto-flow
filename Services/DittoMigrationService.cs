using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using DataFormats = System.Windows.DataFormats;
using DittoFlow.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace DittoFlow.Services;

public sealed class DittoMigrationService
{
    private readonly ClipRepository _repository;
    private readonly string? _legacyDatabasePath;
    private readonly bool _disableLegacy;

    public DittoMigrationService(
        ClipRepository repository,
        string? legacyDatabasePath = null,
        bool disableLegacy = true)
    {
        _repository = repository;
        _legacyDatabasePath = legacyDatabasePath;
        _disableLegacy = disableLegacy;
    }

    /// <summary>
    /// 旧 Ditto 库一次性导入。整个过程在线程池执行，逐行流式读取、每 100 条提交一批，
    /// 不再把全部记录和图片数据一次性读进内存；中途退出时依靠 legacy_id 唯一约束，下次续导不会重复。
    /// </summary>
    public Task<int> MigrateOnceAsync(int historyLimit, CancellationToken cancellationToken = default) =>
        Task.Run(() => MigrateCoreAsync(historyLimit, cancellationToken), cancellationToken);

    private const int BatchSize = 100;

    private async Task<int> MigrateCoreAsync(int historyLimit, CancellationToken cancellationToken)
    {
        if (string.Equals(
                await _repository.GetSettingAsync("ditto_migration_v1", cancellationToken),
                "complete",
                StringComparison.Ordinal))
        {
            if (_disableLegacy) DisableLegacyDitto();
            return 0;
        }

        if (_disableLegacy) DisableLegacyDitto();
        var sourcePath = ResolveLegacyDatabasePath();
        if (sourcePath is null) return 0;
        var metadata = await LoadLegacyMetadataAsync(cancellationToken);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var clipsCommand = connection.CreateCommand();
        clipsCommand.CommandText = """
            SELECT lID, COALESCE(mText, ''), lDate
            FROM Main
            WHERE bIsGroup = 0
            ORDER BY lDate ASC, lID ASC;
            """;

        var imported = 0;
        var batch = new List<(ClipboardSnapshot Snapshot, long LegacyId, bool Favorite)>(BatchSize);
        await using (var reader = await clipsCommand.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetInt64(0);
                var text = reader.GetString(1);
                var date = reader.GetInt64(2);
                var formats = await LoadLegacyFormatsAsync(connection, id, text, cancellationToken);
                if (formats.Count == 0) continue;
                var kind = formats.Any(item => item.Format == DataFormats.FileDrop)
                    ? ClipKind.File
                    : formats.Any(item => item.Format is "PNG" or "CF_DIB")
                        ? ClipKind.Image
                        : ClipboardMonitor.DetectTextKind(text);
                metadata.TryGetValue(id, out var itemMetadata);
                var source = string.IsNullOrWhiteSpace(itemMetadata.SourceApp) ? "Ditto 历史" : itemMetadata.SourceApp;
                var snapshot = new ClipboardSnapshot(
                    kind == ClipKind.Image ? string.Empty : text,
                    kind,
                    source,
                    formats,
                    DateTimeOffset.FromUnixTimeSeconds(date),
                    ClipboardMonitor.ComputeHash(formats));
                batch.Add((snapshot, id, itemMetadata.Favorite));
                if (batch.Count >= BatchSize)
                {
                    imported += await _repository.ImportLegacyBatchAsync(batch, historyLimit, markComplete: false, cancellationToken);
                    batch.Clear();
                }
            }
        }
        // 最后一批（可能为空）负责写完成标记并按上限清理
        imported += await _repository.ImportLegacyBatchAsync(batch, historyLimit, markComplete: true, cancellationToken);
        return imported;
    }

    public static void DisableLegacyDitto()
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                writable: true);
            runKey?.DeleteValue("Ditto", false);
            Registry.SetValue(@"HKEY_CURRENT_USER\Software\Ditto", "DittoHotKey", 0, RegistryValueKind.DWord);
            Registry.SetValue(@"HKEY_CURRENT_USER\Software\Ditto", "ConnectedToClipboard", 0, RegistryValueKind.DWord);
        }
        catch
        {
            // Migration and clipboard capture still work when legacy settings are inaccessible.
        }

        foreach (var process in Process.GetProcessesByName("Ditto"))
        {
            try
            {
                if (!process.CloseMainWindow() || !process.WaitForExit(1500))
                {
                    process.Kill();
                    process.WaitForExit(1500);
                }
            }
            catch
            {
                // The process may exit while it is being inspected.
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private string? ResolveLegacyDatabasePath()
    {
        if (!string.IsNullOrWhiteSpace(_legacyDatabasePath))
        {
            return File.Exists(_legacyDatabasePath) ? Path.GetFullPath(_legacyDatabasePath) : null;
        }
        var candidates = new[]
        {
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\DittoFlow", "DatabasePath", null) as string,
            Registry.GetValue(@"HKEY_CURRENT_USER\Software\Ditto", "DBPath3", null) as string,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ditto", "Ditto.db")
        };
        return candidates.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
    }

    private static async Task<List<ClipboardFormatData>> LoadLegacyFormatsAsync(
        SqliteConnection connection,
        long clipId,
        string text,
        CancellationToken cancellationToken)
    {
        var formats = new List<ClipboardFormatData>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT strClipBoardFormat, ooData FROM Data WHERE lParentID = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var hasUnicode = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            var format = reader.GetString(0);
            var data = reader.IsDBNull(1) ? [] : (byte[])reader[1];
            switch (format)
            {
                case "CF_UNICODETEXT":
                    if (!string.IsNullOrEmpty(text))
                    {
                        formats.Add(new ClipboardFormatData(DataFormats.UnicodeText, Encoding.UTF8.GetBytes(text)));
                        hasUnicode = true;
                    }
                    break;
                case "HTML Format":
                    formats.Add(new ClipboardFormatData(DataFormats.Html, Encoding.UTF8.GetBytes(DecodeLegacyString(data, Encoding.UTF8))));
                    break;
                case "Rich Text Format":
                    formats.Add(new ClipboardFormatData(DataFormats.Rtf, Encoding.UTF8.GetBytes(DecodeLegacyString(data, Encoding.UTF8))));
                    break;
                case "PNG":
                case "CF_DIB":
                    if (data.Length > 0) formats.Add(new ClipboardFormatData(format, data));
                    break;
                case "CF_HDROP":
                    var paths = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (paths.Length > 0)
                    {
                        formats.Add(new ClipboardFormatData(DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(paths)));
                    }
                    break;
            }
        }
        if (!hasUnicode && !string.IsNullOrEmpty(text) && formats.All(item => item.Format is not "PNG" and not "CF_DIB"))
        {
            formats.Add(new ClipboardFormatData(DataFormats.UnicodeText, Encoding.UTF8.GetBytes(text)));
        }
        return formats.Where(item => item.Data.Length > 0).ToList();
    }

    private static string DecodeLegacyString(byte[] data, Encoding encoding) =>
        encoding.GetString(data).TrimEnd('\0');

    private static async Task<Dictionary<long, (bool Favorite, string SourceApp)>> LoadLegacyMetadataAsync(
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DittoFlow",
            "state.db");
        var result = new Dictionary<long, (bool, string)>();
        if (!File.Exists(path)) return result;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT clip_id, is_favorite, source_app FROM clip_metadata;";
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                result[reader.GetInt64(0)] = (reader.GetInt64(1) == 1, reader.GetString(2));
            }
        }
        catch (SqliteException)
        {
            // Older installations may not have the metadata table.
        }
        return result;
    }
}
