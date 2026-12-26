using OpenCvSharp;
using System.Diagnostics;

namespace EasyCon.Capture;

/// <summary>采集端口；通用帧生产者不依赖具体摄像头，也不依赖 Maa。</summary>
public interface IFrameSource : IDisposable
{
    bool IsOpened { get; }
    Mat GetMatFrame();
    void SetProperties(int width, int height);
}

public static class FrameMetadataFactory
{
    public static FrameMetadata FromImage(Mat image) => new("image", 0, 0,
        Stopwatch.GetTimestamp(), Stopwatch.Frequency,
        new FrameSize(image.Width, image.Height), new FrameSize(image.Width, image.Height), "identity",
        image.Type() == MatType.CV_8UC1 ? "Gray8" : image.Type() == MatType.CV_8UC3 ? "BGR8"
            : image.Type() == MatType.CV_8UC4 ? "BGRA8" : image.Type().ToString());

    public static FrameSize ToFrameSize(this Size size) => new(size.Width, size.Height);

    public static Rect ToRect(this FrameCrop crop) => new(crop.X, crop.Y, crop.Width, crop.Height);
}

public static class FrameNormalizationExecution
{
    public static FrameInterpolation ToPure(this InterpolationFlags flags) => flags switch
    {
        InterpolationFlags.Linear => FrameInterpolation.Linear,
        InterpolationFlags.Cubic => FrameInterpolation.Cubic,
        InterpolationFlags.Area => FrameInterpolation.Area,
        InterpolationFlags.Lanczos4 => FrameInterpolation.Lanczos4,
        InterpolationFlags.LinearExact => FrameInterpolation.LinearExact,
        _ => FrameInterpolation.Nearest,
    };

    public static InterpolationFlags ToOpenCv(this FrameInterpolation interpolation) => interpolation switch
    {
        FrameInterpolation.Linear => InterpolationFlags.Linear,
        FrameInterpolation.Cubic => InterpolationFlags.Cubic,
        FrameInterpolation.Area => InterpolationFlags.Area,
        FrameInterpolation.Lanczos4 => InterpolationFlags.Lanczos4,
        FrameInterpolation.LinearExact => InterpolationFlags.LinearExact,
        _ => InterpolationFlags.Nearest,
    };

    public static Mat Apply(this FrameNormalization normalization, Mat input)
    {
        if (input.Empty()) throw new ArgumentException("采集帧为空", nameof(input));
        if (normalization.Rotation is not (0 or 90 or 180 or 270))
            throw new ArgumentException("旋转只支持 0/90/180/270 度");
        Rect crop = normalization.Crop?.ToRect() ?? new Rect(0, 0, input.Width, input.Height);
        if (crop.X < 0 || crop.Y < 0 || crop.Width <= 0 || crop.Height <= 0 ||
            (long)crop.X + crop.Width > input.Width || (long)crop.Y + crop.Height > input.Height)
            throw new ArgumentException("采集裁剪范围超出输入画面");
        using Mat region = new(input, crop);
        using Mat converted = new();
        Mat bgr = region;
        if (input.Type() == MatType.CV_8UC3) { }
        else if (input.Type() == MatType.CV_8UC1) { Cv2.CvtColor(region, converted, ColorConversionCodes.GRAY2BGR); bgr = converted; }
        else if (input.Type() == MatType.CV_8UC4) { Cv2.CvtColor(region, converted, ColorConversionCodes.BGRA2BGR); bgr = converted; }
        else throw new ArgumentException("采集只接受 8 位灰度、BGR 或 BGRA 帧");
        using Mat rotated = new();
        if (normalization.Rotation != 0) Cv2.Rotate(bgr, rotated, normalization.Rotation switch
        {
            90 => RotateFlags.Rotate90Clockwise,
            180 => RotateFlags.Rotate180,
            _ => RotateFlags.Rotate90Counterclockwise,
        });
        Mat canonical = normalization.Rotation == 0 ? bgr : rotated;
        if ((long)canonical.Width * FrameNormalization.Height != (long)canonical.Height * FrameNormalization.Width)
            throw new ArgumentException("采集画面不是 16:9，请明确配置裁剪或旋转");
        if (canonical.Width == FrameNormalization.Width && canonical.Height == FrameNormalization.Height) return canonical.Clone();
        Mat result = new();
        try
        {
            Cv2.Resize(canonical, result, new Size(FrameNormalization.Width, FrameNormalization.Height), 0, 0, normalization.Interpolation.ToOpenCv());
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}