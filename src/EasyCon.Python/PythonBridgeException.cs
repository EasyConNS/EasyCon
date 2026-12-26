#nullable enable

namespace EasyCon.Python;

/// <summary>桥接参数转换失败；Python 侧映射为 <c>ValueError</c>。</summary>
public class PythonBridgeArgumentException : ArgumentException
{
    public PythonBridgeArgumentException(string message) : base(message)
    {
    }

    public PythonBridgeArgumentException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>运行被取消；Python 侧映射为 <c>easycon.CancelledError</c>，使脚本能执行 <c>finally</c> 清理。</summary>
public class PythonCancelledException : OperationCanceledException
{
    public PythonCancelledException(CancellationToken token) : base(token)
    {
    }
}