#nullable enable

using EasyCon.Capture;
using EasyCon.Capture.Audio;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Core.Maa;
using EasyCon.Core.Notifications;
using EasyCon.Core.Scripting;
using EasyCon.Protocol;
using EasyCon.Python;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>
/// 服务端组合根：唯一持有 <see cref="MaaHostSession"/>（输入/采集共享宿主）、脚本运行服务与事件总线。
/// 所有会话（MCU/采集/手柄/脚本）的变化都汇总为 <see cref="ServerSnapshotDto"/> 并经 SSE 广播。
/// </summary>
public sealed class ServerRuntime : IAsyncDisposable
{
    private const int MaxRunRecords = 64;
    private readonly MaaHostSession _host;
    private readonly IAudioCaptureSource? _audio;
    private readonly FrameHubCaptureSource _frameSource;
    private readonly string _optionsPath;
    private readonly object _optionsGate = new();
    private readonly object _runsGate = new();
    private readonly List<RunRecordDto> _runRecords = [];
    private readonly Dictionary<string, RunMeta> _runMeta = new();

    public ServerInfoDto Info { get; }
    public ServerLogService Log { get; }
    public EventHub Events { get; }
    public McuSession Mcu { get; }
    public CaptureSession Capture { get; }
    public PadSessionManager Pad { get; }
    public RecognitionService Recognition { get; }
    public ScriptRunService Scripts { get; }
    public ServerAlertService Alerts { get; }
    public ICaptureSource FrameSource => _frameSource;

    private sealed record RunMeta(string Name, string? Source, string SourceKind, DateTimeOffset StartedAt);

    public ServerRuntime(string? ocrProfilePath = null, string? optionsPath = null, string? alertConfigPath = null,
        HttpClient? alertHttp = null, string? pythonDllPath = null)
    {
        string version = typeof(ServerRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        Info = new ServerInfoDto(Guid.NewGuid().ToString("N"), version, 1, DateTimeOffset.UtcNow);
        Log = new ServerLogService();
        _optionsPath = optionsPath ?? AppPaths.ServerOptionsConfig;
        PersistedOptions? persisted = LoadOptions();
        string? storedOcrProfile = persisted?.OcrProfile;
        _host = new MaaHostSession();
        _frameSource = new FrameHubCaptureSource(_host.Frames);
        Mcu = new McuSession(_host.Controller, Log);
        Capture = new CaptureSession(_host.Frames, Log);
        Pad = new PadSessionManager(_host.Controller, Log, Mcu.Commands);
        Alerts = new ServerAlertService(Log, imageProvider: CaptureAlertImage, configPath: alertConfigPath,
            http: alertHttp);
        Recognition = new RecognitionService(_host.Frames, () => Scripts.OcrProfilePath);
        _audio = CreateAudio();
        Scripts = new ScriptRunService(_host.Controller, _host.Frames, Log, Alerts, _audio, AutoConnectCore,
            LegacyCompatibilityProfile.LegacyGui,
            ocrProfilePath: ocrProfilePath ?? storedOcrProfile,
            isMockMcu: () => Mcu.IsMockConnected, reserveInput: Mcu.ReserveScriptInput);
        if (!string.IsNullOrWhiteSpace(pythonDllPath))
            Scripts.PythonOptions = new PythonSessionOptions { PythonDllPath = pythonDllPath };
        Events = new EventHub(Log, () => Scripts.Snapshot.RunId);

        Mcu.Changed += PublishSnapshot;
        Capture.Changed += PublishSnapshot;
        Pad.Changed += PublishSnapshot;
        Scripts.StateChanged += OnScriptChanged;
        Alerts.AlertDispatched += OnAlertDispatched;
    }

    private void OnAlertDispatched(AlertEventDto alert) => Events.PublishAlert(alert);

    private byte[]? CaptureAlertImage()
    {
        using FrameLease? lease = _host.Frames.AcquireLatest();
        return NotificationImage.FromFrame(lease?.Mat);
    }

    public ServerSnapshotDto Snapshot() => new(
        Info,
        Mcu.State(),
        Capture.State(),
        Pad.State(),
        ScriptState(),
        Options());

    public ServerOptionsDto Options() => new(Scripts.OcrProfilePath);

    public ServerOptionsDto PatchOptions(OptionsPatch patch)
    {
        lock (_optionsGate)
        {
            if (patch.OcrProfile != null)
                Scripts.OcrProfilePath = string.IsNullOrWhiteSpace(patch.OcrProfile) ? null : patch.OcrProfile;
            SaveOptions();
        }
        PublishSnapshot();
        return Options();
    }

    private sealed record PersistedOptions(string? OcrProfile);

    private static readonly JsonSerializerOptions _optionsJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private PersistedOptions? LoadOptions()
    {
        try
        {
            if (!File.Exists(_optionsPath)) return null;
            string json = File.ReadAllText(_optionsPath);
            PersistedOptions? value = JsonSerializer.Deserialize<PersistedOptions>(json, _optionsJson);
            if (value?.OcrProfile is { Length: 0 })
                return value with { OcrProfile = null };
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.AddLog($"[Server] 读取服务端选项失败: {ex.Message}", "Red");
            return null;
        }
    }

    private void SaveOptions()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_optionsPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            PersistedOptions value = new(Scripts.OcrProfilePath);
            string json = JsonSerializer.Serialize(value, _optionsJson);
            string temp = _optionsPath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _optionsPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.AddLog($"[Server] 保存服务端选项失败: {ex.Message}", "Red");
        }
    }

    public void PublishSnapshot() => Events.PublishSnapshot(Snapshot());

    public RunAcceptedDto StartRun(ScriptRunRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.SourceKind))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "sourceKind 不能为空（file 或 content）");
        string normalized = request.SourceKind.Trim().ToLowerInvariant();
        if (normalized is not ("file" or "content"))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的 sourceKind: {request.SourceKind}（应为 file 或 content）");

        ScriptRunRequest parsed;
        RunMeta meta;
        if (normalized == "file")
        {
            parsed = ParseFileRun(request);
            meta = new RunMeta(Path.GetFileName(parsed.FilePath ?? ""), parsed.FilePath, "file", DateTimeOffset.UtcNow);
        }
        else
        {
            parsed = ParseContentRun(request);
            meta = new RunMeta(parsed.DisplayName ?? "unsaved.ecs", parsed.EntryName ?? "unsaved.ecs", "content", DateTimeOffset.UtcNow);
        }
        ScriptStartResult result;
        try
        {
            result = Scripts.Start(parsed);
        }
        catch (ArgumentException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"脚本文件不存在: {ex.FileName}");
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
        }
        catch (IOException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"读取脚本失败: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"读取脚本失败: {ex.Message}");
        }
        if (!result.Started)
        {
            if (result.BusyRunId != null)
            {
                Dictionary<string, object?> details = new() { ["runId"] = result.BusyRunId };
                throw new ApiException(409, ApiErrorCodes.RunBusy, result.Message ?? "已有脚本正在运行", details);
            }
            throw new ApiException(422, ApiErrorCodes.InvalidRequest, result.Message ?? "无法启动脚本运行");
        }

        string runId = result.RunId!;
        lock (_runsGate)
        {
            _runMeta[runId] = meta;
            UpsertRunLocked(new RunRecordDto(runId, meta.Name, meta.Source, meta.SourceKind, "running",
                null, null, 0, "NotRequired", null, meta.StartedAt, null));
        }
        PublishRunFromMeta(runId);
        return new RunAcceptedDto(runId, "running");
    }

    private static ScriptRunRequest ParseFileRun(ScriptRunRequestDto request)
    {
        if (request.Content != null)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "file 运行不能同时提供 content");
        string entry = string.IsNullOrWhiteSpace(request.ScriptPath) ? request.EntryName ?? "" : request.ScriptPath;
        if (string.IsNullOrWhiteSpace(entry))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "file 运行需要 scriptPath 或 entryName");
        string? projectPath = string.IsNullOrWhiteSpace(request.ProjectPath) ? null : Path.GetFullPath(request.ProjectPath);
        if (projectPath != null && !Directory.Exists(projectPath))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"项目目录不存在: {projectPath}");
        if (projectPath == null && !Path.IsPathRooted(entry))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "未提供 projectPath 时 scriptPath 必须是绝对路径");
        string full = projectPath != null && !Path.IsPathRooted(entry) ? Path.Combine(projectPath, entry) : entry;
        string source = Path.GetFullPath(full);
        return new ScriptRunRequest(source, null, request.EntryName, projectPath, request.Args, DisplayName: Path.GetFileName(source));
    }

    private static ScriptRunRequest ParseContentRun(ScriptRunRequestDto request)
    {
        if (request.Content == null)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "content 运行需要 content 文本");
        if (!string.IsNullOrWhiteSpace(request.ScriptPath))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "content 运行不能同时提供 scriptPath");
        string? projectPath = null;
        if (!string.IsNullOrWhiteSpace(request.ProjectPath))
        {
            projectPath = Path.GetFullPath(request.ProjectPath);
            if (!Directory.Exists(projectPath))
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"项目目录不存在: {projectPath}");
        }
        string entry = string.IsNullOrWhiteSpace(request.EntryName) ? "unsaved.ecs" : request.EntryName;
        return new ScriptRunRequest(null, request.Content, entry, projectPath, request.Args, DisplayName: entry);
    }

    private ScriptStateDto ScriptState()
    {
        ScriptRunStateSnapshot s = Scripts.Snapshot;
        ScriptLastResultDto? last = s.LastResult is { } r
            ? new ScriptLastResultDto(r.RunId, r.Outcome, r.ErrorCode, r.ElapsedMs, r.Cleanup, r.DiagnosticPath)
            : null;
        return new ScriptStateDto(s.State, s.RunId, s.Name, s.StartedAt, s.StopRequested, last);
    }

    private void OnScriptChanged()
    {
        ScriptRunStateSnapshot snapshot = Scripts.Snapshot;
        Events.PublishSnapshot(Snapshot());
        if (snapshot.RunId != null)
        {
            RunMeta? meta;
            lock (_runsGate) meta = _runMeta.GetValueOrDefault(snapshot.RunId);
            if (meta != null)
                PublishRunFromMeta(snapshot.RunId);
            return;
        }
        if (snapshot.LastResult is not { } last)
            return;
        RunMeta? finished;
        lock (_runsGate) finished = _runMeta.GetValueOrDefault(last.RunId);
        RunRecordDto record = new(
            last.RunId,
            finished?.Name ?? "",
            finished?.Source,
            finished?.SourceKind ?? "file",
            last.Outcome,
            last.ErrorCode,
            null,
            last.ElapsedMs,
            last.Cleanup,
            last.DiagnosticPath,
            finished?.StartedAt ?? DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        lock (_runsGate) UpsertRunLocked(record);
        Events.PublishRun(record);
    }

    private void PublishRunFromMeta(string runId)
    {
        RunRecordDto record;
        lock (_runsGate)
        {
            if (!_runMeta.TryGetValue(runId, out RunMeta? meta)) return;
            record = new RunRecordDto(runId, meta.Name, meta.Source, meta.SourceKind, "running",
                null, null, 0, "NotRequired", null, meta.StartedAt, null);
            UpsertRunLocked(record);
        }
        Events.PublishRun(record);
    }

    private void UpsertRunLocked(RunRecordDto record)
    {
        for (int i = 0; i < _runRecords.Count; i++)
        {
            if (_runRecords[i].RunId != record.RunId) continue;
            _runRecords[i] = record;
            return;
        }
        _runRecords.Add(record);
        if (_runRecords.Count > MaxRunRecords)
            _runRecords.RemoveRange(0, _runRecords.Count - MaxRunRecords);
    }

    public RunListDto GetRuns()
    {
        lock (_runsGate)
            return new RunListDto([.. _runRecords]);
    }

    public RunRecordDto? GetCurrentRun()
    {
        lock (_runsGate)
        {
            string? runId = Scripts.Snapshot.RunId;
            if (runId == null) return null;
            return _runRecords.LastOrDefault(r => r.RunId == runId && r.Status == "running")
                ?? new RunRecordDto(runId, Scripts.Snapshot.Name, null, "file", "running", null, null, 0,
                    "NotRequired", null, Scripts.Snapshot.StartedAt ?? DateTimeOffset.UtcNow, null);
        }
    }

    public bool StopRun(string? runId = null) => Scripts.Stop(runId);

    private string? AutoConnectCore(CancellationToken token)
    {
        try { return Mcu.AutoConnectReserved(token); }
        catch (ApiException ex) when (ex.ErrorCode == ApiErrorCodes.DeviceBusy)
        {
            throw new ControllerOperationException("Busy", ex.Message);
        }
        finally { PublishSnapshot(); }
    }

    private static IAudioCaptureSource? CreateAudio()
    {
        try
        {
            return new WasapiAudioCapture();
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Scripts.Stop();
            await Scripts.WaitForIdleAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { }
        try { Capture.Disconnect(); } catch { }
        Pad.Dispose();
        await Mcu.DisposeAsync().ConfigureAwait(false);
        Capture.Dispose();
        if (_audio != null)
        {
            try { await _audio.DisconnectAsync().ConfigureAwait(false); } catch { }
            _audio.Dispose();
        }
        Recognition.Dispose();
        Alerts.AlertDispatched -= OnAlertDispatched;
        Alerts.Dispose();
        Events.Dispose();
        Log.Dispose();
        _host.Dispose();
    }
}