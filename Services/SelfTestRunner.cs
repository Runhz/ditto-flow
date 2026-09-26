using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DittoFlow.Models;

namespace DittoFlow.Services;

public static class SelfTestRunner
{
    public static async Task<int> RunAsync(string outputPath)
    {
        var checks = new Dictionary<string, object>();
        try
        {
            var chineseSample = "中文剪贴板 → 清理格式 100%";
            var roundTripPath = Path.Combine(Path.GetTempPath(), $"ditto-flow-utf8-{Guid.NewGuid():N}.txt");
            var utf8NoBom = new UTF8Encoding(false, true);
            await File.WriteAllTextAsync(roundTripPath, chineseSample, utf8NoBom);
            var decoded = await File.ReadAllTextAsync(roundTripPath, utf8NoBom);
            File.Delete(roundTripPath);

            checks["utf8_round_trip"] = decoded == chineseSample
                                        && !decoded.Contains('\uFFFD')
                                        && !new[] { "\u9225", "\u951F", "\u6D63", "\u00C3" }
                                            .Any(marker => decoded.Contains(marker, StringComparison.Ordinal));
            checks["clean_whitespace"] =
                TextTransforms.CleanWhitespace("  你好   世界 \r\n 第二行  ") ==
                $"你好 世界{Environment.NewLine}第二行";
            checks["merge_whitespace"] = TextTransforms.MergeWhitespace("  A \r\n B\tC ") == "A B C";
            checks["toggle_case"] = TextTransforms.ToggleCase("Hello 世界") == "HELLO 世界";
            checks["json_format"] = TextTransforms.IsJson("{\"name\":\"test\"}") && TextTransforms.FormatJson("{\"name\":\"test\"}").Contains("\"name\": \"test\"");
            checks["batch_merge"] = TextTransforms.MergeTexts(["line 1", "line 2"]) == $"line 1{Environment.NewLine}{Environment.NewLine}line 2";
            var tokens = SmartTokenizer.Tokenize("访问 https://github.com 并联系 13800138000 测试分词");
            checks["smart_tokenizer"] = tokens.Contains("https://github.com") && tokens.Contains("13800138000") && tokens.Contains("测试");
            var placement = MainWindow.CalculateBottomCenter(
                new System.Drawing.Rectangle(0, 0, 1920, 1040),
                640 * 1.5,
                570 * 1.5,
                1.5,
                1.5,
                22);
            checks["fixed_bottom_center"] = Math.Abs(placement.Left * 1.5 + 640 * 1.5 / 2 - 960) < 0.01
                                             && Math.Abs(1040 - (placement.Top * 1.5 + 570 * 1.5) - 22 * 1.5) < 0.01;
            checks["appearance_presets"] = MainWindow.ResolveGlassAlpha("clear") == 0x48
                                             && MainWindow.ResolveGlassAlpha("readable") == 0x98
                                             && MainWindow.ResolveRowHeight("compact") == 40
                                             && MainWindow.ResolveRowHeight("comfortable") == 50;
            checks["custom_hotkey_presets"] = MainWindow.ResolveHotkeyLabel("ctrl_b") == "Ctrl + B"
                                                && MainWindow.ResolveHotkeyLabel("alt_space") == "Alt + Space"
                                                && MainWindow.ResolveHotkeyLabel("invalid") is null;
            checks["privacy_exclusion_normalization"] = AppSettings.NormalizeExcludedApps(" KeePass.exe，WeChat; keepass ") == "KeePass, WeChat";
            checks["privacy_exclusion_match"] = AppSettings.MatchesExcludedApps("1Password, WeChat", "WeChat.exe", "微信")
                                                && AppSettings.MatchesExcludedApps("微信", "WeChat", "微信")
                                                && !AppSettings.MatchesExcludedApps("KeePass", "chrome", "Google Chrome");
            checks["own_clipboard_sequence"] = ClipboardMonitor.IsOwnUpdate(42, 42)
                                                    && !ClipboardMonitor.IsOwnUpdate(43, 42)
                                                    && !ClipboardMonitor.IsOwnUpdate(0, 0);
            var imageChecks = await TestImageFormatsAsync();
            checks["png_stream_capture"] = imageChecks.PngStream;
            checks["bitmap_capture"] = imageChecks.Bitmap;
            checks["gdi_bitmap_capture"] = imageChecks.GdiBitmap;
            checks["dib_capture"] = imageChecks.Dib;
            checks["image_with_text_classification"] = imageChecks.ImageWithText;

            var testDirectory = Path.Combine(Path.GetTempPath(), $"ditto-flow-tests-{Guid.NewGuid():N}");
            var repository = new ClipRepository(Path.Combine(testDirectory, "history.db"));
            try
            {
                for (var index = 0; index < 230; index++)
                {
                    var text = index == 117 ? "中文搜索样本 100%_安全" : $"pagination item {index:D3}";
                    var format = new ClipboardFormatData("UnicodeText", Encoding.UTF8.GetBytes(text));
                    var snapshot = new ClipboardSnapshot(
                        text,
                        ClipKind.Text,
                        index == 117 ? "测试来源" : "self-test",
                        [format],
                        DateTimeOffset.UnixEpoch.AddSeconds(index),
                        ClipboardMonitor.ComputeHash([format]));
                    await repository.AddSnapshotAsync(snapshot, 500);
                }

                var firstPage = await repository.GetClipsAsync("", "all", null, 100);
                var secondPage = await repository.GetClipsAsync("", "all", firstPage.NextCursor, 100);
                var thirdPage = await repository.GetClipsAsync("", "all", secondPage.NextCursor, 100);
                checks["stable_pagination"] = firstPage.Items.Count == 100
                                                && secondPage.Items.Count == 100
                                                && thirdPage.Items.Count == 30
                                                && firstPage.Items.Concat(secondPage.Items).Concat(thirdPage.Items)
                                                    .Select(item => item.Id).Distinct().Count() == 230;
                var searchPage = await repository.GetClipsAsync("中文搜索", "all", null, 100);
                var sourcePage = await repository.GetClipsAsync("测试来源", "all", null, 100);
                var literalPage = await repository.GetClipsAsync("100%_安全", "all", null, 100);
                checks["unicode_search"] = searchPage.TotalCount == 1 && sourcePage.TotalCount == 1;
                checks["literal_wildcard_search"] = literalPage.TotalCount == 1;
                var multiKeywordPage = await repository.GetClipsAsync("安全 中文", "all", null, 100);
                checks["multi_keyword_search"] = multiKeywordPage.TotalCount == 1;

                var duplicate = new ClipboardFormatData("UnicodeText", Encoding.UTF8.GetBytes("pagination item 229"));
                var duplicateWrite = await repository.AddSnapshotAsync(
                    new ClipboardSnapshot(
                        "pagination item 229",
                        ClipKind.Text,
                        "other",
                        [duplicate],
                        DateTimeOffset.Now,
                        ClipboardMonitor.ComputeHash([duplicate])),
                    500);
                var duplicatePage = await repository.GetClipsAsync("", "all", null, 100);
                checks["content_deduplication"] = !duplicateWrite.IsNew
                                                    && duplicateWrite.Id == firstPage.Items[0].Id
                                                    && duplicatePage.TotalCount == 230;
                checks["duplicate_moves_to_top"] = duplicatePage.Items[0].Id == duplicateWrite.Id
                                                    && duplicatePage.Items[0].SourceApp == "other";

                var testClipId = firstPage.Items[0].Id;
                await repository.SetFavoriteAsync(testClipId, true);
                checks["favorite_round_trip"] = await repository.IsFavoriteAsync(testClipId);
                var pinClipId = firstPage.Items[1].Id;
                await repository.SetPinnedAsync(pinClipId, true);
                checks["pinned_round_trip"] = await repository.IsPinnedAsync(pinClipId)
                                              && (await repository.GetClipsAsync("", "pinned", null, 100)).TotalCount == 1;
                await repository.TrimAsync(100);
                var trimmedPage = await repository.GetClipsAsync("", "all", null, 200);
                checks["retention_and_favorite"] = trimmedPage.TotalCount == 102
                                                    && trimmedPage.Items.Any(item => item.Id == testClipId && item.IsFavorite)
                                                    && trimmedPage.Items.Any(item => item.Id == pinClipId && item.IsPinned);
                var removedUnfavorited = await repository.ClearUnfavoritedAsync();
                var remainingPage = await repository.GetClipsAsync("", "all", null, 200);
                var pinnedOnlyPage = await repository.GetClipsAsync("", "pinned", null, 200);
                checks["clear_unfavorited_preserves_favorite"] = removedUnfavorited == 100
                                                                  && remainingPage.TotalCount == 2
                                                                  && remainingPage.Items.Any(item => item.Id == testClipId && item.IsFavorite)
                                                                  && pinnedOnlyPage.TotalCount == 1
                                                                  && pinnedOnlyPage.Items[0].Id == pinClipId;
                var imageWrite = imageChecks.Snapshot is null
                    ? (ClipWriteResult?)null
                    : await repository.AddSnapshotAsync(imageChecks.Snapshot, 500);
                var imagePage = await repository.GetClipsAsync("", "image", null, 100);
                var storedImage = imageWrite is null ? null : await repository.GetImageDataAsync(imageWrite.Value.Id);
                checks["image_storage_round_trip"] = imageWrite is not null
                                                     && imagePage.TotalCount == 1
                                                     && imagePage.Items[0].Id == imageWrite.Value.Id
                                                     && storedImage?.Format == "PNG"
                                                     && ImageCodec.DecodeBitmap(storedImage.Data) is not null;
                checks["database_quick_check"] = await repository.QuickCheckAsync();

                var legacyPath = Path.Combine(testDirectory, "legacy.db");
                await CreateLegacyDatabaseAsync(legacyPath);
                var migrationRepository = new ClipRepository(Path.Combine(testDirectory, "migrated.db"));
                var migration = new DittoMigrationService(migrationRepository, legacyPath, disableLegacy: false);
                var imported = await migration.MigrateOnceAsync(2000);
                var importedAgain = await migration.MigrateOnceAsync(2000);
                var migratedSearch = await migrationRepository.GetClipsAsync("迁移中文", "all", null, 100);
                checks["migration_idempotent"] = imported == 2
                                                  && importedAgain == 0
                                                  && migratedSearch.TotalCount == 1
                                                  && await migrationRepository.GetSettingAsync("ditto_migration_v1") == "complete";
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (Directory.Exists(testDirectory)) Directory.Delete(testDirectory, true);
            }

            var passed = checks.Values.All(value => value switch
            {
                bool boolean => boolean,
                string text => string.Equals(text, "ok", StringComparison.OrdinalIgnoreCase),
                _ => false
            });

            var payload = new
            {
                passed,
                checked_at = DateTimeOffset.Now,
                checks
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(outputPath, json, utf8NoBom);
            return passed ? 0 : 1;
        }
        catch (Exception exception)
        {
            var payload = JsonSerializer.Serialize(
                new { passed = false, error = exception.ToString(), checks },
                new JsonSerializerOptions { WriteIndented = true });
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            await File.WriteAllTextAsync(outputPath, payload, new UTF8Encoding(false));
            return 1;
        }
    }

    private static async Task CreateLegacyDatabaseAsync(string path)
    {
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Main(lID INTEGER PRIMARY KEY, lDate INTEGER, mText TEXT, bIsGroup INTEGER);
            CREATE TABLE Data(lID INTEGER PRIMARY KEY, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);
            INSERT INTO Main VALUES(1, 1700000000, '迁移中文样本', 0);
            INSERT INTO Main VALUES(2, 1700000001, 'https://example.com', 0);
            INSERT INTO Data VALUES(1, 1, 'CF_UNICODETEXT', X'00');
            INSERT INTO Data VALUES(2, 2, 'CF_UNICODETEXT', X'00');
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static Task<(bool PngStream, bool Bitmap, bool GdiBitmap, bool Dib, bool ImageWithText, ClipboardSnapshot? Snapshot)> TestImageFormatsAsync()
    {
        var result = new TaskCompletionSource<(bool, bool, bool, bool, bool, ClipboardSnapshot?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var pixels = new byte[] { 20, 110, 230, 255, 250, 70, 90, 255, 50, 170, 100, 255, 240, 200, 80, 255 };
                var bitmap = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
                var png = ImageCodec.EncodePng(bitmap);
                var pngData = new System.Windows.DataObject();
                pngData.SetData("PNG", new MemoryStream(png), false);
                var pngSnapshot = ClipboardMonitor.CaptureDataObject(pngData, "测试图片");
                var pngOk = pngSnapshot?.Kind == ClipKind.Image
                            && pngSnapshot.Formats.Any(format => format.Format == "PNG" && format.Data.SequenceEqual(png));

                var bitmapData = new System.Windows.DataObject();
                bitmapData.SetImage(bitmap);
                var bitmapSnapshot = ClipboardMonitor.CaptureDataObject(bitmapData, "测试图片");
                var bitmapOk = bitmapSnapshot?.Kind == ClipKind.Image
                               && bitmapSnapshot.Formats.Any(format => format.Format == "PNG" && ImageCodec.DecodeBitmap(format.Data) is not null);

                using var drawingBitmap = new System.Drawing.Bitmap(2, 2);
                var gdiData = new System.Windows.DataObject();
                gdiData.SetData(System.Windows.DataFormats.Bitmap, drawingBitmap, false);
                var gdiSnapshot = ClipboardMonitor.CaptureDataObject(gdiData, "测试图片");
                var gdiOk = gdiSnapshot?.Kind == ClipKind.Image
                            && gdiSnapshot.Formats.Any(format => format.Format == "PNG" && ImageCodec.DecodeBitmap(format.Data) is not null);
                using var bmpStream = new MemoryStream();
                drawingBitmap.Save(bmpStream, System.Drawing.Imaging.ImageFormat.Bmp);
                var dib = bmpStream.ToArray()[14..];
                var dibData = new System.Windows.DataObject();
                dibData.SetData("DeviceIndependentBitmap", new MemoryStream(dib), false);
                var dibSnapshot = ClipboardMonitor.CaptureDataObject(dibData, "测试图片");
                var dibOk = dibSnapshot?.Kind == ClipKind.Image
                            && dibSnapshot.Formats.Any(format => format.Format == "PNG" && ImageCodec.DecodeBitmap(format.Data) is not null);

                pngData.SetText("图片说明");
                var mixedSnapshot = ClipboardMonitor.CaptureDataObject(pngData, "测试图片");
                var mixedOk = mixedSnapshot?.Kind == ClipKind.Image && mixedSnapshot.Text == "图片说明";
                result.SetResult((pngOk, bitmapOk, gdiOk, dibOk, mixedOk, pngSnapshot));
            }
            catch (Exception exception) { result.SetException(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
