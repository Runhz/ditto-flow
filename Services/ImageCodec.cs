using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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

    public static (int Width, int Height) GetImageDimensions(byte[] bytes, bool isDib = false)
    {
        try
        {
            var bitmap = DecodeBitmap(bytes, isDib);
            return bitmap is not null ? (bitmap.PixelWidth, bitmap.PixelHeight) : (0, 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static string FormatFileSize(long byteCount)
    {
        if (byteCount < 1024) return $"{byteCount} B";
        if (byteCount < 1024 * 1024) return $"{byteCount / 1024.0:F1} KB";
        return $"{byteCount / (1024.0 * 1024.0):F1} MB";
    }

    public static BitmapSource? DecodeThumbnail(byte[] bytes, bool isDib = false, int width = 64)
    {
        try
        {
            var bitmap = DecodeBitmap(bytes, isDib);
            if (bitmap is null) return null;

            if (bitmap.PixelWidth <= width) return bitmap;

            var scale = (double)width / bitmap.PixelWidth;
            var transformed = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            transformed.Freeze();
            return transformed;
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
