using EasyCon.Core.LLM.Agent.Tools;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Net;
using System.Text;
using System.Text.Json;

namespace EasyCon.Core.LLM.Agent.Mcp;

/// <summary>
/// 把 ToolRegistry（IAiTool）导出为 MCP 工具并承载 MCP Server。
/// GUI 用 HTTP 传输（loopback /mcp），CLI 用 stdio 传输——同一套工具，能力完全对等。
/// 危险工具（RequiresConfirmation）在导出时过滤：MCP 调用方无法参与 GUI 的人工确认，fail-closed。
/// </summary>
public static class McpServerHost
{
    /// <summary>
    /// 把注册表中可导出的工具包装为 McpServerTool 列表。
    /// <paramref name="includeDangerous"/> = false 时过滤 RequiresConfirmation 工具（fail-closed 默认）；
    /// 显式开启后才导出（外部 agent 驱动设备/图，需宿主明确授权）。
    /// </summary>
    public static List<McpServerTool> ExportTools(ToolRegistry registry, bool includeDangerous = false)
    {
        var tools = new List<McpServerTool>();
        foreach (var (_, tool) in registry.Snapshot())
        {
            if (tool.RequiresConfirmation && !includeDangerous)
                continue;
            tools.Add(McpServerTool.Create(new AiToolAIFunction(tool)));
        }
        return tools;
    }

    private static McpServerOptions BuildOptions(string name, string version, List<McpServerTool> tools) => new()
    {
        ServerInfo = new Implementation { Name = name, Version = version },
        ToolCollection = [.. tools]
    };

    /// <summary>启动 stdio 传输的 MCP Server 并开始运行（阻塞直到 stdin 关闭）。</summary>
    public static async Task RunStdioAsync(ToolRegistry registry, string name, string version, CancellationToken ct,
        bool includeDangerous = false)
    {
        var options = BuildOptions(name, version, ExportTools(registry, includeDangerous));
        var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync(ct);
    }

    /// <summary>创建同端口 MCP 端点（由宿主的 HttpListener 在 /mcp 上调用 <see cref="McpEndpoint.HandleAsync"/>）。</summary>
    public static McpEndpoint CreateHttpEndpoint(ToolRegistry registry, string name, string version, bool includeDangerous = false)
        => new(name, version, ExportTools(registry, includeDangerous));
}

/// <summary>
/// IAiTool → AIFunction 桥接：schema 用工具自带 JSON Schema 原样透传，
/// 调用结果以纯文本回传（多模态附加内容在外部 agent 场景降级为提示文本）。
/// </summary>
public sealed class AiToolAIFunction : AIFunction
{
    private readonly IAiTool _tool;

    /// <summary>包装一个 IAiTool。</summary>
    public AiToolAIFunction(IAiTool tool) => _tool = tool;

    /// <inheritdoc />
    public override string Name => _tool.Name;

    /// <inheritdoc />
    public override string Description => _tool.Description;

    /// <inheritdoc />
    public override JsonElement JsonSchema =>
        JsonSerializer.SerializeToElement(_tool.Parameters);

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, JsonElement>();
        foreach (var (key, value) in arguments)
        {
            if (value is JsonElement el)
                args[key] = el.Clone();
            else if (value is not null)
                args[key] = JsonSerializer.SerializeToElement(value);
        }

        var result = await _tool.ExecuteAsync(args, cancellationToken);
        var text = result.Status == ToolResultStatus.Success
            ? result.Content
            : $"{result.Content}\n[状态] {result.Status}";
        return result.AttachedMessage is not null
            ? text + "\n[提示] 本工具还产生了图片附加内容，HTTP MCP 通道不支持图片，请改用 GUI 内置 Agent 查看。"
            : text;
    }
}
/// <summary>
/// 同端口 MCP 端点：宿主在自己的 HttpListener 上把 <c>/mcp*</c> 请求交给这里处理
/// （无状态 Streamable HTTP 语义）。
/// 处理完成时负责关闭响应，调用方不要再写响应。
/// </summary>
public sealed class McpEndpoint
{
    private readonly McpServerOptions _options;

    internal McpEndpoint(string name, string version, List<McpServerTool> tools)
    {
        _options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = name, Version = version },
            ToolCollection = [.. tools]
        };
    }

    /// <summary>处理一次 <c>/mcp</c> HTTP 请求（POST/GET/DELETE 等）。</summary>
    public async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            switch (ctx.Request.HttpMethod)
            {
                case "POST":
                    await HandlePostAsync(ctx, ct);
                    break;
                case "GET":
                    await HandleGetAsync(ctx, ct);
                    break;
                case "DELETE":
                    WriteEmpty(ctx, 200);
                    break;
                default:
                    WriteEmpty(ctx, 405);
                    break;
            }
        }
        catch (Exception ex)
        {
            AiLog.Info($"[McpServer] 请求处理失败: {ex.Message}");
            try { WriteEmpty(ctx, 500); } catch { /* 连接已断开 */ }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task HandlePostAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(ct);
        JsonRpcMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<JsonRpcMessage>(body, McpJsonUtilities.DefaultOptions);
        }
        catch (JsonException)
        {
            message = null;
        }
        if (message is null)
        {
            WriteEmpty(ctx, 400);
            return;
        }

        await using var transport = new StreamableHttpServerTransport { Stateless = true };
        var server = McpServer.Create(transport, _options);
        _ = server.RunAsync(CancellationToken.None);

        await using var responseStream = new MemoryStream();
        var hasResponse = await transport.HandlePostRequestAsync(message, responseStream, ct);
        if (hasResponse && responseStream.Length > 0)
        {
            var bytes = responseStream.ToArray();
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        }
        else
        {
            WriteEmpty(ctx, 202);
        }
    }

    private async Task HandleGetAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        ctx.Response.StatusCode = 405;
        ctx.Response.ContentType = "text/plain";
        var bytes = "text/event-stream not supported in stateless mode; use POST"u8.ToArray();
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
    }

    private static void WriteEmpty(HttpListenerContext ctx, int status)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentLength64 = 0;
    }
}