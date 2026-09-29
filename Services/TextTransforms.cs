using System.Text.RegularExpressions;

namespace DittoFlow.Services;

public static partial class TextTransforms
{
    public static string CleanWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var lines = value
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => MultipleHorizontalWhitespace().Replace(line.Trim(), " "))
            .Where(line => line.Length > 0);

        return string.Join(Environment.NewLine, lines);
    }

    public static string MergeWhitespace(string value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : AllWhitespace().Replace(value.Trim(), " ");

    public static string ToggleCase(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var letters = value.Where(char.IsLetter).ToArray();
        var shouldLower = letters.Length > 0 && letters.All(c => !char.IsLower(c));
        return shouldLower ? value.ToLowerInvariant() : value.ToUpperInvariant();
    }

    [GeneratedRegex(@"[^\S\r\n]+", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleHorizontalWhitespace();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex AllWhitespace();

    public static bool IsJson(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) || (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                return true;
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    public static string FormatJson(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(value.Trim());
            return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true
            });
        }
        catch
        {
            return value;
        }
    }

    public static string MergeTexts(IEnumerable<string> items, string? separator = null) =>
        string.Join(separator ?? $"{Environment.NewLine}{Environment.NewLine}", items.Where(s => !string.IsNullOrEmpty(s)));

    public static string UrlEncode(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : Uri.EscapeDataString(value);

    public static string UrlDecode(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        try
        {
            return Uri.UnescapeDataString(value.Replace("+", " "));
        }
        catch
        {
            return value;
        }
    }

    public static string Base64Encode(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

    public static string Base64Decode(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(value.Trim());
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return value;
        }
    }

    public static bool IsBase64(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim();
        if (s.Length < 4 || s.Length % 4 != 0) return false;
        if (!Base64Regex().IsMatch(s)) return false;
        try
        {
            var bytes = Convert.FromBase64String(s);
            var decoded = System.Text.Encoding.UTF8.GetString(bytes);
            return !string.IsNullOrWhiteSpace(decoded) && decoded.All(c => !char.IsControl(c) || c == '\r' || c == '\n' || c == '\t');
        }
        catch
        {
            return false;
        }
    }

    public static bool IsUrlEncoded(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return UrlEncodedRegex().IsMatch(value);
    }

    public static bool IsUnixTimestamp(string value, out long timestamp, out bool isMilliseconds)
    {
        timestamp = 0;
        isMilliseconds = false;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var s = value.Trim();
        if (long.TryParse(s, out var num))
        {
            if (s.Length == 10 && num is >= 946684800 and <= 32503680000)
            {
                timestamp = num;
                isMilliseconds = false;
                return true;
            }
            if (s.Length == 13 && num is >= 946684800000 and <= 32503680000000)
            {
                timestamp = num;
                isMilliseconds = true;
                return true;
            }
        }
        return false;
    }

    public static string TimestampToDate(string value)
    {
        if (IsUnixTimestamp(value, out var ts, out var isMs))
        {
            var dto = isMs ? DateTimeOffset.FromUnixTimeMilliseconds(ts) : DateTimeOffset.FromUnixTimeSeconds(ts);
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        }
        return value;
    }

    public static string DateToTimestamp(string value)
    {
        if (DateTime.TryParse(value, out var dt))
        {
            var dto = new DateTimeOffset(dt);
            return dto.ToUnixTimeSeconds().ToString();
        }
        return value;
    }

    public static string ToMarkdownList(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join(Environment.NewLine, lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => $"- {l.Trim()}"));
    }

    public static string ToNumberedList(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var nonEmpty = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        return string.Join(Environment.NewLine, nonEmpty.Select((l, i) => $"{i + 1}. {l}"));
    }

    public static string MergeSqlIn(IEnumerable<string> items)
    {
        var escaped = items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => $"'{s.Trim().Replace("'", "''")}'");
        return string.Join(", ", escaped);
    }

    public static string MergeComma(IEnumerable<string> items) =>
        string.Join(", ", items.Where(s => !string.IsNullOrEmpty(s)).Select(s => s.Trim()));

    public static string MergeSpace(IEnumerable<string> items) =>
        string.Join(" ", items.Where(s => !string.IsNullOrEmpty(s)).Select(s => s.Trim()));

    public static string MergeSingleLine(IEnumerable<string> items) =>
        string.Join(Environment.NewLine, items.Where(s => !string.IsNullOrEmpty(s)));

    [GeneratedRegex(@"^[a-zA-Z0-9+/=]+$", RegexOptions.CultureInvariant)]
    private static partial Regex Base64Regex();

    [GeneratedRegex(@"%[0-9a-fA-F]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex UrlEncodedRegex();
}
