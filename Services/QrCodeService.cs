using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace DittoFlow.Services;

public static class QrCodeService
{
    /// <summary>
    /// 将任意文本或网址编码为高分辨率的纯净 WPF BitmapSource 二维码图片
    /// </summary>
    public static BitmapSource? GenerateQrCode(string text, int size = 260)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            var writer = new BarcodeWriterPixelData
            {
                Format = BarcodeFormat.QR_CODE,
                Options = new QrCodeEncodingOptions
                {
                    Height = size,
                    Width = size,
                    Margin = 1,
                    CharacterSet = "UTF-8",
                    ErrorCorrection = ErrorCorrectionLevel.M
                }
            };

            var pixelData = writer.Write(text);
            if (pixelData is null) return null;

            var bitmap = BitmapSource.Create(
                pixelData.Width,
                pixelData.Height,
                96,
                96,
                PixelFormats.Bgr32,
                null,
                pixelData.Pixels,
                pixelData.Width * 4);

            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GenerateQrCode failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 从 WPF BitmapSource 中自动检测并识别二维码 / 条形码内容
    /// </summary>
    public static string? DecodeFromBitmap(BitmapSource? source)
    {
        if (source is null) return null;

        try
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4;
            byte[] pixels = new byte[height * stride];
            converted.CopyPixels(pixels, stride, 0);

            var luminanceSource = new RGBLuminanceSource(pixels, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
            var binarizer = new HybridBinarizer(luminanceSource);
            var binaryBitmap = new BinaryBitmap(binarizer);

            var reader = new MultiFormatReader();
            var hints = new System.Collections.Generic.Dictionary<DecodeHintType, object>
            {
                { DecodeHintType.POSSIBLE_FORMATS, new[] { BarcodeFormat.QR_CODE, BarcodeFormat.CODE_128, BarcodeFormat.EAN_13, BarcodeFormat.DATA_MATRIX } },
                { DecodeHintType.TRY_HARDER, true },
                { DecodeHintType.CHARACTER_SET, "UTF-8" }
            };

            var result = reader.decode(binaryBitmap, hints);
            return result?.Text;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"DecodeFromBitmap failed: {ex.Message}");
            return null;
        }
    }
}
