using Microsoft.Win32;

namespace DittoFlow.Services;

public sealed class AppSettings
{
    private const string FlowRegistryPath = @"HKEY_CURRENT_USER\Software\DittoFlow";
    private const string RunRegistryPath = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";

    public int HistoryLimit
    {
        get => Math.Clamp(Convert.ToInt32(Registry.GetValue(FlowRegistryPath, "HistoryLimit", 100)), 100, 100000);
        set => Registry.SetValue(FlowRegistryPath, "HistoryLimit", Math.Clamp(value, 100, 100000), RegistryValueKind.DWord);
    }

    public string ThemeMode
    {
        get => ReadChoice("ThemeMode", "auto", "auto", "light", "dark");
        set => WriteString("ThemeMode", NormalizeChoice(value, "auto", "auto", "light", "dark"));
    }

    public string AccentTheme
    {
        get => ReadChoice("AccentTheme", "blue", "blue", "mint", "purple", "orange");
        set => WriteString("AccentTheme", NormalizeChoice(value, "blue", "blue", "mint", "purple", "orange"));
    }

    public string GlassStrength
    {
        get => ReadChoice("GlassStrength", "balanced", "clear", "balanced", "readable");
        set => WriteString("GlassStrength", NormalizeChoice(value, "balanced", "clear", "balanced", "readable"));
    }

    public string ListDensity
    {
        get => ReadChoice("ListDensity", "standard", "compact", "standard", "comfortable");
        set => WriteString("ListDensity", NormalizeChoice(value, "standard", "compact", "standard", "comfortable"));
    }

    public string Hotkey
    {
        get => ReadChoice("Hotkey", "ctrl_b", "ctrl_b", "ctrl_shift_v", "alt_space", "ctrl_backtick");
        set => WriteString("Hotkey", NormalizeChoice(value, "ctrl_b", "ctrl_b", "ctrl_shift_v", "alt_space", "ctrl_backtick"));
    }

    public string ExcludedApps
    {
        get => Convert.ToString(Registry.GetValue(FlowRegistryPath, "ExcludedApps", string.Empty)) ?? string.Empty;
        set => WriteString("ExcludedApps", NormalizeExcludedApps(value));
    }

    public bool IsProcessExcluded(string processName, string displayName)
        => MatchesExcludedApps(ExcludedApps, processName, displayName);

    public bool StartWithWindows
    {
        get => Registry.GetValue(RunRegistryPath, "DittoFlow", null) is string value
               && value.Contains("DittoFlow.exe", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (value)
            {
                Registry.SetValue(
                    RunRegistryPath,
                    "DittoFlow",
                    $"\"{Environment.ProcessPath}\" --background",
                    RegistryValueKind.String);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run",
                    writable: true);
                key?.DeleteValue("DittoFlow", false);
            }
        }
    }

    internal static IReadOnlyList<string> ParseExcludedApps(string value) => value
        .Split([',', ';', '，', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(NormalizeProcessName)
        .Where(item => item.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal static string NormalizeExcludedApps(string value) => string.Join(", ", ParseExcludedApps(value));

    internal static bool MatchesExcludedApps(string excludedApps, string processName, string displayName)
    {
        var candidates = new[] { NormalizeProcessName(processName), NormalizeProcessName(displayName) };
        return ParseExcludedApps(excludedApps).Any(item => candidates.Contains(item, StringComparer.OrdinalIgnoreCase));
    }

    private static string NormalizeProcessName(string value)
    {
        var normalized = value.Trim();
        return normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? normalized[..^4] : normalized;
    }

    private static string NormalizeChoice(string value, string fallback, params string[] choices) =>
        choices.Contains(value, StringComparer.OrdinalIgnoreCase) ? value.ToLowerInvariant() : fallback;

    private static string ReadChoice(string name, string fallback, params string[] choices) =>
        NormalizeChoice(Convert.ToString(Registry.GetValue(FlowRegistryPath, name, fallback)) ?? fallback, fallback, choices);

    private static void WriteString(string name, string value) =>
        Registry.SetValue(FlowRegistryPath, name, value, RegistryValueKind.String);
}
