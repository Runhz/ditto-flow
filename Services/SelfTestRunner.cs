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
            checks["url_encode_decode"] = TextTransforms.UrlDecode(TextTransforms.UrlEncode("hello world & 123")) == "hello world & 123";
            var b64 = TextTransforms.Base64Encode("Antigravity 2.0");
            checks["base64_encode_decode"] = TextTransforms.IsBase64(b64) && TextTransforms.Base64Decode(b64) == "Antigravity 2.0";
            checks["timestamp_conversion"] = TextTransforms.IsUnixTimestamp("1727400000", out _, out _) && TextTransforms.TimestampToDate("1727400000").Contains("2024-");
            checks["custom_merge_formats"] = TextTransforms.MergeSqlIn(["a", "b'c"]) == "'a', 'b''c'"
                                             && TextTransforms.MergeComma(["1", "2"]) == "1, 2"
                                             && TextTransforms.MergeSpace(["1", "2"]) == "1 2"
                                             && TextTransforms.ToMarkdownList($"x{Environment.NewLine}y").Contains("- x")
                                             && TextTransforms.ToNumberedList($"x{Environment.NewLine}y").Contains("1. x");
            var testQr = QrCodeService.GenerateQrCode("https://github.com/google/antigravity", 200);
            var decodedQr = QrCodeService.DecodeFromBitmap(testQr);
            checks["legacy_schema_upgrade"] = TestLegacySchemaUpgrade();
            checks["qr_generate_and_decode"] = testQr != null && decodedQr == "https://github.com/google/antigravity";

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
            checks["appearance_presets"] = MainWindow.ResolveRowHeight("compact") == 46
                                             && MainWindow.ResolveRowHeight("standard") == 56
                                             && MainWindow.ResolveRowHeight("comfortable") == 64;
            checks["obsidian_matte_theme"] = MainWindow.GetThemeWindowColor(true) == "#1A1917"
                                             && MainWindow.GetThemeWindowColor(false) == "#FAF9F5";
            checks["interactive_element_detection"] = MainWindow.IsInteractiveType(typeof(System.Windows.Controls.Button))
                                                      && !MainWindow.IsInteractiveType(typeof(System.Windows.Controls.TextBlock));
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
            checks["thumbnail_zero_alpha_dib"] = TestZeroAlphaDibThumbnail();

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
                var appPage = await repository.GetClipsAsync("@测试来源", "all", null, 100);
                checks["app_source_filter"] = appPage.TotalCount == 1 && appPage.Items[0].SourceApp == "测试来源";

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
                // 第一页恰好以置顶项结尾时，下一页不能漏掉比它更新的普通项
                var pinnedHead = await repository.GetClipsAsync("", "all", null, 1);
                var afterPinned = pinnedHead.NextCursor is null ? null : await repository.GetClipsAsync("", "all", pinnedHead.NextCursor, 200);
                var pagedIds = pinnedHead.Items.Concat(afterPinned?.Items ?? []).Select(item => item.Id).ToList();
                checks["pinned_pagination_complete"] = pinnedHead.Items[0].Id == pinClipId
                                                       && afterPinned?.Items.Count == 200
                                                       && pagedIds.Distinct().Count() == pagedIds.Count
                                                       && afterPinned.Items[0].Id == duplicateWrite.Id;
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

                await RunFeatureChecksAsync(checks, testDirectory);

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
                string text => string.Equals(text, "ok", StringComparison.OrdinalIgnoreCase)
                               || text.StartsWith("skipped:", StringComparison.OrdinalIgnoreCase),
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

    private static ClipboardSnapshot TextSnapshot(string text, string source = "self-test", DateTimeOffset? createdAt = null)
    {
        var format = new ClipboardFormatData("UnicodeText", Encoding.UTF8.GetBytes(text));
        return new ClipboardSnapshot(text, ClipKind.Text, source, [format], createdAt ?? DateTimeOffset.Now, ClipboardMonitor.ComputeHash([format]));
    }

    /// <summary>本次新增功能：拼音、全文索引、截断正文、片段模板、粘贴规则、文件路径、缩略图、增量清理、压缩、OCR。</summary>
    private static async Task RunFeatureChecksAsync(Dictionary<string, object> checks, string testDirectory)
    {
        var repository = new ClipRepository(Path.Combine(testDirectory, "features.db"));
        var wechat = await repository.AddSnapshotAsync(TextSnapshot("微信聊天记录导出"), 500);
        var byInitials = await repository.GetClipsAsync("wx", "all", null, 50);
        var byFullPinyin = await repository.GetClipsAsync("weixin", "all", null, 50);
        var byMixed = await repository.GetClipsAsync("liaotian", "all", null, 50);
        checks["pinyin_search"] = byInitials.Items.Any(item => item.Id == wechat.Id)
                                  && byFullPinyin.Items.Any(item => item.Id == wechat.Id)
                                  && byMixed.Items.Any(item => item.Id == wechat.Id)
                                  && PinyinIndex.Build("Hello") == string.Empty;

        // 超长正文：列表只取前 300 字，全文检索和完整读取仍然覆盖尾部
        var longText = string.Concat(Enumerable.Repeat("填充内容 filler ", 800)) + "尾部关键字XYZ987";
        var longWrite = await repository.AddSnapshotAsync(TextSnapshot(longText), 500);
        var longItem = await repository.GetClipAsync(longWrite.Id);
        var tailSearch = await repository.GetClipsAsync("尾部关键字XYZ987", "all", null, 50);
        var shortSearch = await repository.GetClipsAsync("尾部", "all", null, 50);
        checks["fulltext_index"] = repository.FullTextSearchEnabled
                                   && tailSearch.TotalCount == 1 && tailSearch.Items[0].Id == longWrite.Id
                                   && shortSearch.TotalCount == 1;
        checks["list_text_truncated"] = longItem is { IsTextTruncated: true }
                                        && longItem.Text.Length <= 300
                                        && longItem.TextLength == longText.Length
                                        && await repository.GetTextAsync(longWrite.Id) == longText;

        // 片段模板：独立筛选、不进“全部”、不被清理；变量展开
        var snippetId = await repository.SaveSnippetAsync(null, "周报开头", "{日期} 周报：{剪贴板}");
        var snippetPage = await repository.GetClipsAsync("", "snippet", null, 50);
        var allPage = await repository.GetClipsAsync("", "all", null, 50);
        var snippetByTitle = await repository.GetClipsAsync("zhoubao", "snippet", null, 50);
        await repository.SaveSnippetAsync(snippetId, "周报开头", "{日期:yyyy}/{剪贴板}/{{x}}/{未知}");
        await repository.ClearUnfavoritedAsync();
        await repository.TrimAsync(1);
        var snippetAfterClear = await repository.GetClipAsync(snippetId);
        var expanded = SnippetExpander.Expand(await repository.GetTextAsync(snippetId), new DateTime(2026, 9, 29, 8, 5, 0), () => "CB");
        checks["snippet_templates"] = snippetPage.TotalCount == 1 && snippetPage.Items[0] is { IsSnippet: true, Title: "周报开头" }
                                      && allPage.Items.All(item => item.Id != snippetId)
                                      && snippetByTitle.TotalCount == 1
                                      && snippetAfterClear is { IsSnippet: true }
                                      && expanded == "2026/CB/{x}/{未知}"
                                      && SnippetExpander.Expand("{星期} {时间}", new DateTime(2026, 9, 29, 8, 5, 0), () => "") == "星期二 08:05";

        // 粘贴规则：终端默认列表命中，普通程序不命中
        checks["paste_rules"] = AppSettings.MatchesExcludedApps(AppSettings.DefaultTerminalApps, "WindowsTerminal", "WindowsTerminal")
                                && AppSettings.MatchesExcludedApps(AppSettings.DefaultTerminalApps, "pwsh", "pwsh")
                                && !AppSettings.MatchesExcludedApps(AppSettings.DefaultTerminalApps, "notepad", "notepad")
                                && new AppSettings().ResolvePasteRule(string.Empty) == PasteRule.None;

        // 快捷编号：Ctrl+数字键只选中、数字键直接粘贴，两者共用同一套取号与取条目逻辑
        var quickItems = Enumerable.Range(0, 12).Select(index => new ClipItem { Id = 100 + index, Text = $"item {index}" }).ToList();
        quickItems[2].ViewportQuickKey = 1; // 第 3 行当前显示编号 1，取到的应是它而不是第 1 行
        checks["quick_key_selection"] = MainWindow.TryResolveQuickKey(System.Windows.Input.Key.D1, out var keyOne) && keyOne == 1
                                        && MainWindow.TryResolveQuickKey(System.Windows.Input.Key.D9, out var keyNine) && keyNine == 9
                                        && MainWindow.TryResolveQuickKey(System.Windows.Input.Key.NumPad5, out var keyPad) && keyPad == 5
                                        && !MainWindow.TryResolveQuickKey(System.Windows.Input.Key.D0, out _)
                                        && !MainWindow.TryResolveQuickKey(System.Windows.Input.Key.A, out _)
                                        && MainWindow.ResolveQuickKeyItem(quickItems, 1)?.Id == 102
                                        && MainWindow.ResolveQuickKeyItem(quickItems, 13) is null
                                        && MainWindow.ResolveQuickKeyItem(quickItems, 0) is null;

        // 9 条整页分段编号 + 最后一页无跨页回退
        checks["quick_key_9_page_chunking"] = Enumerable.Range(0, 9).All(idx => MainWindow.ComputeQuickKeyPageStart(idx, 22, false) == 0)
                                              && MainWindow.ComputeQuickKeyPageStart(9, 22, false) == 9
                                              && MainWindow.ComputeQuickKeyPageStart(17, 22, false) == 9
                                              && MainWindow.ComputeQuickKeyPageStart(18, 22, false) == 18
                                              && MainWindow.ComputeQuickKeyPageStart(13, 22, true) == 18
                                              && MainWindow.ComputeQuickKeyPageStart(0, 5, true) == 0
                                              && MainWindow.ComputeQuickKeyPageStart(3, 5, false) == 0;

        var lastPageItems = Enumerable.Range(0, 12).Select(index => new ClipItem { Id = 200 + index, Text = $"p {index}" }).ToList();
        lastPageItems[9].ViewportQuickKey = 1;
        lastPageItems[10].ViewportQuickKey = 2;
        lastPageItems[11].ViewportQuickKey = 3;
        checks["quick_key_no_wrong_page_fallback"] = MainWindow.ResolveQuickKeyItem(lastPageItems, 2)?.Id == 210
                                                     && MainWindow.ResolveQuickKeyItem(lastPageItems, 5) is null;

        // 规范化内容去重与 TouchClipAsync 置顶
        var dedupRepository = new ClipRepository(Path.Combine(testDirectory, "dedup.db"));
        var (snapA1, snapB, snapA2) = await CreateCanonicalDedupSnapshotsAsync();
        var baseTime = DateTimeOffset.UtcNow.AddSeconds(-10);
        var writeA1 = await dedupRepository.AddSnapshotAsync(snapA1 with { CreatedAt = baseTime }, 500);
        var writeB = await dedupRepository.AddSnapshotAsync(snapB with { CreatedAt = baseTime.AddSeconds(1) }, 500);
        var writeA2 = await dedupRepository.AddSnapshotAsync(snapA2 with { CreatedAt = baseTime.AddSeconds(2) }, 500);
        var dedupPage = await dedupRepository.GetClipsAsync("", "all", null, 50);
        checks["canonical_dedup_and_bump_to_top"] = writeA1.IsNew
                                                     && writeB.IsNew
                                                     && !writeA2.IsNew
                                                     && writeA2.Id == writeA1.Id
                                                     && dedupPage.TotalCount == 2
                                                     && dedupPage.Items[0].Id == writeA1.Id
                                                     && dedupPage.Items[0].Text == "canonical dedup sample"
                                                     && dedupPage.Items[1].Id == writeB.Id;

        await dedupRepository.TouchClipAsync(writeB.Id);
        var touchedPage = await dedupRepository.GetClipsAsync("", "all", null, 50);
        checks["touch_clip_bumps_to_top"] = touchedPage.Items.Count == 2
                                            && touchedPage.Items[0].Id == writeB.Id
                                            && touchedPage.Items[1].Id == writeA1.Id;

        // 原生剪贴板条目：DROPFILES 头 + UTF-16 路径双 \0 结尾；文本以 \0 结尾
        var drop = ClipboardWriter.FileDropEntry([@"C:\a.txt", @"D:\目录"]).Data;
        var unicode = ClipboardWriter.UnicodeTextEntry("中文A").Data;
        checks["native_clipboard_entries"] = BitConverter.ToInt32(drop, 0) == 20 && BitConverter.ToInt32(drop, 16) == 1
                                             && Encoding.Unicode.GetString(drop, 20, drop.Length - 20) == "C:\\a.txt\0D:\\目录\0\0"
                                             && unicode.Length == 8 && unicode[^1] == 0 && unicode[^2] == 0;

        // 多文件记录：取真实路径列表，而不是换行拼接的正文
        string[] files = [@"C:\Windows\win.ini", @"C:\Windows\system.ini"];
        var fileFormats = new List<ClipboardFormatData> { new(System.Windows.DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(files)) };
        var fileWrite = await repository.AddSnapshotAsync(
            new ClipboardSnapshot(string.Join(Environment.NewLine, files), ClipKind.File, "self-test", fileFormats, DateTimeOffset.Now, ClipboardMonitor.ComputeHash(fileFormats)), 500);
        var filePaths = await repository.GetFilePathsAsync(fileWrite.Id);
        checks["multi_file_paths"] = filePaths.SequenceEqual(files);

        // 增量清理：上限 100（最小值），连续新增 150 条后维持在上限附近（每 20 条清理一次）
        var trimRepository = new ClipRepository(Path.Combine(testDirectory, "trim.db"));
        for (var index = 0; index < 150; index++) await trimRepository.AddSnapshotAsync(TextSnapshot($"trim item {index}"), 100);
        var trimCount = (await trimRepository.GetClipsAsync("", "all", null, 200)).TotalCount;
        checks["batched_trim"] = trimCount is >= 100 and < 120;

        // 旧库压缩：auto_vacuum=NONE 且空闲页过多时先备份再压缩，数据不丢
        checks["database_compaction"] = await TestCompactionAsync(testDirectory);

        // 采集时生成缩略图 + OCR 识别后可搜索
        var ocrImage = RenderTextPng("识别测试 Ditto 2026-09-29", 960, 160);
        var imageFormats = new List<ClipboardFormatData> { new("PNG", ocrImage) };
        var thumb = ImageCodec.CreateThumbnail(ocrImage);
        var imageWrite = await repository.AddSnapshotAsync(
            new ClipboardSnapshot(string.Empty, ClipKind.Image, "self-test", imageFormats, DateTimeOffset.Now, ClipboardMonitor.ComputeHash(imageFormats), thumb), 500);
        var storedThumb = await repository.GetThumbnailAsync(imageWrite.Id);
        checks["capture_thumbnail"] = storedThumb is { SourceWidth: 960, SourceHeight: 160 }
                                      && storedThumb.Data.Length < 16 * 1024
                                      && ImageCodec.DecodeThumbnail(storedThumb.Data, false, ImageCodec.ThumbnailMaxSide) is not null;

        var ocr = new OcrService(repository);
        var recognizedCount = await ocr.RunPendingAsync();
        var ocrText = await repository.GetOcrTextAsync(imageWrite.Id) ?? string.Empty;
        var ocrSearch = await repository.GetClipsAsync("识别测试", "image", null, 50);
        var ocrShortSearch = await repository.GetClipsAsync("识别", "image", null, 50);
        checks["ocr_line_cleanup"] = OcrEngineInterop.CleanLine(" 2026 一 09 一 29 统 一 编码 ") == "2026-09-29 统一编码";
        var pendingAfter = (await repository.GetPendingOcrIdsAsync(10)).Count;
        checks["ocr_recognize_and_search"] = ocr.IsAvailable
            ? recognizedCount == 1 && ocrText.Contains("识别测试") && System.Text.RegularExpressions.Regex.IsMatch(ocrText, @"2026-09-2\d")
              && ocrSearch.Items.Any(item => item.Id == imageWrite.Id) && ocrShortSearch.Items.Any(item => item.Id == imageWrite.Id)
              && pendingAfter == 0
            : "skipped: no OCR language pack";
        if (checks["ocr_recognize_and_search"] is false)
        {
            checks["ocr_diagnostic"] = $"count={recognizedCount}, pending={pendingAfter}, long={ocrSearch.TotalCount}, short={ocrShortSearch.TotalCount}, text={ocrText}";
        }
    }

    private static Task<(ClipboardSnapshot SnapA1, ClipboardSnapshot SnapB, ClipboardSnapshot SnapA2)> CreateCanonicalDedupSnapshotsAsync()
    {
        var result = new TaskCompletionSource<(ClipboardSnapshot, ClipboardSnapshot, ClipboardSnapshot)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dataA1 = new System.Windows.DataObject();
                dataA1.SetData(System.Windows.DataFormats.UnicodeText, "canonical dedup sample", false);
                dataA1.SetData(System.Windows.DataFormats.Html, "<html><body><span style='color:red'>canonical dedup sample</span></body></html>", false);
                var snapA1 = ClipboardMonitor.CaptureDataObject(dataA1, "chrome")
                    ?? throw new InvalidOperationException("CaptureDataObject returned null for snapA1.");

                var dataB = new System.Windows.DataObject();
                dataB.SetData(System.Windows.DataFormats.UnicodeText, "other middle item", false);
                var snapB = ClipboardMonitor.CaptureDataObject(dataB, "notepad")
                    ?? throw new InvalidOperationException("CaptureDataObject returned null for snapB.");

                var dataA2 = new System.Windows.DataObject();
                dataA2.SetData(System.Windows.DataFormats.UnicodeText, "canonical dedup sample", false);
                dataA2.SetData(System.Windows.DataFormats.Html, "<html><body><b>canonical dedup sample</b></body></html>", false);
                var snapA2 = ClipboardMonitor.CaptureDataObject(dataA2, "edge")
                    ?? throw new InvalidOperationException("CaptureDataObject returned null for snapA2.");

                result.SetResult((snapA1, snapB, snapA2));
            }
            catch (Exception exception)
            {
                result.SetException(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    internal static byte[] RenderPng(int width, int height) => RenderTextPng("probe", width, height);

    private static byte[] RenderTextPng(string text, int width, int height)
    {
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.Clear(System.Drawing.Color.White);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new System.Drawing.Font("Microsoft YaHei UI", 34);
            graphics.DrawString(text, font, System.Drawing.Brushes.Black, 20, height / 4);
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }

    private static async Task<bool> TestCompactionAsync(string testDirectory)
    {
        var path = Path.Combine(testDirectory, "bloated.db");
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA auto_vacuum = NONE;
                CREATE TABLE filler (id INTEGER PRIMARY KEY, data BLOB);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 400)
                INSERT INTO filler (data) SELECT randomblob(16384) FROM n;
                DELETE FROM filler;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var repository = new ClipRepository(path);
        var kept = await repository.AddSnapshotAsync(TextSnapshot("压缩后仍在"), 500);
        var result = await repository.CompactIfNeededAsync();
        var second = await repository.CompactIfNeededAsync();
        var backups = Directory.GetFiles(Path.Combine(testDirectory, "backup"), "history-before-compact-*.db");
        var survived = await repository.GetClipAsync(kept.Id);
        return result.Compacted && result.BytesAfter < result.BytesBefore / 4
               && !second.Compacted
               && backups.Length == 1 && new FileInfo(backups[0]).Length > 0
               && survived?.Text == "压缩后仍在"
               && await repository.QuickCheckAsync() == "ok";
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

    /// <summary>
    /// 模拟 Snipaste/GDI 截图：32 位 BI_RGB DIB，第 4 字节全为 0。
    /// 缩略图必须被缩小、不透明且颜色保留（曾出现整张透明的"空白图"）。
    /// </summary>
    // 旧版库没有 is_pinned 列：打开时必须先补列再建索引，不能抛异常
    private static bool TestLegacySchemaUpgrade()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ditto-flow-legacy-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE clips (id INTEGER PRIMARY KEY AUTOINCREMENT, content_hash TEXT NOT NULL UNIQUE,
                        text TEXT NOT NULL DEFAULT '', kind TEXT NOT NULL, source_app TEXT NOT NULL DEFAULT '',
                        created_at INTEGER NOT NULL, is_favorite INTEGER NOT NULL DEFAULT 0, legacy_id INTEGER UNIQUE);
                    INSERT INTO clips (content_hash, text, kind, created_at) VALUES ('h1', 'legacy row', 'text', 1);
                    """;
                command.ExecuteNonQuery();
            }
            var repository = new ClipRepository(path);
            var page = repository.GetClipsAsync("", "all", null, 10).GetAwaiter().GetResult();
            return page.TotalCount == 1 && page.Items[0].Text == "legacy row" && !page.Items[0].IsPinned;
        }
        catch { return false; }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) { try { File.Delete(path + suffix); } catch { } }
        }
    }

    private static bool TestZeroAlphaDibThumbnail()
    {
        const int width = 400, height = 200;
        var dib = new byte[40 + width * height * 4];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(width).CopyTo(dib, 4);
        BitConverter.GetBytes(height).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);
        for (var i = 40; i < dib.Length; i += 4)
        {
            dib[i] = 0x20;     // B
            dib[i + 1] = 0x80; // G
            dib[i + 2] = 0xE0; // R
            dib[i + 3] = 0x00; // 填充字节
        }

        var thumb = ImageCodec.DecodeThumbnail(dib, isDib: true, width: 80);
        var (w, h) = ImageCodec.GetImageDimensions(dib, isDib: true);
        if (thumb is null || !thumb.IsFrozen || thumb.PixelWidth != 80 || w != width || h != height) return false;

        var pixel = new byte[4];
        var converted = new FormatConvertedBitmap(thumb, PixelFormats.Bgra32, null, 0);
        converted.CopyPixels(new Int32Rect(40, 20, 1, 1), pixel, 4, 0);
        return pixel[3] == 255 && Math.Abs(pixel[2] - 0xE0) < 4 && Math.Abs(pixel[1] - 0x80) < 4 && Math.Abs(pixel[0] - 0x20) < 4;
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
