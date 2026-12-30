#nullable enable

using EasyCon.Protocol;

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

    /// <summary>显式 server 可执行文件路径；为空时按同级 ezcon、PATH 顺序查找。</summary>
    public string? ServerExecutable { get; init; }

    /// <summary>自启 server 的父进程 PID（默认当前进程）。</summary>
    public int ParentProcessId { get; init; } = Environment.ProcessId;

    /// <summary>请求鉴权 token；为空时用写死的 <see cref="ApiAuth.DefaultToken"/>（不读环境变量）。</summary>
    public string? Token { get; init; }

    /// <summary>进程内内存中的初始租约 token（默认 null；每次 GUI 进程首次申请新租约，不持久化到配置文件）。</summary>
    public string? OwnerId { get; set; }

    /// <summary>进程内租约 ownerId 变更时的可选通知回调（仅内存通知，不用于写盘）。</summary>
    public Func<string?, CancellationToken, Task>? OwnerIdChanged { get; init; }
}