#nullable enable
using OpenCvSharp;

namespace EasyCon.Core.Maa;

/// <summary>
/// P2 接入点。显式图像始终由调用方提供（优先原始 BGR Mat，也支持 PNG）；识别实现不得在内部重新截图。
/// RawImage 必须是 CV_8UC3 连续内存，调用方保证其在识别完成前存活；RawImage 非空时忽略 Png。
/// </summary>
public sealed record MaaRecognitionRequest(string Type, string Parameters, ReadOnlyMemory<byte> Png,
    string RequestId, string? RunId, string? ResourceGeneration, Mat? RawImage = null);

public sealed record MaaRecognitionResult(string RequestId, string NativeStatus, string? Detail, string? ErrorCode, bool? Hit = null);

public interface IMaaRecognitionSession : IAsyncDisposable
{
    Task<MaaRecognitionResult> RecognizeAsync(MaaRecognitionRequest request, CancellationToken token);
    Task StopAsync();
}