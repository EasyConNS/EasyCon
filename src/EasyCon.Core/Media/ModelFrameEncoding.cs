using OpenCvSharp;

namespace EasyCon.Core.Media;

/// <summary>
/// 模型侧帧压缩实现（OpenCV）：PNG 全帧 → 半分辨率 JPEG（质量 80）。
/// Ai 工具层只接受 FrameModelEncoder 委托，具体编码由组合根注入。
/// </summary>
public static class ModelFrameEncoding
{
    public static string EncodeForModel(string pngBase64)
    {
        using var mat = Mat.FromImageData(Convert.FromBase64String(pngBase64));
        if (mat.Empty())
            return pngBase64;

        using var resized = new Mat();
        Cv2.Resize(mat, resized, new Size(Math.Max(1, mat.Width / 2), Math.Max(1, mat.Height / 2)),
            0, 0, InterpolationFlags.Linear);
        return Convert.ToBase64String(
            resized.ToBytes(".jpg", [new ImageEncodingParam(ImwriteFlags.JpegQuality, 80)]));
    }
}