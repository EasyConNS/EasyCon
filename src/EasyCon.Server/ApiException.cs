#nullable enable

namespace EasyCon.Server;

/// <summary>API 层受控错误：HTTP 状态 + 稳定错误码 + 展示文案（+ 可选详情）。</summary>
public sealed class ApiException(int statusCode, string errorCode, string message,
    IReadOnlyDictionary<string, object?>? details = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string ErrorCode { get; } = errorCode;
    public IReadOnlyDictionary<string, object?>? Details { get; } = details;
}