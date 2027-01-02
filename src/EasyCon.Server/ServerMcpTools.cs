#nullable enable

using EasyCon.Core.Capabilities;
using EasyCon.Core.LLM.Agent.Tools;
using EasyCon.Core.LLM.Tools;
using EasyCon.Core.Maa;
using EasyCon.Core.Media;
using EasyCon.Core.Scripting;
using EasyCon.Protocol;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>服务端 MCP 工具集：同端口 <c>/mcp</c> 暴露 control/观测/运行能力，不涉及编辑器缓冲区。</summary>
public static class ServerMcp
{
    public static ToolRegistry BuildRegistry(ServerRuntime runtime)
    {
        ToolRegistry registry = new();
        ServerToolPorts ports = new(runtime);
        registry.Register(new ServerRunScriptTool(runtime));
        registry.Register(new StopScriptTool(new ServerScriptRunPort(runtime)));
        registry.Register(new GetDeviceStatusTool(ports));
        registry.Register(new GetLogsTool(ports));
        registry.Register(new GetFrameTool(() => ports.GetCaptureSource(), ModelFrameEncoding.EncodeForModel));
        Func<ICaptureSource?> capture = () => ports.GetCaptureSource();
        Func<IOcrService?> ocr = () => runtime.Recognition.GetOcr();
        AtomicRuntimeTools.RegisterAll(
            registry, padProvider: () => null, captureProvider: capture, ocrProvider: ocr,
            encodeForModel: ModelFrameEncoding.EncodeForModel);
        registry.Register(new EvalEcsTool(
            captureProvider: capture,
            ocrProvider: ocr,
            executor: EvalEcsRuntime.ExecuteAsync));
        return registry;
    }
}

/// <summary>服务端工具端口：状态与日志从运行时快照/日志缓冲读取；视觉能力来自当前采集帧。</summary>
internal sealed class ServerToolPorts(ServerRuntime runtime) : IObservabilityPort
{
    private string? ActiveOwnerId =>
        runtime.Scripts.Snapshot is { State: "running", OwnerId: { Length: > 0 } runOwner }
            ? runOwner
            : runtime.ActiveLeases().FirstOrDefault(l => l.HeldDevices is { Count: > 0 })?.OwnerId
              ?? runtime.ActiveLeases().FirstOrDefault()?.OwnerId;

    public DeviceStatusInfo GetDeviceStatus()
    {
        ServerSnapshotDto? snapshot = ActiveOwnerId is { } owner ? runtime.Snapshot(owner) : null;
        return new DeviceStatusInfo(
            snapshot?.Mcu.Connected ?? false,
            snapshot?.Capture.Connected ?? false,
            snapshot?.Pad.Connected ?? false,
            runtime.Scripts.Snapshot.State == "running");
    }

    public string GetRecentLogs(int maxLines) => runtime.Log.GetRecentText(maxLines);

    public ICaptureSource? GetCaptureSource() =>
        ActiveOwnerId is { } owner && runtime.TryGetOwnerCaptureSession(owner, out CaptureSession? session) && session.State().Connected
            ? new FrameHubCaptureSource(session.Frames)
            : null;
}

/// <summary>旧工具集的运行端口适配（仅 stop_script 使用；run_script 由 <see cref="ServerRunScriptTool"/> 带参数提供）。</summary>
internal sealed class ServerScriptRunPort(ServerRuntime runtime) : IScriptRunPort
{
    public bool IsScriptRunning => runtime.Scripts.Snapshot.State == "running";

    public Task<bool> RunScriptAsync() => throw new InvalidOperationException("请使用 run_script 工具（需要 projectPath/scriptPath/content 参数）。");

    public void StopScript() => runtime.StopRun();
}

/// <summary>服务端 run_script：按项目路径/脚本路径或未保存脚本内容启动一次运行。</summary>
internal sealed class ServerRunScriptTool(ServerRuntime runtime) : IAiTool
{
    public string Name => "run_script";

    public string Description =>
        "启动一次脚本运行。sourceKind=file 时传 projectPath（项目根目录）加 scriptPath/entryName；" +
        "sourceKind=content 时传未保存脚本 content（可选 projectPath/entryName）。" +
        "脚本在后台运行，不会阻塞对话；启动结果与编译/连接信息请用 get_logs 跟进。";

    public bool RequiresConfirmation => true;

    public JsonSchema Parameters => JsonSchema.FromRaw(JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "sourceKind": { "type": "string", "enum": ["file", "content"], "description": "file=运行脚本文件；content=运行未保存的脚本文本" },
            "projectPath": { "type": "string", "description": "项目根目录（启示标签/模块根目录）；file 时脚本相对此目录" },
            "scriptPath": { "type": "string", "description": "file 时的脚本路径（相对 projectPath 或绝对路径）" },
            "entryName": { "type": "string", "description": "脚本文件名（content 时默认 unsaved.ecs）" },
            "content": { "type": "string", "description": "content 时的完整脚本文本" },
            "args": { "type": "array", "items": { "type": "string" }, "description": "传给脚本的参数" }
          },
          "required": ["sourceKind"]
        }
        """).RootElement.Clone());

    public Task<ToolResult> ExecuteAsync(Dictionary<string, JsonElement> args, CancellationToken ct = default)
    {
        string? sourceKind = GetString(args, "sourceKind");
        string? projectPath = GetString(args, "projectPath");
        string? scriptPath = GetString(args, "scriptPath");
        string? entryName = GetString(args, "entryName");
        string? content = GetString(args, "content");
        string[]? scriptArgs = GetStringArray(args, "args");
        ScriptRunRequestDto request = new(sourceKind, projectPath, scriptPath, entryName, content, scriptArgs);
        try
        {
            RunAcceptedDto accepted = runtime.StartRun(request);
            return Task.FromResult(ToolResult.Ok($"脚本已启动运行（runId={accepted.RunId}）。连接/编译等运行期信息请用 get_logs 跟进。"));
        }
        catch (ApiException ex)
        {
            if (ex.ErrorCode == ApiErrorCodes.RunBusy)
                return Task.FromResult(ToolResult.Retryable("脚本已在运行中。", "请先调用 stop_script 停止当前脚本，再重新运行。"));
            return Task.FromResult(ToolResult.Error(ex.Message));
        }
    }

    private static string? GetString(Dictionary<string, JsonElement> args, string name)
    {
        if (!args.TryGetValue(name, out JsonElement value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string[]? GetStringArray(Dictionary<string, JsonElement> args, string name)
    {
        if (!args.TryGetValue(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array) return null;
        return [.. value.EnumerateArray().Select(item => item.GetString() ?? "")];
    }
}