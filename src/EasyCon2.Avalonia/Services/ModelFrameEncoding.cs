using SkiaSharp;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// UI 侧模型帧压缩实现（SkiaSharp）：PNG 全帧 → 半分辨率 JPEG（质量 80）。
/// 与 server/Core 的 OpenCV 版本语义一致，但 UI 不引入 OpenCV。
/// </summary>
public static class ModelFrameEncoding
{
    public static string EncodeForModel(string pngBase64)
    {
        try
        {
            byte[] raw = Convert.FromBase64String(pngBase64);
            using SKBitmap? source = SKBitmap.Decode(raw);
            if (source is null || source.Width <= 0 || source.Height <= 0)
                return pngBase64;

            int width = Math.Max(1, source.Width / 2);
            int height = Math.Max(1, source.Height / 2);
            using SKImage image = SKImage.FromBitmap(source);
            using SKSurface surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.DrawImage(image, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            using SKImage snapshot = surface.Snapshot();
            using SKData? data = snapshot.Encode(SKEncodedImageFormat.Jpeg, 80);
            return data is null ? pngBase64 : Convert.ToBase64String(data.ToArray());
        }
        catch
        {
            return pngBase64;
        }
    }
}