#nullable enable

namespace EasyCon.Client;

public enum ServerConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Incompatible,
    Stopped,
}

/// <summary>连接与自动拉起选项。</summary>
public sealed class ServerConnectionOptions
{
    public Uri BaseUri { get; init; } = new("http://127.0.0.1:19391/");

    /// <summary>连接失败且未发现健康 server 时，是否启动同级 ezcon serve。</summary>
    public bool AutoLaunch { get; init; } = true;

    /// <summary>显式 server 可执行文件路径；为空时按 EASYCON_SERVER_EXE、同级 ezcon、PATH 顺序查找。</summary>
    public string? ServerExecutable { get; init; }

    /// <summary>自启 server 的父进程 PID（默认当前进程）。</summary>
    public int ParentProcessId { get; init; } = Environment.ProcessId;
}