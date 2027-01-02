using OpenCvSharp;

namespace EasyCon.Capture;

/// <summary>
/// 识图标签的纯结构格式校验（编译期与转换期共用）：只用 OpenCV，不加载 Maa、不写缓存、不要求 OCR profile。
/// 规则与 MaaLabelConverter 的转换校验同源；编译期在 @label 引用处直接报诊断。
/// </summary>
public static class ImgLabelFormat
{
    public static void ValidateRoi(ImgLabel label)
    {
        if (label.RangeX < 0 || label.RangeY < 0 || label.RangeWidth <= 0 || label.RangeHeight <= 0 ||
            (long)label.RangeX + label.RangeWidth > FrameNormalization.Width ||
            (long)label.RangeY + label.RangeHeight > FrameNormalization.Height)
            throw new InvalidDataException("ROI 必须位于 1920×1080 规范图像范围内");
    }

    /// <summary>模板结构校验与 BGR 准备：算法、目标尺寸、解码、位深、通道、透明掩码。返回的 Mat 由调用方释放。</summary>
    public static Mat Prepare(ImgLabel label, int[] roi, out bool mask, out bool nativeAvailable)
    {
        if (label.searchMethod is not (SearchMethod.SqDiffNormed or SearchMethod.CCorrNormed or SearchMethod.CCoeffNormed or
            SearchMethod.MaskedSqDiffNormed or SearchMethod.EdgeDetectXY or SearchMethod.EdgeDetectLaplacian))
            throw new NotSupportedException($"不支持算法 {label.searchMethod}");
        if (label.TargetWidth > label.RangeWidth || label.TargetHeight > label.RangeHeight)
            throw new InvalidDataException("声明的目标区域大于搜索范围");
        using Mat original = Cv2.ImDecode(Convert.FromBase64String(label.ImgBase64), ImreadModes.Unchanged);
        if (original.Empty() || original.Depth() != MatType.CV_8U)
            throw new InvalidDataException("模板为空或位深不是 8 位");
        if (original.Width > roi[2] || original.Height > roi[3])
            throw new InvalidDataException($"实际模板 {original.Width}×{original.Height} 大于 ROI {roi[2]}×{roi[3]}");
        Mat color = new();
        try
        {
            if (original.Channels() == 4) Cv2.CvtColor(original, color, ColorConversionCodes.BGRA2BGR);
            else if (original.Channels() == 1) Cv2.CvtColor(original, color, ColorConversionCodes.GRAY2BGR);
            else if (original.Channels() == 3) original.CopyTo(color);
            else throw new InvalidDataException("模板通道数不支持");
            mask = label.searchMethod == SearchMethod.MaskedSqDiffNormed;
            nativeAvailable = label.searchMethod is SearchMethod.SqDiffNormed or SearchMethod.CCorrNormed or SearchMethod.CCoeffNormed;
            if (mask)
            {
                if (original.Channels() != 4) throw new InvalidDataException("透明匹配需要四通道模板");
                bool visible = false, collision = false;
                int height = original.Height, width = original.Width;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        Vec4b pixel = original.At<Vec4b>(y, x);
                        if (pixel.Item3 == 0) color.Set(y, x, new Vec3b(0, 255, 0));
                        else
                        {
                            visible = true;
                            collision |= pixel.Item0 == 0 && pixel.Item1 == 255 && pixel.Item2 == 0;
                        }
                    }
                if (!visible) throw new InvalidDataException("模板完全透明");
                nativeAvailable = !collision;
            }
            return color;
        }
        catch { color.Dispose(); throw; }
    }

    /// <summary>格式检查：返回错误消息，null = 合格。OCR 标签只做 ROI/内容检查（模型校验需要 profile，在转换期执行）。</summary>
    public static string? Check(ImgLabel label)
    {
        try
        {
            ValidateRoi(label);
            if (label.ImgBase64 == null) throw new InvalidDataException("模板或文本内容为 null");
            if (label.searchMethod != SearchMethod.TesserDetect)
            {
                using Mat color = Prepare(label, [label.RangeX, label.RangeY, label.RangeWidth, label.RangeHeight], out _, out _);
            }
            return null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or OpenCVException or NotSupportedException)
        {
            return ex.Message;
        }
    }
}