using System.Collections.Specialized;
using System.IO;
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
    private uint _ignoredSequence;

    public ClipboardMonitor()
    {
        IsPaused = Convert.ToInt32(Registry.GetValue(RegistryPath, "RecordingPaused", 0)) == 1;
    }

    public bool IsPaused { get; private set; }

    public void IgnoreCurrentClipboardUpdate() => Volatile.Write(ref _ignoredSequence, NativeMethods.GetClipboardSequenceNumber());

    internal static bool IsOwnUpdate(uint current, uint ignored) => current != 0 && current == ignored;

    public void TogglePaused()
    {
        IsPaused = !IsPaused;
        Registry.SetValue(RegistryPath, "RecordingPaused", IsPaused ? 1 : 0, RegistryValueKind.DWord);
    }

    public async Task<ClipboardSnapshot?> CaptureAsync(string sourceApp, CancellationToken cancellationToken = default)
    {
        if (IsPaused || IsOwnUpdate(NativeMethods.GetClipboardSequenceNumber(), Volatile.Read(ref _ignoredSequence))) return null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var snapshot = Capture(sourceApp);
                if (IsOwnUpdate(NativeMethods.GetClipboardSequenceNumber(), Volatile.Read(ref _ignoredSequence))) return null;
                return snapshot;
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
        return CaptureDataObject(dataObject, sourceApp);
    }

    internal static ClipboardSnapshot? CaptureDataObject(System.Windows.IDataObject dataObject, string sourceApp)
    {
        if (dataObject.GetDataPresent(ClipboardWriter.InternalClipboardMarker, false)) return null;

        var formats = new List<ClipboardFormatData>();
        var text = ReadText(dataObject);

        AddStringFormat(dataObject, DataFormats.Html, formats);
        AddStringFormat(dataObject, DataFormats.Rtf, formats);
        if (!string.IsNullOrEmpty(text))
        {
            formats.Add(new ClipboardFormatData(DataFormats.UnicodeText, Encoding.UTF8.GetBytes(text)));
        }

        var files = dataObject.GetDataPresent(DataFormats.FileDrop, true)
            ? dataObject.GetData(DataFormats.FileDrop, true) switch
            {
                string[] paths => paths,
                StringCollection collection => collection.Cast<string>().ToArray(),
                _ => []
            }
            : [];
        if (files.Length > 0)
        {
            formats.Add(new ClipboardFormatData(DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(files)));
            if (string.IsNullOrWhiteSpace(text)) text = string.Join(Environment.NewLine, files);
        }

        var image = ReadImage(dataObject);
        if (image is not null) formats.Add(new ClipboardFormatData("PNG", image));

        if (formats.Count == 0) return null;
        var kind = files.Length > 0
            ? ClipKind.File
            : image is not null ? ClipKind.Image : DetectTextKind(text);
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

    internal static byte[]? ReadImage(System.Windows.IDataObject dataObject)
    {
        // Many browsers and image editors advertise PNG or DIB but not WPF's Bitmap format.
        foreach (var name in new[] { "PNG", "image/png" })
        {
            try
            {
                if (!dataObject.GetDataPresent(name, false)) continue;
                var bytes = ReadImageBytes(dataObject.GetData(name, false));
                // 只校验头部即可判断是否为有效图片，避免每次复制截图都在 UI 线程上全尺寸解码一遍
                if (bytes is { Length: > 0 } && ImageCodec.GetImageDimensions(bytes).Width > 0) return bytes;
            }
            catch (System.Runtime.InteropServices.COMException) { throw; }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException) { }
        }

        try
        {
            if (dataObject.GetDataPresent(DataFormats.Bitmap, true))
            {
                switch (dataObject.GetData(DataFormats.Bitmap, true))
                {
                    case System.Windows.Media.Imaging.BitmapSource bitmap:
                        return ImageCodec.EncodePng(bitmap);
                    case System.Drawing.Image drawingImage:
                        using (var stream = new MemoryStream())
                        {
                            drawingImage.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                            return stream.ToArray();
                        }
                }
            }
        }
        catch (System.Runtime.InteropServices.COMException) { throw; }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException) { }

        foreach (var name in new[] { "DeviceIndependentBitmap", "DeviceIndependentBitmapV5", "CF_DIB", "CF_DIBV5" })
        {
            try
            {
                if (!dataObject.GetDataPresent(name, false)) continue;
                var bytes = ReadImageBytes(dataObject.GetData(name, false));
                if (bytes is not { Length: > 0 }) continue;
                var bitmap = ImageCodec.DecodeBitmap(bytes, isDib: true);
                if (bitmap is not null) return ImageCodec.EncodePng(bitmap);
            }
            catch (System.Runtime.InteropServices.COMException) { throw; }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException) { }
        }
        return null;
    }

    private static byte[]? ReadImageBytes(object? value)
    {
        if (value is byte[] bytes) return bytes;
        if (value is not Stream stream) return null;
        using var copy = new MemoryStream();
        if (stream.CanSeek) stream.Position = 0;
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [GeneratedRegex(@"^(#|0x)?[0-9a-fA-F]{6,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex ColorValueRegex();

    [GeneratedRegex(@"(^|\s)(class|function|def|const|let|var|public|private|return|import|using)\s|[{};]\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();
}
