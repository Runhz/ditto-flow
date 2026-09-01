using System.IO;
using System.Windows.Media.Imaging;

namespace DittoFlow.Services;

internal static class ImageCodec
{
    public static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static BitmapImage? DecodeThumbnail(byte[] bytes, bool isDib = false, int width = 160)
    {
        try
        {
            var imageBytes = isDib ? AddBitmapFileHeader(bytes) : bytes;
            using var stream = new MemoryStream(imageBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = width;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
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
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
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
