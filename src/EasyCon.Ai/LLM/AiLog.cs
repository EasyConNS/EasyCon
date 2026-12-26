namespace EasyCon.Core.LLM;

/// <summary>Ai 层诊断日志转发器：不依赖 Core.Logging，可选由宿主注入汇点。</summary>
public static class AiLog
{
    /// <summary>宿主注入的日志汇点（null = 未接宿主）。必须线程安全。</summary>
    public static Action<string>? Sink;

    public static void Info(string message) => Write("INFO", message);

    static void Write(string level, string message)
    {
        System.Diagnostics.Debug.WriteLine($"[EasyCon.Ai:{level}] {message}");
        try
        {
            Sink?.Invoke($"[{level}] {message}");
        }
        catch
        {
            // 日志汇点自身的异常不再反噬调用方
        }
    }
}