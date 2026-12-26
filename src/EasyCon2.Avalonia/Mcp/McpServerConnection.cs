using EasyCon.Core.LLM.Mcp;

namespace EasyCon2.Avalonia.Mcp;

/// <summary>
/// MCP 服务器连接状态。
/// </summary>
public enum McpConnectionStatus
{
    /// <summary>正在连接（子进程启动中）。</summary>
    Connecting,

    /// <summary>已连接，可调用工具/资源/提示。</summary>
    Connected,

    /// <summary>连接失败（子进程崩溃或初始化超时）。</summary>
    Failed,

    /// <summary>已断开（用户禁用或配置刷新时主动关闭）。</summary>
    Disconnected
}

/// <summary>
/// 单个 MCP 服务器的连接状态持有者。
/// </summary>
public sealed class McpServerConnection : IAsyncDisposable
{
    /// <summary>配置字典中的 key（如 "filesystem"）。</summary>
    public string ServerKey { get; }

    /// <summary>服务器配置。</summary>
    public McpServerConfig Config { get; }

    /// <summary>当前连接状态。</summary>
    public McpConnectionStatus Status { get; set; } = McpConnectionStatus.Connecting;

    /// <summary>连接失败时的错误信息。</summary>
    public string? Error { get; set; }

    /// <summary>服务器提供的工具列表（连接成功后填充）。</summary>
    public IReadOnlyList<McpToolInfo> Tools { get; set; } = [];

    /// <summary>内部会话（连接成功后非空）。</summary>
    internal IMcpSession? Session { get; set; }

    public McpServerConnection(string serverKey, McpServerConfig config)
    {
        ServerKey = serverKey;
        Config = config;
    }

    public Task<McpCallToolResult> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
        => (Session ?? throw new InvalidOperationException($"MCP 服务器 '{ServerKey}' 未连接"))
            .CallToolAsync(toolName, args, ct).AsTask();

    public Task<IReadOnlyList<McpResourceInfo>> ListResourcesAsync(CancellationToken ct)
        => (Session ?? throw new InvalidOperationException($"MCP 服务器 '{ServerKey}' 未连接"))
            .ListResourcesAsync(ct).AsTask();

    public Task<McpReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct)
        => (Session ?? throw new InvalidOperationException($"MCP 服务器 '{ServerKey}' 未连接"))
            .ReadResourceAsync(uri, ct).AsTask();

    public Task<IReadOnlyList<McpPromptInfo>> ListPromptsAsync(CancellationToken ct)
        => (Session ?? throw new InvalidOperationException($"MCP 服务器 '{ServerKey}' 未连接"))
            .ListPromptsAsync(ct).AsTask();

    public Task<McpGetPromptResult> GetPromptAsync(string promptName, IReadOnlyDictionary<string, object?>? args, CancellationToken ct)
        => (Session ?? throw new InvalidOperationException($"MCP 服务器 '{ServerKey}' 未连接"))
            .GetPromptAsync(promptName, args, ct).AsTask();

    public async ValueTask DisposeAsync()
    {
        if (Session is not null)
        {
            await Session.DisposeAsync();
            Session = null;
        }
        Status = McpConnectionStatus.Disconnected;
    }
}