#nullable enable
using EasyCon.Capture;
using EasyCon.Capture.Audio;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Core.Hosting;
using EasyCon.Core.Maa;
using EasyCon.Core.Script;
using EasyCon.Core.Services;
using EasyCon.Python;
using EasyCon.Script;
using EasyCon.Script.Text;
using EasyScript;
using System.Collections.Immutable;

namespace EasyCon.Core.Scripting;

/// <summary>一次脚本运行请求。FilePath 与 Content 二选一；ProjectPath 是标签/缓存根（脚本目录或未保存脚本所属项目）。</summary>
public sealed record ScriptRunRequest(string? FilePath, string? Content, string? EntryName, string? ProjectPath, string[]? Args, string? DisplayName = null);

/// <summary>运行结束后的结果摘要（与 HostRunResult 对齐，另含编译/需求失败等早期结束）。</summary>
public sealed record ScriptRunResultInfo(string RunId, string Outcome, string? ErrorCode, long ElapsedMs, string Cleanup, string? DiagnosticPath);

/// <summary>脚本运行状态快照；Idle 时 RunId 为空，lastResult 保留上一次结果。</summary>
public sealed record ScriptRunStateSnapshot(string State, string? RunId, string? Name, DateTimeOffset? StartedAt, bool StopRequested, ScriptRunResultInfo? LastResult, string? OwnerId = null);

public sealed record ScriptStartResult(bool Started, string? RunId, string? BusyRunId, string? ErrorCode, string? Message);

/// <summary>
/// 可复用的脚本运行控制端口（run-control port）：server、MCP 等宿主共用同一执行流程。
/// 单运行、同一时刻一个运行；日志经 <see cref="ILogService"/> 输出。
/// </summary>
public sealed class ScriptRunService
{
    private readonly IControllerSession _controller;
    private readonly FrameHub _frames;
    private readonly ILogService _log;
    private readonly IAlertService? _alert;
    private readonly IAudioCaptureSource? _audio;
    private readonly Func<CancellationToken, string?> _autoConnectMcu;
    private readonly Func<IDisposable>? _reserveInput;
    private readonly Func<bool>? _isMockMcu;
    private readonly Func<string?, FrameHub?>? _frameHubForOwner;
    private readonly Func<string?, bool>? _isMcuConnectedForOwner;
    private readonly Func<string?, bool>? _isMockMcuForOwner;
    private readonly Func<string?, CancellationToken, string?>? _autoConnectMcuForOwner;
    private readonly Func<string?, IControllerSession?>? _controllerForOwner;
    private readonly Func<string?, IDisposable?>? _reserveInputForOwner;
    private readonly LegacyCompatibilityProfile _compatibility;
    private readonly IScriptEngine _engine = new EasyScriptEngine();
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private string? _runId;
    private string? _runOwnerId;
    private string? _runName;
    private DateTimeOffset? _startedAt;
    private bool _stopRequested;
    private ScriptRunResultInfo? _lastResult;

    /// <summary>运行状态或结果变化（在任意线程触发；订阅方自行封送）。</summary>
    public event Action? StateChanged;

    public ScriptRunService(IControllerSession controller, FrameHub frames, ILogService log,
        IAlertService? alert, IAudioCaptureSource? audio, Func<CancellationToken, string?> autoConnectMcu,
        LegacyCompatibilityProfile compatibility = LegacyCompatibilityProfile.LegacyGui,
        string? ocrProfilePath = null, Func<bool>? isMockMcu = null, Func<IDisposable>? reserveInput = null,
        Func<string?, FrameHub?>? frameHubForOwner = null, Func<string?, bool>? isMcuConnectedForOwner = null,
        Func<string?, bool>? isMockMcuForOwner = null, Func<string?, CancellationToken, string?>? autoConnectMcuForOwner = null,
        Func<string?, IControllerSession?>? controllerForOwner = null, Func<string?, IDisposable?>? reserveInputForOwner = null)
    {
        _controller = controller;
        _frames = frames;
        _log = log;
        _alert = alert;
        _audio = audio;
        _autoConnectMcu = autoConnectMcu;
        _reserveInput = reserveInput;
        _isMockMcu = isMockMcu;
        _frameHubForOwner = frameHubForOwner;
        _isMcuConnectedForOwner = isMcuConnectedForOwner;
        _isMockMcuForOwner = isMockMcuForOwner;
        _autoConnectMcuForOwner = autoConnectMcuForOwner;
        _controllerForOwner = controllerForOwner;
        _reserveInputForOwner = reserveInputForOwner;
        _compatibility = compatibility;
        OcrProfilePath = ocrProfilePath;
    }

    /// <summary>Maa OCR 参数映射 JSON；为空则用默认 OCR 引擎（Tesseract）。</summary>
    public string? OcrProfilePath { get; set; }

    /// <summary>Python 脚本运行选项（仅影响 <c>.py</c> 脚本；默认 DrainTimers=true、autoexec 关闭）。</summary>
    public PythonSessionOptions? PythonOptions { get; set; }

    public static bool IsPythonScript(string? path)
        => path is not null && path.EndsWith(".py", StringComparison.OrdinalIgnoreCase);

    public ScriptRunStateSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new ScriptRunStateSnapshot(_runId == null ? "idle" : "running", _runId, _runName, _startedAt,
                    _stopRequested, _lastResult, _runOwnerId);
        }
    }

    /// <summary>启动一次运行；文件在接收请求时读取。异常（文件不存在/内容互斥）向上抛出由 API 映射。</summary>
    public ScriptStartResult Start(ScriptRunRequest request, string? ownerId = null)
    {
        string? scriptDir = null;
        string? logicalPath = null;
        string? labelRoot = null;
        string? content;
        string? sourcePath;

        if (request.FilePath != null)
        {
            string fullPath = Path.IsPathRooted(request.FilePath) || request.ProjectPath == null
                ? Path.GetFullPath(request.FilePath)
                : Path.GetFullPath(Path.Combine(request.ProjectPath, request.FilePath));
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("脚本文件不存在", fullPath);
            content = File.ReadAllText(fullPath);
            sourcePath = fullPath;
            logicalPath = fullPath;
            scriptDir = Path.GetDirectoryName(fullPath);
            labelRoot = scriptDir;
        }
        else if (request.Content != null)
        {
            content = request.Content;
            sourcePath = null;
            if (!string.IsNullOrWhiteSpace(request.ProjectPath))
            {
                scriptDir = Path.GetFullPath(request.ProjectPath);
                logicalPath = Path.Combine(scriptDir, string.IsNullOrWhiteSpace(request.EntryName) ? "unsaved.ecs" : request.EntryName);
                labelRoot = scriptDir;
            }
            else if (!string.IsNullOrWhiteSpace(request.EntryName))
            {
                logicalPath = request.EntryName;
            }
        }
        else
        {
            throw new ArgumentException("必须提供脚本文件路径或脚本内容", nameof(request));
        }

        string displayName = request.DisplayName
            ?? (sourcePath != null ? Path.GetFileName(sourcePath) : (string.IsNullOrWhiteSpace(request.EntryName) ? "unsaved.ecs" : request.EntryName));

        lock (_gate)
        {
            if (_runId != null)
                return new ScriptStartResult(false, null, _runId, "run-busy", "脚本已在运行中");
            _runId = Guid.NewGuid().ToString("N");
            _runOwnerId = ownerId;
            _runName = displayName;
            _startedAt = DateTimeOffset.UtcNow;
            _stopRequested = false;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            string runId = _runId;
            _runTask = Task.Run(() => Execute(runId, token, ownerId, content, logicalPath, scriptDir, labelRoot, sourcePath, request.Args ?? [], displayName));
            _log.AddLog($"开始运行脚本: {displayName}");
            StateChanged?.Invoke();
            return new ScriptStartResult(true, runId, null, null, null);
        }
    }

    /// <summary>停止当前运行；返回是否存在运行（幂等）。</summary>
    public bool Stop(string? runId = null)
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_runId == null) return false;
            if (runId != null && !string.Equals(runId, _runId, StringComparison.Ordinal)) return false;
            if (_stopRequested) return true;
            _stopRequested = true;
            cts = _cts;
        }
        _log.AddLog("已请求停止脚本运行");
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>仅当当前运行属于指定 owner 租约时停止该运行（租约释放时联动终止）。</summary>
    public bool StopForOwner(string? ownerId, string? reason = null)
    {
        if (string.IsNullOrEmpty(ownerId)) return false;
        string? runId;
        lock (_gate)
        {
            if (_runId == null || !string.Equals(_runOwnerId, ownerId, StringComparison.Ordinal)) return false;
            runId = _runId;
        }
        if (!string.IsNullOrWhiteSpace(reason)) _log.AddLog(reason);
        return Stop(runId);
    }

    /// <summary>等待当前运行结束（无运行则立即完成）；超时返回 false。</summary>
    public async Task<bool> WaitForIdleAsync(TimeSpan timeout)
    {
        Task? task;
        lock (_gate) task = _runTask;
        if (task == null) return true;
        Task finished = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        return finished == task;
    }

    private void Execute(string runId, CancellationToken token, string? ownerId, string? content, string? logicalPath,
        string? scriptDir, string? labelRoot, string? sourcePath, string[] args, string name)
    {
        string outcome = "failed";
        HostRunCoordinator? runHost = null;
        string? errorCode = null;
        FrameHub? runFrames = _frameHubForOwner != null ? _frameHubForOwner(ownerId) : _frames;
        bool pythonRun = IsPythonScript(logicalPath ?? sourcePath ?? name);
        string? pythonErrorCode = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (pythonRun)
            {
                ExecutePython(runId, token, ownerId, content!, logicalPath ?? sourcePath ?? name, scriptDir, args, out pythonErrorCode);
                outcome = pythonErrorCode != null ? "failed" : "succeeded";
                errorCode = pythonErrorCode;
                _log.AddLog("Python 脚本运行结束");
                return;
            }

            LabelDiscovery labels = labelRoot == null
                ? LegacyLabelCatalog.FromParents(AppPaths.DataDir, AppPaths.DataDir)
                : LegacyLabelCatalog.FromParents(labelRoot, AppPaths.DataDir);

            IScriptSession? session = Compile(content!, logicalPath, labels);
            if (session == null)
            {
                errorCode = "compile-failed";
                outcome = "failed";
                return;
            }

            token.ThrowIfCancellationRequested();

            LabelGeneration? generation = null;
            IReadOnlyList<string> requiredLabels = ScriptHardwareRequirements.ReferencedLabels(session.Info);
            if (requiredLabels.Count != 0)
            {
                string project = labelRoot ?? AppPaths.DataDir;
                string? ocrPath = OcrProfilePath;
                LabelConversionResult conversion = MaaLabelConverter.Build(labels, MaaLabelConverter.CacheRoot(project), _compatibility,
                    ocrProfile: string.IsNullOrWhiteSpace(ocrPath) ? null : MaaOcrProfile.Load(ocrPath));
                foreach (LabelDiagnostic diagnostic in conversion.Report.Diagnostics)
                    _log.AddLog($"标签 {diagnostic.Code}: {diagnostic.Label}: {diagnostic.Message}");
                generation = conversion.Generation ?? throw new InvalidDataException("标签资源转换未发布");
                generation.Preflight(requiredLabels);
            }

            bool hasKeyAction = session.Info.KeyAction;
            bool needImageRecognition = ScriptHardwareRequirements.RequiresLiveCapture(session.Info);
            using IDisposable? reservation = hasKeyAction ? ReserveInputForOwner(ownerId) : null;
            bool mock = ResolveMockForOwner(ownerId);
            token.ThrowIfCancellationRequested();

            if (hasKeyAction && !mock && !ResolvePadConnectedForOwner(ownerId))
            {
                _log.AddLog("脚本需要单片机，尝试自动连接...");
                // 连接结果（成功的端口/协议、失败汇总）由自动连接委托方记录，此处不重复写日志。
                string? connected = _autoConnectMcuForOwner != null ? _autoConnectMcuForOwner(ownerId, token) : _autoConnectMcu(token);
                token.ThrowIfCancellationRequested();
                if (connected == null)
                {
                    errorCode = "device-not-connected";
                    return;
                }
            }

            if (hasKeyAction && !mock && !ResolvePadConnectedForOwner(ownerId))
            {
                _log.AddLog("❌ 脚本包含按键操作，需要连接单片机");
                errorCode = "device-not-connected";
                return;
            }
            if (needImageRecognition && runFrames?.CaptureConnected != true)
            {
                _log.AddLog("❌ 脚本包含图像识别操作，需要当前 owner 租约连接视频源");
                errorCode = "capture-not-connected";
                return;
            }

            runHost = new HostRunCoordinator(ResolveControllerForOwner(ownerId), runFrames);
            runHost.RunWithFrames("ecs", sourcePath ?? logicalPath, hasKeyAction && !mock, token, scope =>
            {
                var frameDelegate = FrameDelegateFactory.CreateFrame(() => runFrames != null ? scope.AcquireFrame(runFrames.AcquireLatest) : null);
                using MaaVisionService? vision = generation == null ? null : new MaaVisionService(generation,
                    () => runFrames != null ? scope.AcquireFrame(runFrames.AcquireLatest) : null, scope.Token);

                using CapabilityLease lease = ScriptHostAssembler.Assemble(new ScriptHostContext
                {
                    PadInput = hasKeyAction
                        ? mock
                            ? new PadInputAdapter(new MockPad())
                            : ResolvePadConnectedForOwner(ownerId)
                                ? scope.CreatePad(DelayType.HighResolution)
                                : null
                        : null,
                    Console = new ConsoleIoAdapter(_log, _alert),
                    Frame = frameDelegate,
                    Roi = MatExtensions.CropBase64,
                    VisionService = vision,
                    CancellationToken = scope.Token,
                    Args = args,
                    AppDir = AppDomain.CurrentDomain.BaseDirectory,
                    AudioSource = _audio,
                    ScriptDirectory = scriptDir,
                });

                if (hasKeyAction && lease.Capabilities.Input == null)
                    throw new InvalidOperationException("脚本包含按键操作，但运行能力中未装配输入设备");

                session.Run(scope.Token, lease.Capabilities);
            }, runFrames, requiresCapture: needImageRecognition, compatibilityProfile: nameof(LegacyCompatibilityProfile.LegacyGui),
                resourceGeneration: generation?.Id, runId: runId);
            _log.AddLog("脚本运行完成");
        }
        catch (OperationCanceledException)
        {
            _log.AddLog("脚本已终止");
            outcome = "cancelled";
            errorCode = "cancelled";
        }
        catch (ScriptException ex)
        {
            _log.AddLog($"运行出错: {ex.Message} (行{ex.Address})");
            outcome = "failed";
            errorCode = "script-error";
        }
        catch (InvalidOperationException ex)
        {
            _log.AddLog($"运行错误: {ex.Message}");
            outcome = "failed";
            errorCode = ex is ControllerOperationException operation ? operation.ErrorCode : "invalid-operation";
        }
        catch (Exception ex)
        {
            _log.AddLog($"意外错误: {ex.Message}");
            outcome = "failed";
            errorCode = "internal";
        }
        finally
        {
            HostRunResult? native = runHost?.LastResult;
            if (native != null && native.RunId != runId)
                native = null;
            if (native != null)
            {
                outcome = native.BusinessStatus switch
                {
                    "Succeeded" => "succeeded",
                    "Cancelled" => "cancelled",
                    _ => "failed",
                };
                errorCode = pythonErrorCode ?? native.ErrorCode ?? errorCode;
            }
            if (pythonErrorCode != null)
            {
                outcome = "failed";
                errorCode = pythonErrorCode;
            }
            var result = new ScriptRunResultInfo(runId, outcome, errorCode,
                (long)(native?.Elapsed.TotalMilliseconds ?? 0), native?.CleanupStatus.ToString() ?? CleanupStatus.NotRequired.ToString(),
                native?.DiagnosticPath);

            lock (_gate)
            {
                if (_runId == runId)
                {
                    _runId = null;
                    _runOwnerId = null;
                    _runTask = null;
                    _cts?.Dispose();
                    _cts = null;
                }
                _lastResult = result;
            }
            StateChanged?.Invoke();
        }
    }

    private bool ResolveMockForOwner(string? ownerId)
        => (_isMockMcuForOwner != null ? _isMockMcuForOwner(ownerId) : _isMockMcu?.Invoke()) == true;

    private bool ResolvePadConnectedForOwner(string? ownerId)
        => _isMcuConnectedForOwner != null ? _isMcuConnectedForOwner(ownerId) : _controller.InputConnected;

    private IControllerSession ResolveControllerForOwner(string? ownerId) =>
        (_controllerForOwner?.Invoke(ownerId)) ?? _controller;

    private IDisposable? ReserveInputForOwner(string? ownerId) =>
        _reserveInputForOwner != null ? _reserveInputForOwner(ownerId) : _reserveInput?.Invoke();

    private void ExecutePython(string runId, CancellationToken token, string? ownerId, string content, string? logicalPath,
        string? scriptDir, string[] args, out string? errorCode)
    {
        errorCode = null;
        using IDisposable? reservation = ReserveInputForOwner(ownerId);
        bool mock = ResolveMockForOwner(ownerId);

        // Python 脚本可动态调用手柄：若已自动连接成功则注入真实输入，否则不注入以免误报未连接；显式 mock 模式注入虚拟手柄。
        bool padReady = ResolvePadConnectedForOwner(ownerId) || mock;
        if (!padReady)
        {
            string? connected = _autoConnectMcuForOwner != null ? _autoConnectMcuForOwner(ownerId, token) : _autoConnectMcu(token);
            token.ThrowIfCancellationRequested();
            padReady = connected != null || ResolvePadConnectedForOwner(ownerId);
        }

        FrameHub? runFrames = _frameHubForOwner != null ? _frameHubForOwner(ownerId) : _frames;
        bool captureReady = runFrames?.CaptureConnected == true;
        HostRunCoordinator runHost = new(ResolveControllerForOwner(ownerId), runFrames);
        runHost.RunWithFrames("python", logicalPath, padReady && !mock, token, scope =>
        {
            var frameDelegate = FrameDelegateFactory.CreateFrame(() => runFrames != null ? scope.AcquireFrame(runFrames.AcquireLatest) : null);
            using CapabilityLease lease = ScriptHostAssembler.Assemble(new ScriptHostContext
            {
                PadInput = mock
                    ? new PadInputAdapter(new MockPad())
                    : ResolvePadConnectedForOwner(ownerId)
                        ? scope.CreatePad(DelayType.HighResolution)
                        : null,
                Console = new ConsoleIoAdapter(_log, _alert),
                Frame = captureReady ? frameDelegate : null,
                Roi = MatExtensions.CropBase64,
                CancellationToken = scope.Token,
                Args = args,
                AppDir = AppDomain.CurrentDomain.BaseDirectory,
                AudioSource = _audio,
                ScriptDirectory = scriptDir,
            });

            PythonSessionOptions baseOptions = PythonOptions ?? new PythonSessionOptions();
            string? projectDir = scriptDir ?? baseOptions.ProjectDirectory;
            var options = baseOptions with
            {
                Arguments = args,
                ProjectDirectory = projectDir,
                Log = message => _log.AddLog(message),
            };

            try
            {
                PythonScriptRunner.Run(content, logicalPath ?? "<script>", options, lease.Capabilities, message => _log.AddLog(message), scope.Token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PythonScriptException pyEx)
            {
                string detail = string.IsNullOrWhiteSpace(pyEx.PythonTraceback) ? pyEx.Message : pyEx.PythonTraceback.Trim();
                _log.AddLog($"Python 运行出错: {detail}");
                throw new ControllerOperationException("python-script-error", pyEx.Message);
            }
        }, runFrames, requiresCapture: false, compatibilityProfile: nameof(LegacyCompatibilityProfile.LegacyGui),
            resourceGeneration: null, runId: runId);

        HostRunResult? native = runHost.LastResult;
        if (native != null && native.RunId == runId && native.BusinessStatus is not "Succeeded")
        {
            errorCode = native.BusinessStatus == "Cancelled" || token.IsCancellationRequested
                ? "cancelled"
                : native.ErrorCode ?? "python-script-error";
        }
    }

    private IScriptSession? Compile(string content, string? logicalPath, LabelDiscovery labels)
    {
        _log.AddLog("开始编译...");
        try
        {
            ImmutableHashSet<string> extVars = [.. labels.Selected.Select(label => label.Name)];
            ScriptHostOptions options = new() { Compile = ScriptCompileProfiles.Interactive(extVars, labelFormatCheck: MaaLabelConverter.FormatChecker(labels)) };
            IScriptSession session = logicalPath == null
                ? _engine.FromSource(content, options)
                : _engine.FromSource(content, logicalPath, options);
            ImmutableArray<Diagnostic> diag = session.Info.Diagnostics;
            if (diag.HasErrors())
            {
                foreach (Diagnostic error in diag.Where(d => d.IsError).DistinctStable())
                {
                    string location = FormatDiagnosticLocation(error.Location, logicalPath);
                    _log.AddLog($"{location}: {error.Message}");
                }
                return null;
            }
            if (session.Info.Image == null)
            {
                _log.AddLog("编译错误: 编译未生成可运行镜像");
                return null;
            }
            _log.AddLog("编译完成");
            return session;
        }
        catch (Exception ex)
        {
            _log.AddLog($"编译异常: {ex.Message}");
            return null;
        }
    }

    private static string FormatDiagnosticLocation(TextLocation location, string? sourcePath)
    {
        int line = location.StartLine + 1;
        if (string.IsNullOrWhiteSpace(location.FileName))
            return $"行 {line}";
        string fileName = location.FileName;
        if (!string.IsNullOrWhiteSpace(sourcePath) && Path.IsPathRooted(fileName))
        {
            string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? "";
            fileName = Path.GetRelativePath(baseDirectory, Path.GetFullPath(fileName));
        }
        return $"{fileName.Replace('\\', '/')}:{line}";
    }

    /// <summary>无硬件虚拟手柄：保留按键/摇杆调用的时长语义，不写入任何设备。</summary>
    private sealed class MockPad : ICGamePad
    {
        public DelayType DelayMethod => DelayType.Normal;

        public void ClickButtons(GamePadKey key, int duration, CancellationToken token)
        {
            if (duration > 0)
                token.WaitHandle.WaitOne(duration);
        }

        public void PressButtons(GamePadKey key) { }

        public void ReleaseButtons(GamePadKey key) { }

        public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken token)
        {
            if (duration > 0)
                token.WaitHandle.WaitOne(duration);
        }

        public void SetStick(GamePadKey key, byte x, byte y) { }

        public void ChangeAmiibo(uint index) { }

        public void Reset() { }
    }
}