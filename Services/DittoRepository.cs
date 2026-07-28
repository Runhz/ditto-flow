using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using DittoFlow.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace DittoFlow.Services;

public sealed partial class DittoRepository
{
    private readonly string _stateDbPath;

    public DittoRepository()
    {
        DatabasePath = ResolveDatabasePath();
        DittoExePath = ResolveDittoExePath();
        var stateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DittoFlow");
        Directory.CreateDirectory(stateDirectory);
        _stateDbPath = Path.Combine(stateDirectory, "state.db");
        InitializeStateDatabase();
    }

    public string DatabasePath { get; }
    public string DittoExePath { get; }

    public async Task<IReadOnlyList<ClipItem>> GetClipsAsync(
        string searchText,
        string filter,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var items = new List<ClipItem>();
        var metadata = await LoadMetadataAsync(cancellationToken);
        var search = searchText.Trim();
        var queryLimit = filter == "favorite" ? Math.Max(limit, 5000) : limit;

        var where = new List<string> { "m.bIsGroup = 0" };
        if (!string.IsNullOrWhiteSpace(search))
        {
            where.Add("m.mText LIKE $search");
        }

        where.Add(filter switch
        {
            "text" => "NOT EXISTS (SELECT 1 FROM Data d1 WHERE d1.lParentID = m.lID AND d1.strClipBoardFormat IN ('PNG', 'CF_DIB', 'CF_HDROP'))",
            "image" => "EXISTS (SELECT 1 FROM Data d2 WHERE d2.lParentID = m.lID AND d2.strClipBoardFormat IN ('PNG', 'CF_DIB'))",
            "file" => "EXISTS (SELECT 1 FROM Data d3 WHERE d3.lParentID = m.lID AND d3.strClipBoardFormat = 'CF_HDROP')",
            _ => "1 = 1"
        });

        var sql = $"""
            WITH ranked AS (
            SELECT
                m.lID,
                m.CRC,
                COALESCE(m.mText, '') AS mText,
                m.lDate,
                COALESCE(m.stickyClipOrder, -2147483647) AS sticky_clip_order,
                COALESCE(m.clipOrder, 0) AS clip_order,
                ROW_NUMBER() OVER (
                    ORDER BY
                        COALESCE(m.stickyClipOrder, -2147483647) DESC,
                        COALESCE(m.clipOrder, 0) DESC,
                        m.lID DESC
                ) AS row_number,
                CASE
                    WHEN EXISTS (SELECT 1 FROM Data di WHERE di.lParentID = m.lID AND di.strClipBoardFormat IN ('PNG', 'CF_DIB')) THEN 'image'
                    WHEN EXISTS (SELECT 1 FROM Data df WHERE df.lParentID = m.lID AND df.strClipBoardFormat = 'CF_HDROP') THEN 'file'
                    ELSE 'text'
                END AS kind
            FROM Main m
            WHERE {string.Join(" AND ", where)}
            )
            SELECT
                r.lID,
                r.CRC,
                r.mText,
                r.lDate,
                r.kind,
                (
                    SELECT CASE WHEN r.row_number <= 12 THEN dp.ooData ELSE NULL END
                    FROM Data dp
                    WHERE dp.lParentID = r.lID AND dp.strClipBoardFormat IN ('PNG', 'CF_DIB')
                    ORDER BY CASE WHEN dp.strClipBoardFormat = 'PNG' THEN 0 ELSE 1 END
                    LIMIT 1
                ) AS image_data,
                (
                    SELECT CASE WHEN r.row_number <= 12 THEN dp.strClipBoardFormat ELSE NULL END
                    FROM Data dp
                    WHERE dp.lParentID = r.lID AND dp.strClipBoardFormat IN ('PNG', 'CF_DIB')
                    ORDER BY CASE WHEN dp.strClipBoardFormat = 'PNG' THEN 0 ELSE 1 END
                    LIMIT 1
                ) AS image_format
            FROM ranked r
            ORDER BY r.sticky_clip_order DESC, r.clip_order DESC, r.lID DESC
            LIMIT $limit;
            """;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$limit", queryLimit);
        if (!string.IsNullOrWhiteSpace(search))
        {
            command.Parameters.AddWithValue("$search", $"%{search}%");
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var crc = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
            var text = reader.GetString(2);
            var unixTime = reader.GetInt64(3);
            var storedKind = reader.GetString(4);
            var kind = DetectKind(text, storedKind);
            var thumbnail = reader.IsDBNull(5)
                ? null
                : DecodeImage((byte[])reader[5], reader.GetString(6));
            metadata.TryGetValue(id, out var itemMetadata);

            var item = new ClipItem
            {
                Id = id,
                Crc = crc,
                Text = text,
                CreatedAt = DateTimeOffset.FromUnixTimeSeconds(unixTime),
                Kind = kind,
                IsFavorite = itemMetadata.IsFavorite,
                SourceApp = string.IsNullOrWhiteSpace(itemMetadata.SourceApp) ? "Ditto 历史" : itemMetadata.SourceApp,
                Thumbnail = thumbnail
            };

            if (filter != "favorite" || item.IsFavorite)
            {
                items.Add(item);
                if (items.Count >= limit)
                {
                    break;
                }
            }
        }

        return items;
    }

    public async Task SetFavoriteAsync(long clipId, bool isFavorite)
    {
        await using var connection = OpenStateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO clip_metadata (clip_id, is_favorite, source_app, updated_at)
            VALUES ($id, $favorite, '', unixepoch())
            ON CONFLICT(clip_id) DO UPDATE SET
                is_favorite = excluded.is_favorite,
                updated_at = unixepoch();
            """;
        command.Parameters.AddWithValue("$id", clipId);
        command.Parameters.AddWithValue("$favorite", isFavorite ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> IsFavoriteAsync(long clipId)
    {
        await using var connection = OpenStateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT is_favorite FROM clip_metadata WHERE clip_id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        var value = await command.ExecuteScalarAsync();
        return value is not null && value is not DBNull && Convert.ToInt64(value) == 1;
    }

    public async Task DeleteMetadataAsync(long clipId)
    {
        await using var connection = OpenStateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM clip_metadata WHERE clip_id = $id;";
        command.Parameters.AddWithValue("$id", clipId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RecordSourceForLatestClipAsync(string sourceApp)
    {
        if (string.IsNullOrWhiteSpace(sourceApp) || !File.Exists(DatabasePath))
        {
            return;
        }

        await Task.Delay(350);
        var dittoConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        long clipId;
        await using (var connection = new SqliteConnection(dittoConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT lID FROM Main WHERE bIsGroup = 0 ORDER BY lDate DESC, lID DESC LIMIT 1;";
            var result = await command.ExecuteScalarAsync();
            if (result is null || result is DBNull)
            {
                return;
            }

            clipId = Convert.ToInt64(result);
        }

        await using var stateConnection = OpenStateConnection();
        await stateConnection.OpenAsync();
        await using var stateCommand = stateConnection.CreateCommand();
        stateCommand.CommandText = """
            INSERT INTO clip_metadata (clip_id, is_favorite, source_app, updated_at)
            VALUES ($id, 0, $source, unixepoch())
            ON CONFLICT(clip_id) DO UPDATE SET
                source_app = excluded.source_app,
                updated_at = unixepoch();
            """;
        stateCommand.Parameters.AddWithValue("$id", clipId);
        stateCommand.Parameters.AddWithValue("$source", sourceApp);
        await stateCommand.ExecuteNonQueryAsync();
    }

    public async Task<string> QuickCheckAsync()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "unknown";
    }

    private void InitializeStateDatabase()
    {
        using var connection = OpenStateConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS clip_metadata (
                clip_id INTEGER PRIMARY KEY,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                source_app TEXT NOT NULL DEFAULT '',
                updated_at INTEGER NOT NULL DEFAULT (unixepoch())
            );
            """;
        command.ExecuteNonQuery();
    }

    private async Task<Dictionary<long, (bool IsFavorite, string SourceApp)>> LoadMetadataAsync(
        CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<long, (bool, string)>();
        await using var connection = OpenStateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT clip_id, is_favorite, source_app FROM clip_metadata;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            metadata[reader.GetInt64(0)] = (reader.GetInt64(1) == 1, reader.GetString(2));
        }

        return metadata;
    }

    private SqliteConnection OpenStateConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _stateDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        };
        return new SqliteConnection(builder.ToString());
    }

    private static string ResolveDatabasePath()
    {
        var roaming = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Ditto",
            "Ditto.db");
        var candidates = new[]
        {
            Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\DittoFlow",
                "DatabasePath",
                null) as string,
            Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Ditto",
                "DBPath3",
                null) as string,
            roaming
        };

        foreach (var candidate in candidates.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException("找不到 Ditto 历史数据库。", roaming);
    }

    private static string ResolveDittoExePath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Engine", "Ditto.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ditto", "Ditto.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Ditto", "Ditto.exe")
        };
        return candidates.FirstOrDefault(File.Exists)
               ?? throw new FileNotFoundException("找不到 Ditto.exe。");
    }

    private static ClipKind DetectKind(string text, string storedKind)
    {
        if (storedKind == "image") return ClipKind.Image;
        if (storedKind == "file") return ClipKind.File;
        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return ClipKind.Link;
        }

        if (ColorValueRegex().IsMatch(text.Trim())) return ClipKind.Color;
        if (CodeRegex().IsMatch(text)) return ClipKind.Code;
        return ClipKind.Text;
    }

    private static BitmapImage? DecodeImage(byte[] bytes, string format)
    {
        try
        {
            var imageBytes = string.Equals(format, "CF_DIB", StringComparison.Ordinal)
                ? AddBitmapFileHeader(bytes)
                : bytes;
            using var stream = new MemoryStream(imageBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] AddBitmapFileHeader(byte[] dib)
    {
        if (dib.Length < 40)
        {
            throw new InvalidDataException("CF_DIB 数据过短。");
        }

        var headerSize = BitConverter.ToUInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colorsUsed = BitConverter.ToUInt32(dib, 32);
        var paletteEntries = colorsUsed > 0
            ? colorsUsed
            : bitCount <= 8 ? 1u << bitCount : 0u;
        var maskBytes = headerSize == 40 && compression == 3 ? 12u
            : headerSize == 40 && compression == 6 ? 16u
            : 0u;
        var pixelOffset = 14u + headerSize + paletteEntries * 4u + maskBytes;
        var fileSize = checked((uint)(14 + dib.Length));
        var bmp = new byte[fileSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }

    [GeneratedRegex(@"^(#|0x)?[0-9a-fA-F]{6,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorValueRegex();

    [GeneratedRegex(@"(^|\s)(class|function|def|const|let|var|public|private|return|import|using)\s|[{};]\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();
}
