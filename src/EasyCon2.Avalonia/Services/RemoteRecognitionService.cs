#nullable enable

using EasyCon.Capture;
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Protocol;
using System.Text.Json;

namespace EasyCon2.Avalonia.Services;

public sealed record LabelTestResult(double Match, byte[]? RoiPng, string LabelName);

/// <summary>
/// 远程识别服务：模板匹配与 OCR 都在服务端执行，客户端只提交参数、取回匹配度/文本/小图。
/// 实现 IOcrService 供 AI 工具层直接复用，不要求在 GUI 进程装配 Maa/OCR 能力。
/// </summary>
public interface IRemoteRecognitionService : IOcrService
{
    Task<LabelTestResult> TestLabelAsync(ImgLabel label, string labelJson, CancellationToken ct = default);
}

public sealed class RemoteRecognitionService : IRemoteRecognitionService
{
    private readonly ConnectedServer _server;

    public RemoteRecognitionService(ConnectedServer server)
    {
        _server = server;
    }

    public string Backend { get; private set; } = "server";
    public int LastConfidence { get; private set; }

    public bool Init(OcrConfig cfg) => true;

    public async Task<LabelTestResult> TestLabelAsync(ImgLabel label, string labelJson, CancellationToken ct = default)
    {
        RecognizeResultDto result = await _server.RecognizeAsync(new RecognizeRequestDto(
            "template-match",
            LabelJson: labelJson,
            LabelName: label.name,
            IncludeRoiPng: true), ct).ConfigureAwait(false);
        byte[]? roiPng = string.IsNullOrEmpty(result.RoiPng) ? null : Convert.FromBase64String(result.RoiPng);
        return new LabelTestResult(result.Match ?? 0, roiPng, label.name ?? "");
    }

    public string Recognize(ImageRef image, OcrQuery query)
    {
        try
        {
            RecognizeResultDto result = _server.RecognizeAsync(new RecognizeRequestDto(
                "ocr",
                ImageBase64: image.IsEmpty ? null : image.Base64,
                Roi: query.Width > 0 && query.Height > 0
                    ? new RecognizeRoiDto(query.X, query.Y, query.Width, query.Height) : null,
                Language: query.Language)).GetAwaiter().GetResult();
            LastConfidence = result.Confidence ?? 0;
            Backend = result.Backend ?? "server";
            return result.Text ?? "";
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"识别服务不可用: {ex.Message}", ex);
        }
    }

    public static string SerializeLabel(ImgLabel label) => JsonSerializer.Serialize(label);

    public void Dispose()
    {
    }
}