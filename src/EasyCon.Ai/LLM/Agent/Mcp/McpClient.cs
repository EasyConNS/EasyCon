using EasyCon.Core.LLM.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace EasyCon.Core.LLM.Mcp;

/// <summary>MCP 客户端会话抽象：只暴露纯模型，隔离 ModelContextProtocol SDK 类型。</summary>
public interface IMcpSession : IAsyncDisposable
{
    /// <summary>列出服务器提供的所有工具。</summary>
    ValueTask<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct);

    /// <summary>调用指定工具并返回结果。</summary>
    ValueTask<McpCallToolResult> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?> args, CancellationToken ct);

    /// <summary>列出服务器提供的所有资源。</summary>
    ValueTask<IReadOnlyList<McpResourceInfo>> ListResourcesAsync(CancellationToken ct);

    /// <summary>读取指定 URI 的资源。</summary>
    ValueTask<McpReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct);

    /// <summary>列出服务器提供的所有提示模板。</summary>
    ValueTask<IReadOnlyList<McpPromptInfo>> ListPromptsAsync(CancellationToken ct);

    /// <summary>获取指定提示模板（可带参数）。</summary>
    ValueTask<McpGetPromptResult> GetPromptAsync(string promptName, IReadOnlyDictionary<string, object?>? args, CancellationToken ct);
}

/// <summary>
/// MCP 会话工厂，生产实现使用 SDK 的 <c>McpClient.CreateAsync</c>；
/// 测试实现可返回预设的 <see cref="IMcpSession"/>。
/// </summary>
public interface IMcpSessionFactory
{
    Task<IMcpSession> CreateAsync(
        McpTransport transport,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct);
}

public sealed record McpToolInfo(string Name, string Description, JsonElement InputSchema);

public sealed record McpResourceInfo(string Uri, string Name, string? Description, string? MimeType);

public sealed record McpPromptArgumentInfo(string Name, string? Description, bool Required);

public sealed record McpPromptInfo(string Name, string? Description, IReadOnlyList<McpPromptArgumentInfo> Arguments);

public sealed record McpContentBlock(string Type, string? Text = null, byte[]? Data = null, string? MimeType = null);

public sealed record McpCallToolResult(bool IsError, IReadOnlyList<McpContentBlock> Content);

public sealed record McpResourceContent(string? Text = null, byte[]? Blob = null, string? MimeType = null);

public sealed record McpReadResourceResult(IReadOnlyList<McpResourceContent> Contents);

public sealed record McpPromptMessageInfo(string Role, string? Text, string? ContentType);

public sealed record McpGetPromptResult(string? Description, IReadOnlyList<McpPromptMessageInfo> Messages);

/// <summary>生产环境的 MCP 会话工厂，使用 SDK 的 McpClient.CreateAsync。</summary>
public sealed class McpSessionFactory : IMcpSessionFactory
{
    public async Task<IMcpSession> CreateAsync(
        McpTransport transport,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        if (transport != McpTransport.Stdio)
            throw new NotSupportedException($"暂不支持传输类型: {transport}");

        var customTransport = new CustomStdioClientTransport(command, args.ToList(), env.ToDictionary(kv => kv.Key, kv => kv.Value));
        try
        {
            var client = await McpClient.CreateAsync(customTransport, cancellationToken: ct);
            return new McpSessionWrapper(client);
        }
        catch
        {
            // 握手失败时 ConnectAsync 已经启动了子进程；不释放它就成了孤儿进程
            await customTransport.DisposeLastTransportAsync();
            throw;
        }
    }
}

/// <summary>将 SDK 的 McpClient 包装为纯 DTO 的 IMcpSession。</summary>
internal sealed class McpSessionWrapper(McpClient client) : IMcpSession
{
    public async ValueTask<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct)
    {
        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
        return tools
            .Select(t => new McpToolInfo(t.Name, t.Description, t.ProtocolTool.InputSchema))
            .ToList();
    }

    public async ValueTask<McpCallToolResult> CallToolAsync(string toolName, IReadOnlyDictionary<string, object?> args, CancellationToken ct)
    {
        CallToolResult result = await client.CallToolAsync(toolName, args, cancellationToken: ct).ConfigureAwait(false);
        return new McpCallToolResult(
            result.IsError == true,
            result.Content.Select(MapContent).ToList());
    }

    public async ValueTask<IReadOnlyList<McpResourceInfo>> ListResourcesAsync(CancellationToken ct)
    {
        IList<McpClientResource> resources = await client.ListResourcesAsync(cancellationToken: ct).ConfigureAwait(false);
        return resources
            .Select(r => new McpResourceInfo(r.Uri, r.Name, r.Description, r.MimeType))
            .ToList();
    }

    public async ValueTask<McpReadResourceResult> ReadResourceAsync(string uri, CancellationToken ct)
    {
        ReadResourceResult result = await client.ReadResourceAsync(uri, cancellationToken: ct).ConfigureAwait(false);
        var contents = new List<McpResourceContent>();
        foreach (ResourceContents content in result.Contents)
        {
            if (content is TextResourceContents textContent)
                contents.Add(new McpResourceContent(Text: textContent.Text ?? "", MimeType: textContent.MimeType));
            else if (content is BlobResourceContents blobContent)
                contents.Add(new McpResourceContent(Blob: blobContent.Blob.ToArray(), MimeType: blobContent.MimeType));
        }
        return new McpReadResourceResult(contents);
    }

    public async ValueTask<IReadOnlyList<McpPromptInfo>> ListPromptsAsync(CancellationToken ct)
    {
        IList<McpClientPrompt> prompts = await client.ListPromptsAsync(cancellationToken: ct).ConfigureAwait(false);
        return prompts
            .Select(p => new McpPromptInfo(
                p.Name,
                p.Description,
                (p.ProtocolPrompt?.Arguments ?? [])
                    .Select(a => new McpPromptArgumentInfo(a.Name, a.Description, a.Required ?? false))
                    .ToList()))
            .ToList();
    }

    public async ValueTask<McpGetPromptResult> GetPromptAsync(string promptName, IReadOnlyDictionary<string, object?>? args, CancellationToken ct)
    {
        GetPromptResult result = await client.GetPromptAsync(promptName, args, cancellationToken: ct).ConfigureAwait(false);
        var messages = new List<McpPromptMessageInfo>();
        if (result.Messages is not null)
        {
            foreach (PromptMessage msg in result.Messages)
            {
                string role = msg.Role.ToString().ToLowerInvariant();
                string? text = msg.Content is TextContentBlock tcb ? tcb.Text : null;
                messages.Add(new McpPromptMessageInfo(role, text, msg.Content?.GetType().Name ?? "unknown"));
            }
        }
        return new McpGetPromptResult(result.Description, messages);
    }

    private static McpContentBlock MapContent(ContentBlock content) => content switch
    {
        TextContentBlock text => new McpContentBlock("text", Text: text.Text),
        ImageContentBlock image => new McpContentBlock("image", Data: image.Data.ToArray(), MimeType: image.MimeType),
        _ => new McpContentBlock(content.Type ?? "unknown")
    };

    public async ValueTask DisposeAsync()
    {
        await client.DisposeAsync();
    }
}