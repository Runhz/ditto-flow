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
}
