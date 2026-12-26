using EasyCon.Client;
using SkiaSharp;

namespace EasyCon2.Avalonia.TagEditor;

/// <summary>把 Client 纯像素帧租约（BGR8/灰度/BGRA）编码为 PNG 字节；不依赖 OpenCV。</summary>
internal static class FramePngEncoder
{
    public static byte[]? Encode(FrameLease lease)
    {
        if (lease.Width <= 0 || lease.Height <= 0 || lease.Pixels.IsEmpty)
            return null;
        try
        {
            SKImageInfo info = new(lease.Width, lease.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using SKBitmap bitmap = new(info);
            ReadOnlySpan<byte> src = lease.Pixels.Span;
            int channels = lease.Channels;
            int srcStride = lease.Width * channels;
            unsafe
            {
                byte* dstBase = (byte*)bitmap.GetPixels();
                if (dstBase == null) return null;
                for (int y = 0; y < lease.Height; y++)
                {
                    byte* dst = dstBase + y * bitmap.RowBytes;
                    ReadOnlySpan<byte> row = src.Slice(y * srcStride, srcStride);
                    for (int x = 0; x < lease.Width; x++)
                    {
                        int si = x * channels;
                        byte* d = dst + x * 4;
                        switch (channels)
                        {
                            case 3:
                                d[0] = row[si];
                                d[1] = row[si + 1];
                                d[2] = row[si + 2];
                                d[3] = 255;
                                break;
                            case 4:
                                d[0] = row[si];
                                d[1] = row[si + 1];
                                d[2] = row[si + 2];
                                d[3] = row[si + 3];
                                break;
                            case 1:
                                byte g = row[si];
                                d[0] = d[1] = d[2] = g;
                                d[3] = 255;
                                break;
                            default:
                                d[0] = d[1] = d[2] = 0;
                                d[3] = 255;
                                break;
                        }
                    }
                }
            }
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData? data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }
    /// <summary>按 ROI 编码 PNG；x/y/w/h 任一为负表示整帧，越界按帧边界收敛，空 ROI 返回 null。</summary>
    public static byte[]? EncodeRegion(FrameLease lease, int x, int y, int width, int height)
    {
        if (lease.Width <= 0 || lease.Height <= 0 || lease.Pixels.IsEmpty)
            return null;
        if (x < 0 || y < 0 || width < 0 || height < 0)
            return Encode(lease);
        x = Math.Clamp(x, 0, lease.Width);
        y = Math.Clamp(y, 0, lease.Height);
        width = Math.Clamp(width, 0, lease.Width - x);
        height = Math.Clamp(height, 0, lease.Height - y);
        if (width == 0 || height == 0)
            return null;
        try
        {
            SKImageInfo info = new(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using SKBitmap bitmap = new(info);
            ReadOnlySpan<byte> src = lease.Pixels.Span;
            int channels = lease.Channels;
            int srcStride = lease.Width * channels;
            unsafe
            {
                byte* dstBase = (byte*)bitmap.GetPixels();
                if (dstBase == null) return null;
                for (int rowIndex = 0; rowIndex < height; rowIndex++)
                {
                    byte* dst = dstBase + rowIndex * bitmap.RowBytes;
                    ReadOnlySpan<byte> row = src.Slice((y + rowIndex) * srcStride, srcStride);
                    for (int col = 0; col < width; col++)
                    {
                        int si = (x + col) * channels;
                        byte* d = dst + col * 4;
                        switch (channels)
                        {
                            case 3:
                                d[0] = row[si];
                                d[1] = row[si + 1];
                                d[2] = row[si + 2];
                                d[3] = 255;
                                break;
                            case 4:
                                d[0] = row[si];
                                d[1] = row[si + 1];
                                d[2] = row[si + 2];
                                d[3] = row[si + 3];
                                break;
                            case 1:
                                byte g = row[si];
                                d[0] = d[1] = d[2] = g;
                                d[3] = 255;
                                break;
                            default:
                                d[0] = d[1] = d[2] = 0;
                                d[3] = 255;
                                break;
                        }
                    }
                }
            }
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData? data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch
        {
            return null;
        }
    }

}