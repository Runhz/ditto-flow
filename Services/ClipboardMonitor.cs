using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using DittoFlow.Models;
using Microsoft.Win32;
using DataFormats = System.Windows.DataFormats;

namespace DittoFlow.Services;

public sealed partial class ClipboardMonitor
{
    private const string RegistryPath = @"HKEY_CURRENT_USER\Software\DittoFlow";
    private int _ignoredUpdates;

    public ClipboardMonitor()
    {
        IsPaused = Convert.ToInt32(Registry.GetValue(RegistryPath, "RecordingPaused", 0)) == 1;
    }

    public bool IsPaused { get; private set; }

    public void IgnoreNextUpdate() => Interlocked.Increment(ref _ignoredUpdates);

    public bool ConsumeIgnoredUpdate()
    {
        while (true)
        {
            var value = Volatile.Read(ref _ignoredUpdates);
            if (value <= 0) return false;
            if (Interlocked.CompareExchange(ref _ignoredUpdates, value - 1, value) == value) return true;
        }
    }

    public void TogglePaused()
    {
        IsPaused = !IsPaused;
        Registry.SetValue(RegistryPath, "RecordingPaused", IsPaused ? 1 : 0, RegistryValueKind.DWord);
    }

    public async Task<ClipboardSnapshot?> CaptureAsync(string sourceApp, CancellationToken cancellationToken = default)
    {
        if (IsPaused || ConsumeIgnoredUpdate()) return null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return Capture(sourceApp);
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 4)
            {
                await Task.Delay(40 * (attempt + 1), cancellationToken);
            }
        }
        return null;
    }

    private static ClipboardSnapshot? Capture(string sourceApp)
    {
        var dataObject = System.Windows.Clipboard.GetDataObject();
        if (dataObject is null) return null;
        var formats = new List<ClipboardFormatData>();
        var text = ReadText(dataObject);

        AddStringFormat(dataObject, DataFormats.Html, formats);
        AddStringFormat(dataObject, DataFormats.Rtf, formats);
        if (!string.IsNullOrEmpty(text))
        {
            formats.Add(new ClipboardFormatData(DataFormats.UnicodeText, Encoding.UTF8.GetBytes(text)));
        }

        var files = System.Windows.Clipboard.ContainsFileDropList()
            ? System.Windows.Clipboard.GetFileDropList()
            : null;
        if (files is { Count: > 0 })
        {
            var paths = files.Cast<string>().ToArray();
            formats.Add(new ClipboardFormatData(DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(paths)));
            if (string.IsNullOrWhiteSpace(text)) text = string.Join(Environment.NewLine, paths);
        }

        var bitmap = System.Windows.Clipboard.ContainsImage() ? System.Windows.Clipboard.GetImage() : null;
        if (bitmap is not null)
        {
            formats.Add(new ClipboardFormatData("PNG", ImageCodec.EncodePng(bitmap)));
        }

        if (formats.Count == 0) return null;
        var kind = files is { Count: > 0 }
            ? ClipKind.File
            : bitmap is not null ? ClipKind.Image : DetectTextKind(text);
        var hash = ComputeHash(formats);
        return new ClipboardSnapshot(text, kind, sourceApp, formats, DateTimeOffset.Now, hash);
    }

    public static string ComputeHash(IEnumerable<ClipboardFormatData> formats)
    {
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var format in formats.OrderBy(item => item.Format, StringComparer.OrdinalIgnoreCase))
        {
            incremental.AppendData(Encoding.UTF8.GetBytes(format.Format.ToUpperInvariant()));
            incremental.AppendData([0]);
            incremental.AppendData(format.Data);
            incremental.AppendData([0]);
        }
        return Convert.ToHexString(incremental.GetHashAndReset());
    }

    public static ClipKind DetectTextKind(string text)
    {
        if (Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)) return ClipKind.Link;
        if (ColorValueRegex().IsMatch(text.Trim())) return ClipKind.Color;
        if (CodeRegex().IsMatch(text)) return ClipKind.Code;
        return ClipKind.Text;
    }

    private static string ReadText(System.Windows.IDataObject dataObject)
    {
        if (dataObject.GetDataPresent(DataFormats.UnicodeText, false))
        {
            return Convert.ToString(dataObject.GetData(DataFormats.UnicodeText, false)) ?? string.Empty;
        }
        if (dataObject.GetDataPresent(DataFormats.Text, false))
        {
            return Convert.ToString(dataObject.GetData(DataFormats.Text, false)) ?? string.Empty;
        }
        return string.Empty;
    }

    private static void AddStringFormat(System.Windows.IDataObject dataObject, string name, ICollection<ClipboardFormatData> formats)
    {
        if (!dataObject.GetDataPresent(name, false)) return;
        var value = Convert.ToString(dataObject.GetData(name, false));
        if (!string.IsNullOrEmpty(value))
        {
            formats.Add(new ClipboardFormatData(name, Encoding.UTF8.GetBytes(value)));
        }
    }

    [GeneratedRegex(@"^(#|0x)?[0-9a-fA-F]{6,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorValueRegex();

    [GeneratedRegex(@"(^|\s)(class|function|def|const|let|var|public|private|return|import|using)\s|[{};]\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();
}
