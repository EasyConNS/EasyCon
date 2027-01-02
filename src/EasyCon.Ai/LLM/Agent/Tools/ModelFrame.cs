using EasyCon.Core.Capabilities;

namespace EasyCon.Core.LLM.Agent.Tools;

/// <summary>模型侧帧编码委托：宿主注入压缩实现（如 OpenCV 解码→半分辨率 JPEG）；null 时原样透传。</summary>
public delegate string FrameModelEncoder(string pngBase64);

/// <summary>
/// 模型侧帧编码：把能力端口产出的 PNG 帧转成对模型省 token 的半分辨率 JPEG。
/// 端口契约（D4）固定 Base64 PNG 全帧；面向模型的压缩是工具层表现策略，
/// 不反向写进能力接口。解码失败时原样返回 PNG（上层按"有帧"继续，宁可多花 token 不可瞎）。
/// Ai 工程不依赖 OpenCV：具体编码由宿主经 <see cref="FrameModelEncoder"/> 注入。
/// </summary>
internal static class ModelFrame
{
    /// <summary>
    /// 取帧类工具唯一入口：整帧捕获（语义化 <see cref="ICaptureSource.CaptureFullFrame"/>）→
    /// 首帧等待（连接后立即取帧的时序竞争，共约 2 秒有界重试）→ 模型侧压缩。
    /// 无帧返回 null，由调用方决定错误文案；OCR 类工具直接走 CaptureFrame/CaptureFullFrame，
    /// 不要用本方法（压缩伤识别率）。
    /// </summary>
    public static async Task<string?> CaptureForModelAsync(
        ICaptureSource source, CancellationToken ct = default, FrameModelEncoder? encoder = null)
    {
        var png = source.CaptureFullFrame();
        for (var attempt = 0; string.IsNullOrEmpty(png) && attempt < 9; attempt++)
        {
            try
            {
                await Task.Delay(200, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            png = source.CaptureFullFrame();
        }
        return string.IsNullOrEmpty(png) ? null : EncodeForModel(png, encoder);
    }

    public static string EncodeForModel(string pngBase64, FrameModelEncoder? encoder = null)
    {
        if (encoder is null)
            return pngBase64;
        try
        {
            var encoded = encoder(pngBase64);
            return string.IsNullOrEmpty(encoded) ? pngBase64 : encoded;
        }
        catch
        {
            return pngBase64;
        }
    }

    /// <summary>按魔数识别 base64 图片 MIME（JPEG/PNG），透传时避免把 PNG 标成 image/jpeg。</summary>
    public static string DetectMime(string base64)
    {
        try
        {
            byte[] head = Convert.FromBase64String(base64.Length > 16 ? base64[..16] + "==" : base64);
            if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xD8)
                return "image/jpeg";
            if (head.Length >= 4 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
                return "image/png";
        }
        catch
        {
            // 非法 base64（如测试假帧）按默认 JPEG 兼容旧语义
        }
        return "image/jpeg";
    }
}