using System.IO;
using System.Text;
using System.Text.Json;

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

            var repository = new DittoRepository();
            checks["database_exists"] = File.Exists(repository.DatabasePath);
            checks["ditto_exists"] = File.Exists(repository.DittoExePath);
            checks["database_quick_check"] = await repository.QuickCheckAsync();
            checks["history_readable"] = (await repository.GetClipsAsync("", "all", 3)).Count > 0;
            checks["text_filter_readable"] = (await repository.GetClipsAsync("", "text", 3)).Count > 0;
            checks["image_filter_readable"] = (await repository.GetClipsAsync("", "image", 3)).Count > 0;
            checks["file_filter_readable"] = (await repository.GetClipsAsync("", "file", 3)).Count > 0;

            var testClipId = -Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            try
            {
                await repository.SetFavoriteAsync(testClipId, true);
                checks["favorite_round_trip"] = await repository.IsFavoriteAsync(testClipId);
            }
            finally
            {
                await repository.DeleteMetadataAsync(testClipId);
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
}
