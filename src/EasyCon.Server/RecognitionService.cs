#nullable enable

using EasyCon.Capture;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Core.Hosting;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using OpenCvSharp;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>
/// 服务端识别服务：图像识别统一在持有 FrameHub 的进程内执行，客户端只提交参数、取回结果，
/// 不再为识别传输全分辨率帧。支持模板标签匹配（template-match）、OCR（ocr）与区域裁剪（crop）。
/// </summary>
public sealed class RecognitionService : IDisposable
{
    private readonly Func<string?> _ocrProfilePath;
    private readonly object _gate = new();
    private CapabilityLease? _ocrLease;
    private string? _ocrLeaseProfile;

    public RecognitionService(Func<string?> ocrProfilePath)
    {
        _ocrProfilePath = ocrProfilePath;
    }

    public Task<RecognizeResultDto> RecognizeAsync(RecognizeRequestDto request, FrameHub? frames, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (frames == null)
            throw new ApiException(409, ApiErrorCodes.CaptureNotFound, "当前 owner 租约未连接采集源，无法识别");
        string type = string.IsNullOrWhiteSpace(request.Type)
            ? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "type 不能为空（template-match | ocr | crop）")
            : request.Type.Trim().ToLowerInvariant();
        return type switch
        {
            "template-match" or "match" => Task.FromResult(MatchLabel(request, frames)),
            "ocr" => Task.FromResult(Ocr(request, frames, ct)),
            "crop" => Task.FromResult(Crop(request, frames)),
            _ => throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知识别类型: {request.Type}（应为 template-match | ocr | crop）"),
        };
    }

    /// <summary>标签模板匹配：按客户端提交的 ImgLabel JSON 在服务端最新帧上匹配，可附带命中的 ROI 小图。</summary>
    private RecognizeResultDto MatchLabel(RecognizeRequestDto request, FrameHub frames)
    {
        if (string.IsNullOrWhiteSpace(request.LabelJson))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "template-match 需要 labelJson");

        ImgLabel label;
        try
        {
            label = JsonSerializer.Deserialize<ImgLabel>(request.LabelJson, ApiJson.Options)
                ?? throw new InvalidDataException("标签内容为空");
        }
        catch (JsonException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"labelJson 无效: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
        }
        label.name = string.IsNullOrWhiteSpace(request.LabelName)
            ? label.name ?? ""
            : request.LabelName.Trim();
        if (string.IsNullOrWhiteSpace(label.name))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "标签名称不能为空（labelName 或 labelJson.name）");

        using FrameLease lease = AcquireFrame(frames);
        string content = request.LabelJson;
        LegacyLabelSource source = new(label.name, Path.Combine(AppPaths.DataDir, "preview.IL"), content,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))), 0);
        string? ocrPath = _ocrProfilePath();
        LabelGeneration generation = MaaLabelConverter.Build(new([source], [], 1),
            MaaLabelConverter.CacheRoot(Path.Combine(AppPaths.DataDir, "preview")), LegacyCompatibilityProfile.LegacyGui,
            ocrProfile: string.IsNullOrWhiteSpace(ocrPath) ? null : MaaOcrProfile.Load(ocrPath)).Generation!;
        generation.Preflight([label.name]);

        using MaaVisionService vision = new(generation);
        LegacyRecognitionTrace match = vision.MatchImage(label.name, lease.Mat, lease.Metadata.FrameId, lease.Metadata.SourceEpoch);

        string? roiPng = null;
        if (request.IncludeRoiPng && match.Box.Length == 4)
        {
            Mat mat = lease.Mat;
            int roiX = Math.Clamp(match.Box[0], 0, mat.Width);
            int roiY = Math.Clamp(match.Box[1], 0, mat.Height);
            int roiW = Math.Clamp(label.TargetWidth, 0, mat.Width - roiX);
            int roiH = Math.Clamp(label.TargetHeight, 0, mat.Height - roiY);
            if (roiW > 0 && roiH > 0)
            {
                using Mat roi = new(mat, new Rect(roiX, roiY, roiW, roiH));
                roiPng = Convert.ToBase64String(roi.ToBytes(".png"));
            }
        }

        return new RecognizeResultDto("template-match", match.LegacyFloat, match.LegacyInteger, match.Box,
            match.Route, null, null, roiPng, match.FrameId, match.SourceEpoch, "maa");
    }

    /// <summary>OCR：不传 imageBase64 时取服务端最新帧；与脚本运行共用 ScriptHostAssembler 装配的 OCR 能力。</summary>
    private RecognizeResultDto Ocr(RecognizeRequestDto request, FrameHub frames, CancellationToken ct)
    {
        byte[]? png = null;
        long? frameId = null, sourceEpoch = null;
        if (!string.IsNullOrWhiteSpace(request.ImageBase64))
        {
            try { png = Convert.FromBase64String(request.ImageBase64); }
            catch (FormatException ex) { throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"imageBase64 无效: {ex.Message}"); }
        }
        else
        {
            using FrameLease lease = AcquireFrame(frames);
            png = lease.EncodedPng.ToArray();
            frameId = lease.Metadata.FrameId;
            sourceEpoch = lease.Metadata.SourceEpoch;
        }

        IOcrService ocr = AcquireOcr();
        RecognizeRoiDto? roi = request.Roi;
        OcrQuery query = new()
        {
            Language = string.IsNullOrWhiteSpace(request.Language) ? null : request.Language,
            X = roi?.X ?? 0,
            Y = roi?.Y ?? 0,
            Width = roi?.Width ?? 0,
            Height = roi?.Height ?? 0,
        };
        string text = ocr.Recognize(ImageRef.FromBase64(Convert.ToBase64String(png)), query);
        return new RecognizeResultDto("ocr", Text: text, Confidence: ocr.LastConfidence,
            FrameId: frameId, SourceEpoch: sourceEpoch, Backend: ocr.Backend);
    }

    /// <summary>区域裁剪：返回 base64 PNG 小图（用于客户端取局部画面而不传整帧）。</summary>
    private RecognizeResultDto Crop(RecognizeRequestDto request, FrameHub frames)
    {
        RecognizeRoiDto roi = request.Roi ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "crop 需要 roi");
        byte[]? png = null;
        long? frameId = null, sourceEpoch = null;
        if (!string.IsNullOrWhiteSpace(request.ImageBase64))
        {
            try { png = Convert.FromBase64String(request.ImageBase64); }
            catch (FormatException ex) { throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"imageBase64 无效: {ex.Message}"); }
        }
        else
        {
            using FrameLease lease = AcquireFrame(frames);
            png = lease.EncodedPng.ToArray();
            frameId = lease.Metadata.FrameId;
            sourceEpoch = lease.Metadata.SourceEpoch;
        }

        using Mat source = Cv2.ImDecode(png, ImreadModes.Color);
        if (source.Empty())
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "图像解码失败");
        int x = Math.Clamp(roi.X, 0, source.Width);
        int y = Math.Clamp(roi.Y, 0, source.Height);
        int width = roi.Width > 0 ? Math.Clamp(roi.Width, 0, source.Width - x) : source.Width - x;
        int height = roi.Height > 0 ? Math.Clamp(roi.Height, 0, source.Height - y) : source.Height - y;
        if (width <= 0 || height <= 0)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "裁剪区域为空");
        using Mat cropped = new(source, new Rect(x, y, width, height));
        return new RecognizeResultDto("crop", Box: [x, y, width, height],
            RoiPng: Convert.ToBase64String(cropped.ToBytes(".png")), FrameId: frameId, SourceEpoch: sourceEpoch);
    }

    private static FrameLease AcquireFrame(FrameHub frames) =>
        frames.AcquireLatest() ?? throw new ApiException(409, ApiErrorCodes.CaptureNotFound, "没有可用的视频帧");

    /// <summary>供服务端 MCP/工具层复用同一份 OCR 能力（解码与模型初始化仍在服务端）。</summary>
    public IOcrService GetOcr() => AcquireOcr();

    private IOcrService AcquireOcr()
    {
        string? profile = _ocrProfilePath();
        lock (_gate)
        {
            if (_ocrLease != null && _ocrLeaseProfile == profile)
                return _ocrLease.Capabilities.Ocr ?? throw new ApiException(422, ApiErrorCodes.CapabilityMissing, "OCR 能力不可用");
            _ocrLease?.Dispose();
            _ocrLease = ScriptHostAssembler.Assemble(new ScriptHostContext
            {
                AppDir = AppDomain.CurrentDomain.BaseDirectory,
                MaaOcrProfilePath = profile,
                EnableInference = false,
            });
            _ocrLeaseProfile = profile;
            return _ocrLease.Capabilities.Ocr ?? throw new ApiException(422, ApiErrorCodes.CapabilityMissing, "OCR 能力不可用");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _ocrLease?.Dispose();
            _ocrLease = null;
        }
    }
}