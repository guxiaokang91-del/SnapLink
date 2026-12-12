using System.Drawing.Imaging;
using RapidOcrNet;
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;
using ZXing.Windows.Compatibility;

namespace SnapLink;

internal enum RecognitionKind { QrCode, Text }

internal static class ImageRecognition
{
    internal static Bitmap CreateQrCode(string text) => new BarcodeWriter
    {
        Format = BarcodeFormat.QR_CODE,
        Options = new QrCodeEncodingOptions
        {
            Width = 480, Height = 480, Margin = 4, CharacterSet = "UTF-8",
            ErrorCorrection = ErrorCorrectionLevel.M
        }
    }.Write(text);

    internal static string Read(Bitmap image, RecognitionKind kind) =>
        kind == RecognitionKind.QrCode ? ReadQrCodes(image) : ReadText(image);

    private static string ReadQrCodes(Bitmap image)
    {
        var reader = new BarcodeReader
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                PossibleFormats = [BarcodeFormat.QR_CODE],
                TryHarder = true,
                TryInverted = true
            }
        };
        var results = reader.DecodeMultiple(image);
        if (results is not { Length: > 0 }) return reader.Decode(image)?.Text ?? "";
        return string.Join(Environment.NewLine + Environment.NewLine,
            results.Select(result => result.Text).Distinct(StringComparer.Ordinal));
    }

    private static string ReadText(Bitmap image)
    {
        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);
        png.Position = 0;
        using var pixels = SKBitmap.Decode(png) ?? throw new ArgumentException("Unable to decode image.");

        string applicationDirectory = AppContext.BaseDirectory;
        var models = RapidOcrModelSet.PPOCRv6Tiny;
        using var engine = new RapidOcr();
        engine.InitModels(models with
        {
            DetModelPath = Path.Combine(applicationDirectory, models.DetModelPath),
            ClsModelPath = Path.Combine(applicationDirectory, models.ClsModelPath),
            RecModelPath = Path.Combine(applicationDirectory, models.RecModelPath),
            KeysPath = Path.Combine(applicationDirectory, models.KeysPath)
        });
        return engine.Detect(pixels, RapidOcrOptions.PPOCRv6).StrRes.Trim().ReplaceLineEndings();
    }
}
