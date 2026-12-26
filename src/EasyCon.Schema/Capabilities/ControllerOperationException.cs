namespace EasyCon.Core.Maa;

/// <summary>控制器操作错误（按 ErrorCode 供 UI/Server 区分 Busy/InputDisconnected 等）。</summary>
public sealed class ControllerOperationException(string errorCode, string message) : InvalidOperationException(message)
{
    public string ErrorCode { get; } = errorCode;
}