#nullable enable
using EasyCon.Client;
using EasyCon.Core.Services;
using EasyCon.Protocol;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 前台 UI 的脚本服务：编辑器里的编译/格式化/ECX 导出仍在 UI 进程完成（<see cref="ScriptService"/>）；
/// 运行/停止交给后台 server，运行状态来自 server 快照。
/// </summary>
public sealed class RemoteScriptService : IScriptService, IDisposable
{
    private readonly IServerClient _server;
    private readonly ILogService _log;
    private readonly ScriptService _compileService;
    private bool _running;
    private volatile string? _acceptedRunId;

    public RemoteScriptService(IServerClient server, ILogService logService)
    {
        _server = server;
        _log = logService;
        _compileService = new ScriptService(logService);
        _server.SnapshotChanged += OnSnapshot;
        if (_server.Snapshot is { } snapshot)
            ApplySnapshot(snapshot);
    }

    public bool IsRunning => _running;
    public bool HasKeyAction => _compileService.HasKeyAction;

    public event Action<bool> IsRunningChanged;

    public Task<bool> CompileAsync(string scriptText, string? fileName) =>
        IsPythonScriptPath(fileName) ? Task.FromResult(true) : _compileService.CompileAsync(scriptText, fileName);

    private static bool IsPythonScriptPath(string? path) =>
        path is not null && path.EndsWith(".py", StringComparison.OrdinalIgnoreCase);

    public string GetFormattedCode() => _compileService.GetFormattedCode();

    public Task<byte[]> BuildAsync(bool stripDebug) => _compileService.BuildAsync(stripDebug);

    public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug) =>
        _compileService.CompileAndBuildAsync(scriptText, fileName, stripDebug);

    public Task<ExportFormatProbe> ProbeFormatsAsync(string scriptText, string? fileName) =>
        _compileService.ProbeFormatsAsync(scriptText, fileName);

    public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, EcxFormat format) =>
        _compileService.CompileAndBuildAsync(scriptText, fileName, format);

    public void Run(string scriptPath, string[]? args = null)
    {
        string fullPath = Path.GetFullPath(scriptPath);
        ScriptRunRequestDto request = new(
            SourceKind: "file",
            ProjectPath: Path.GetDirectoryName(fullPath),
            ScriptPath: fullPath,
            EntryName: Path.GetFileName(fullPath),
            Content: null,
            Args: args);
        Start(request);
    }

    public void RunFromContent(string content, string[]? args = null, string? fileName = null)
    {
        string? projectPath = null;
        string entryName = "unsaved.ecs";
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string fullPath = Path.GetFullPath(fileName);
            projectPath = Path.GetDirectoryName(fullPath);
            entryName = Path.GetFileName(fullPath);
        }
        ScriptRunRequestDto request = new(
            SourceKind: "content",
            ProjectPath: projectPath,
            ScriptPath: null,
            EntryName: entryName,
            Content: content,
            Args: args);
        Start(request);
    }

    private void Start(ScriptRunRequestDto request)
    {
        try
        {
            RunAcceptedDto accepted = _server.Scripts.StartAsync(request).GetAwaiter().GetResult();
            _acceptedRunId = accepted.RunId;
            if (_server.Snapshot?.Script.LastResult?.RunId != accepted.RunId)
                SetRunning(true);
            else
                _acceptedRunId = null;
        }
        catch (ServerApiException ex) when (ex.Code == "run-busy")
        {
            _log.AddLog("脚本已在运行中，忽略本次启动请求");
        }
        catch (Exception ex)
        {
            _log.AddLog($"启动脚本失败: {ex.Message}");
        }
    }

    public void Stop()
    {
        // 接受请求的 HTTP 响应可能先于首个 running 快照到达。
        string? runId = _acceptedRunId ?? _server.Snapshot?.Script.RunId;
        if (string.IsNullOrEmpty(runId))
        {
            _log.AddLog("没有正在运行的脚本");
            return;
        }
        try { _server.Scripts.StopAsync(runId).GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.AddLog($"停止脚本失败: {ex.Message}"); }
    }

    public ScriptRequirements GetRequirements()
    {
        ServerSnapshotDto? snapshot = _server.Snapshot;
        return _compileService.GetRequirements(
            snapshot?.Mcu.Connected ?? false,
            snapshot?.Capture.Connected ?? false);
    }

    private void SetRunning(bool running)
    {
        if (_running == running) return;
        _running = running;
        IsRunningChanged?.Invoke(running);
    }

    private void OnSnapshot(ServerSnapshotDto snapshot)
    {
        ApplySnapshot(snapshot);
    }

    private void ApplySnapshot(ServerSnapshotDto snapshot)
    {
        if (snapshot.Script.LastResult?.RunId == _acceptedRunId || snapshot.Script.RunId == _acceptedRunId)
            _acceptedRunId = null;
        SetRunning(snapshot.Script.State == "running");
    }

    public void Dispose()
    {
        _server.SnapshotChanged -= OnSnapshot;
    }
}