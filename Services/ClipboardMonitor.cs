using System.Buffers.Binary;
using System.Collections.Specialized;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DittoFlow.Models;
using Microsoft.Win32;
using DataFormats = System.Windows.DataFormats;

namespace DittoFlow.Services;

/// <summary>
/// 剪贴板采集分两段：UI 线程（OLE 剪贴板要求 STA）只做轻量的原始读取；
/// DIB 解码、PNG 编码、SHA256、缩略图生成这些重活放到线程池，截图再大也不会卡住界面。
/// </summary>
public sealed partial class ClipboardMonitor
{
    private const string RegistryPath = @"HKEY_CURRENT_USER\Software\DittoFlow";
    private const long MaxCanonicalImagePixels = 16_000_000;
    private static readonly int[] CaptureRetryDelaysMs = [30, 50, 70, 90, 110, 140, 180];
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

    /// <summary>必须在 UI（STA）线程调用；返回的任务在线程池上完成快照构建。</summary>
    public async Task<ClipboardSnapshot?> CaptureAsync(string sourceApp, CancellationToken cancellationToken = default)
    {
        if (IsPaused || IsOwnUpdate(NativeMethods.GetClipboardSequenceNumber(), Volatile.Read(ref _ignoredSequence))) return null;
        RawClipboardData? raw = null;
        var maxAttempts = CaptureRetryDelaysMs.Length + 1;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var dataObject = System.Windows.Clipboard.GetDataObject();
                if (dataObject is null) return null;
                raw = ReadRaw(dataObject);
                break;
            }
            catch (System.Runtime.InteropServices.COMException) when (attempt < CaptureRetryDelaysMs.Length)
            {
                await Task.Delay(CaptureRetryDelaysMs[attempt], cancellationToken);
            }
            catch (System.Runtime.InteropServices.COMException exception)
            {
                App.LogDebug(
                    $"Clipboard capture failed after {maxAttempts} attempts from '{sourceApp}' " +
                    $"(held by {NativeMethods.DescribeWindow(NativeMethods.GetOpenClipboardWindow())}): " +
                    $"0x{exception.HResult:X8} {exception.Message}");
                return null;
            }
        }
        if (raw is null || IsOwnUpdate(NativeMethods.GetClipboardSequenceNumber(), Volatile.Read(ref _ignoredSequence))) return null;
        return await Task.Run(() => BuildSnapshot(raw, sourceApp), cancellationToken);
    }

    /// <summary>同步版本（读取 + 构建），供自检直接喂入 DataObject。</summary>
    internal static ClipboardSnapshot? CaptureDataObject(System.Windows.IDataObject dataObject, string sourceApp)
    {
        var raw = ReadRaw(dataObject);
        return raw is null ? null : BuildSnapshot(raw, sourceApp);
    }

    /// <summary>从剪贴板读出的原始内容；图片保持未处理的形态，留给后台线程编码。</summary>
    private sealed record RawClipboardData(
        string Text,
        string? Html,
        string? Rtf,
        string[] Files,
        RawImage? Image);

    /// <summary>PNG 字节、DIB 字节或已冻结的位图，三者之一。</summary>
    private sealed record RawImage(byte[]? Png, byte[]? Dib, BitmapSource? Bitmap);

    private static RawClipboardData? ReadRaw(System.Windows.IDataObject dataObject)
    {
        if (dataObject.GetDataPresent(ClipboardWriter.InternalClipboardMarker, false)) return null;
        var files = dataObject.GetDataPresent(DataFormats.FileDrop, true)
            ? dataObject.GetData(DataFormats.FileDrop, true) switch
            {
                string[] paths => paths,
                StringCollection collection => collection.Cast<string>().ToArray(),
                _ => []
            }
            : [];
        return new RawClipboardData(
            ReadText(dataObject),
            ReadString(dataObject, DataFormats.Html),
            ReadString(dataObject, DataFormats.Rtf),
            files,
            ReadRawImage(dataObject));
    }

    private static ClipboardSnapshot? BuildSnapshot(RawClipboardData raw, string sourceApp)
    {
        var formats = new List<ClipboardFormatData>();
        var text = raw.Text;
        if (!string.IsNullOrEmpty(raw.Html)) formats.Add(new ClipboardFormatData(DataFormats.Html, Encoding.UTF8.GetBytes(raw.Html)));
        if (!string.IsNullOrEmpty(raw.Rtf)) formats.Add(new ClipboardFormatData(DataFormats.Rtf, Encoding.UTF8.GetBytes(raw.Rtf)));
        if (!string.IsNullOrEmpty(text)) formats.Add(new ClipboardFormatData(DataFormats.UnicodeText, Encoding.UTF8.GetBytes(text)));
        if (raw.Files.Length > 0)
        {
            formats.Add(new ClipboardFormatData(DataFormats.FileDrop, JsonSerializer.SerializeToUtf8Bytes(raw.Files)));
            if (string.IsNullOrWhiteSpace(text)) text = string.Join(Environment.NewLine, raw.Files);
        }

        byte[]? png = null;
        BitmapSource? bitmap = null;
        ClipThumbnail? thumbnail = null;
        if (raw.Image is { } image)
        {
            try
            {
                bitmap = image.Bitmap is not null
                    ? ImageCodec.EnsureOpaqueAlpha(image.Bitmap)
                    : image.Dib is not null ? ImageCodec.DecodeBitmap(image.Dib, isDib: true) : null;
                png = image.Png ?? (bitmap is not null ? ImageCodec.EncodePng(bitmap) : null);
                if (png is not null)
                {
                    thumbnail = bitmap is not null ? ImageCodec.CreateThumbnail(bitmap) : ImageCodec.CreateThumbnail(png);
                }
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                png = null;
                bitmap = null;
            }
            if (png is not null) formats.Add(new ClipboardFormatData("PNG", png));
        }

        if (formats.Count == 0) return null;
        var kind = raw.Files.Length > 0
            ? ClipKind.File
            : png is not null ? ClipKind.Image : DetectTextKind(text);
        var contentHash = ComputeCanonicalHash(kind, text, raw.Files, png, bitmap);
        return new ClipboardSnapshot(text, kind, sourceApp, formats, DateTimeOffset.Now, contentHash, thumbnail);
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

    public static string ComputeCanonicalHash(ClipKind kind, string text, string[] files, byte[]? png, BitmapSource? bitmap)
    {
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        switch (kind)
        {
            case ClipKind.File:
            {
                incremental.AppendData("FILE\0"u8);
                var normalized = string.Join(
                    '\n',
                    (files ?? [])
                    .Select(path => (path ?? string.Empty).Trim().ToLowerInvariant())
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
                incremental.AppendData(Encoding.UTF8.GetBytes(normalized));
                return Convert.ToHexString(incremental.GetHashAndReset());
            }
            case ClipKind.Image:
            {
                if (TryExtractCanonicalImagePixels(bitmap, png, out var width, out var height, out var pixels))
                {
                    incremental.AppendData("IMAGE\0"u8);
                    Span<byte> dimensions = stackalloc byte[8];
                    BinaryPrimitives.WriteInt32LittleEndian(dimensions[..4], width);
                    BinaryPrimitives.WriteInt32LittleEndian(dimensions[4..], height);
                    incremental.AppendData(dimensions);
                    incremental.AppendData(pixels);
                    return Convert.ToHexString(incremental.GetHashAndReset());
                }

                incremental.AppendData("IMAGE\0"u8);
                if (png is { Length: > 0 }) incremental.AppendData(png);
                return Convert.ToHexString(incremental.GetHashAndReset());
            }
            default:
            {
                incremental.AppendData("TEXT\0"u8);
                var normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
                incremental.AppendData(Encoding.UTF8.GetBytes(normalized));
                return Convert.ToHexString(incremental.GetHashAndReset());
            }
        }
    }

    private static bool TryExtractCanonicalImagePixels(
        BitmapSource? bitmap,
        byte[]? png,
        out int width,
        out int height,
        out byte[] pixels)
    {
        width = 0;
        height = 0;
        pixels = [];
        try
        {
            BitmapSource? source = bitmap;
            if (source is null && png is { Length: > 0 })
            {
                using var stream = new MemoryStream(png, writable: false);
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count > 0) source = decoder.Frames[0];
            }

            if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return false;
            if ((long)source.PixelWidth * source.PixelHeight > MaxCanonicalImagePixels) return false;

            var bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            width = bgra.PixelWidth;
            height = bgra.PixelHeight;
            var stride = width * 4;
            pixels = new byte[height * stride];
            bgra.CopyPixels(pixels, stride, 0);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            width = 0;
            height = 0;
            pixels = [];
            return false;
        }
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

    private static string? ReadString(System.Windows.IDataObject dataObject, string name) =>
        dataObject.GetDataPresent(name, false) ? Convert.ToString(dataObject.GetData(name, false)) : null;

    private static RawImage? ReadRawImage(System.Windows.IDataObject dataObject)
    {
        // 很多浏览器和图片编辑器只提供 PNG 或 DIB，不提供 WPF 的 Bitmap 格式
        foreach (var name in new[] { "PNG", "image/png" })
        {
            try
            {
                if (!dataObject.GetDataPresent(name, false)) continue;
                var bytes = ReadImageBytes(dataObject.GetData(name, false));
                // 只解析头部判断是否有效，不解码像素
                if (bytes is { Length: > 0 } && ImageCodec.GetImageDimensions(bytes).Width > 0) return new RawImage(bytes, null, null);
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
                    case BitmapSource bitmap:
                        // 冻结后即可交给后台线程编码；个别不可冻结的来源只能就地编码
                        if (bitmap.CanFreeze)
                        {
                            if (!bitmap.IsFrozen) bitmap.Freeze();
                            return new RawImage(null, null, bitmap);
                        }
                        return new RawImage(ImageCodec.EncodePng(bitmap), null, null);
                    case System.Drawing.Image drawingImage:
                        using (var stream = new MemoryStream())
                        {
                            drawingImage.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                            return new RawImage(stream.ToArray(), null, null);
                        }
                }
            }
        }
        catch (System.Runtime.InteropServices.COMException) { throw; }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException) { }

        foreach (var name in new[] { "DeviceIndependentBitmap", "DeviceIndependentBitmapV5", "CF_DIB", "CF_DIBV5" })
        {
            try
            {
                if (!dataObject.GetDataPresent(name, false)) continue;
                var bytes = ReadImageBytes(dataObject.GetData(name, false));
                if (bytes is { Length: >= 40 }) return new RawImage(null, bytes, null);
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
