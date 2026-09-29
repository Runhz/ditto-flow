using System.Globalization;
using System.Text.RegularExpressions;

namespace DittoFlow.Services;

/// <summary>
/// 片段模板变量展开：{日期} {时间} {日期时间} {星期} {时间戳} {剪贴板} {UUID}，
/// 以及自定义格式 {日期:yyyy/MM/dd}。未知变量原样保留，模板里想输出字面量花括号写 {{ }}。
/// </summary>
public static partial class SnippetExpander
{
    public static readonly IReadOnlyList<(string Token, string Description)> Variables =
    [
        ("{日期}", "2026-09-29"),
        ("{时间}", "14:30"),
        ("{日期时间}", "2026-09-29 14:30:00"),
        ("{星期}", "星期二"),
        ("{时间戳}", "Unix 秒"),
        ("{剪贴板}", "当前剪贴板文本"),
        ("{UUID}", "随机 UUID")
    ];

    public static bool HasVariables(string template) => VariableRegex().IsMatch(template);

    public static string Expand(string template, DateTime now, Func<string> clipboardText)
    {
        if (string.IsNullOrEmpty(template)) return string.Empty;
        string? clipboard = null;
        var expanded = VariableRegex().Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            var format = match.Groups["format"].Success ? match.Groups["format"].Value : null;
            return name.ToLowerInvariant() switch
            {
                "日期" or "date" => now.ToString(format ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
                "时间" or "time" => now.ToString(format ?? "HH:mm", CultureInfo.InvariantCulture),
                "日期时间" or "datetime" => now.ToString(format ?? "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                "星期" or "weekday" => CultureInfo.GetCultureInfo("zh-CN").DateTimeFormat.GetDayName(now.DayOfWeek),
                "时间戳" or "timestamp" => new DateTimeOffset(now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                "剪贴板" or "clipboard" => clipboard ??= clipboardText(),
                "uuid" => Guid.NewGuid().ToString(),
                _ => match.Value
            };
        });
        return expanded.Replace("{{", "{").Replace("}}", "}");
    }

    [GeneratedRegex(@"(?<!\{)\{(?<name>日期时间|日期|时间戳|时间|星期|剪贴板|date|datetime|time|weekday|timestamp|clipboard|uuid)(?::(?<format>[^{}]+))?\}(?!\})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VariableRegex();
}
