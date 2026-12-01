using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DittoFlow.Models;

namespace DittoFlow.Services;

public static class ImageCodec
{
    public static byte[] EncodePng(BitmapSource source)
    {
        var opaqueSource = EnsureOpaqueAlpha(source);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(opaqueSource));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static byte[] CreatePngFromDib(byte[] dib)
    {
        var bitmap = DecodeBitmap(dib, true);
        return bitmap is not null ? EncodePng(bitmap) : [];
    }

    public static byte[] CreateDibBytes(BitmapSource source)
    {
        try
        {
            var opaqueSource = EnsureOpaqueAlpha(source);
            var encoder = new BmpBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(opaqueSource));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            var bmpBytes = stream.ToArray();
            return bmpBytes.Length > 14 ? bmpBytes[14..] : [];
        }
        catch
        {
            return [];
        }
    }

    public static string FormatFileSize(long byteCount)
    {
        if (byteCount < 1024) return $"{byteCount} B";
        if (byteCount < 1024 * 1024) return $"{byteCount / 1024.0:F1} KB";
        return $"{byteCount / (1024.0 * 1024.0):F1} MB";
    }

    /// <summary>
    /// 按目标宽度解码缩略图。结果是独立的小位图（已 Freeze，可跨线程），不持有原图引用：
    /// 旧实现用 TransformedBitmap 包裹全尺寸位图，每张 38px 缩略图背后都常驻一整张原图（4K 截图约 33MB）。
    /// </summary>
    public static BitmapSource? DecodeThumbnail(byte[] bytes, bool isDib = false, int width = 64)
    {
        try
        {
            var frame = OpenFrame(bytes, isDib);
            return frame is null ? null : RenderScaledCopy(frame, width);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>列表缩略图的最长边像素（40px 显示框 × 最高 400% / 高分屏清晰缩略图）。</summary>
    public const int ThumbnailMaxSide = 160;

    /// <summary>采集时预生成列表缩略图（几 KB 的 PNG），之后打开面板无需再读取、解码整张原图。</summary>
    public static ClipThumbnail? CreateThumbnail(BitmapSource source)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;
        var longSide = Math.Max(source.PixelWidth, source.PixelHeight);
        var scale = longSide > ThumbnailMaxSide ? (double)ThumbnailMaxSide / longSide : 1.0;
        var small = RenderScaledCopy(source, scale);
        return new ClipThumbnail(source.PixelWidth, source.PixelHeight, EncodePng(small));
    }

    public static ClipThumbnail? CreateThumbnail(byte[] bytes, bool isDib = false)
    {
        try
        {
            var frame = OpenFrame(bytes, isDib);
            return frame is null ? null : CreateThumbnail(frame);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取原始分辨率，只解析头部，不解码像素。</summary>
    public static (int Width, int Height) GetImageDimensions(byte[] bytes, bool isDib = false)
    {
        try
        {
            var frame = OpenFrame(bytes, isDib);
            return frame is not null ? (frame.PixelWidth, frame.PixelHeight) : (0, 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static BitmapFrame? OpenFrame(byte[] bytes, bool isDib)
    {
        var imageBytes = isDib ? AddBitmapFileHeader(bytes) : bytes;
        // CacheOption.None：按需解码，缩放管线只流式读取所需像素，不缓存整张原图
        var decoder = BitmapDecoder.Create(
            new MemoryStream(imageBytes, writable: false),
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);
        return decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
    }

    private static BitmapSource RenderScaledCopy(BitmapSource frame, int maxWidth) =>
        RenderScaledCopy(frame, frame.PixelWidth > maxWidth ? (double)maxWidth / frame.PixelWidth : 1.0);

    private static BitmapSource RenderScaledCopy(BitmapSource frame, double scale)
    {
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
        {
            var empty = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4);
            empty.Freeze();
            return empty;
        }

        var result = CopyScaled(frame, scale, out var allAlphaZero);
        // GDI / Snipaste 的 32 位 DIB 第 4 字节是填充位（全 0），按 Alpha 解读会整张透明：改用 Bgr32 忽略该字节重来
        if (allAlphaZero)
        {
            var opaqueFrame = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
            result = CopyScaled(opaqueFrame, scale, out _);
        }
        return result;
    }

    private static BitmapSource CopyScaled(BitmapSource frame, double scale, out bool allAlphaZero)
    {
        var clampedScale = scale > 0 && scale < 1.0 ? scale : 1.0;
        var width = clampedScale < 1.0
            ? Math.Max(1, (int)Math.Round(frame.PixelWidth * clampedScale))
            : frame.PixelWidth;
        var height = clampedScale < 1.0
            ? Math.Max(1, (int)Math.Round(frame.PixelHeight * clampedScale))
            : frame.PixelHeight;

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(frame, new System.Windows.Rect(0, 0, width, height));
        }

        var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);

        var stride = width * 4;
        var pixels = new byte[height * stride];
        rendered.CopyPixels(pixels, stride, 0);

        allAlphaZero = true;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                allAlphaZero = false;
                break;
            }
        }

        var copy = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    /// <summary>预览用：限制最长边，避免超大图整张常驻内存。</summary>
    public static BitmapSource? DecodePreview(byte[] bytes, bool isDib, int maxWidth)
    {
        try
        {
            var frame = OpenFrame(bytes, isDib);
            return frame is null ? null : RenderScaledCopy(frame, maxWidth);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// OCR 输入：缩到最长边 maxSide 以内，输出 BGRA8 像素并合成到白底（透明截图里的黑字不会变成黑底黑字）。
    /// </summary>
    public static byte[]? DecodeForOcr(byte[] bytes, bool isDib, int maxSide, out int width, out int height)
    {
        width = height = 0;
        try
        {
            var frame = OpenFrame(bytes, isDib);
            if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0) return null;
            var longSide = Math.Max(frame.PixelWidth, frame.PixelHeight);
            var scaled = RenderScaledCopy(frame, longSide > maxSide ? (double)maxSide / longSide : 1.0);
            width = scaled.PixelWidth;
            height = scaled.PixelHeight;
            var stride = width * 4;
            var pixels = new byte[height * stride];
            scaled.CopyPixels(pixels, stride, 0);
            if (scaled.Format == PixelFormats.Pbgra32)
            {
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    var background = 255 - pixels[i + 3];
                    pixels[i] = (byte)Math.Min(255, pixels[i] + background);
                    pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] + background);
                    pixels[i + 2] = (byte)Math.Min(255, pixels[i + 2] + background);
                    pixels[i + 3] = 255;
                }
            }
            else
            {
                for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            }
            return pixels;
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource? DecodeBitmap(byte[] bytes, bool isDib = false)
    {
        try
        {
            var imageBytes = isDib ? AddBitmapFileHeader(bytes) : bytes;
            using var stream = new MemoryStream(imageBytes);
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            return EnsureOpaqueAlpha(frame);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource EnsureOpaqueAlpha(BitmapSource source)
    {
        try
        {
            BitmapSource converted = source;
            if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32)
            {
                converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            }

            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            if (width <= 0 || height <= 0) return source;

            var stride = width * 4;
            var pixels = new byte[height * stride];
            converted.CopyPixels(pixels, stride, 0);

            // Check if all alpha bytes are 0 (e.g. from GDI / 32-bit DIB where 4th byte is unused 0x00)
            bool allZero = true;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                {
                    allZero = false;
                    break;
                }
            }

            if (allZero)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                }
                var fixedBitmap = BitmapSource.Create(width, height, source.DpiX, source.DpiY, PixelFormats.Bgra32, null, pixels, stride);
                fixedBitmap.Freeze();
                return fixedBitmap;
            }

            if (!source.IsFrozen)
            {
                try { source.Freeze(); } catch { }
            }
            return source;
        }
        catch
        {
            return source;
        }
    }

    private static byte[] AddBitmapFileHeader(byte[] dib)
    {
        if (dib.Length < 40)
        {
            throw new InvalidDataException("CF_DIB 数据过短。");
        }
        var headerSize = BitConverter.ToUInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colorsUsed = BitConverter.ToUInt32(dib, 32);
        var paletteEntries = colorsUsed > 0 ? colorsUsed : bitCount <= 8 ? 1u << bitCount : 0u;
        var maskBytes = headerSize == 40 && compression == 3 ? 12u
            : headerSize == 40 && compression == 6 ? 16u
            : 0u;
        var pixelOffset = 14u + headerSize + paletteEntries * 4u + maskBytes;
        var fileSize = checked((uint)(14 + dib.Length));
        var bmp = new byte[fileSize];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }
}
