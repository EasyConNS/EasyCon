#nullable enable

using EasyCon.Core;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyCon.Script.Asm;
using EasyDevice;
using EasyScript;
using System.Collections.Concurrent;

namespace EasyCon.Server;

/// <summary>
/// 服务端单片机会话：拥有独立的 <see cref="IControllerSession"/> 与命令队列，负责连接/断开、遗留命令与外部断线识别。
/// 与 GUI 的 DeviceService 语义一致（自动连接逐个端口重试、失败日志、支持能力检查）。
/// </summary>
public sealed class McuSession : IAsyncDisposable
{
    internal McuCommandQueue Commands { get; }
    private readonly ConcurrentDictionary<string, InputCommandSession> _inputs = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<IReadOnlyList<string>> _ports;
    private readonly IControllerSession _controller;
    private readonly ServerLogService _log;
    private readonly object _debugGate = new();
    private bool _isConnected;
    private bool _mock;
    private bool _debug;
    private string? _endpoint;
    private string? _lastError;

    /// <summary>连接状态可能已变化（任意线程）。</summary>
    public event Action? Changed;

    public McuSession(IControllerSession controller, ServerLogService log, Func<IReadOnlyList<string>>? ports = null)
    {
        _controller = controller;
        _log = log;
        Commands = new McuCommandQueue();
        _ports = ports ?? (() => ECCore.GetDeviceNames());
        _controller.StatusChanged += OnStatusChanged;
    }

    public IControllerSession Controller => _controller;

    public IReadOnlyList<string> GetPorts() => _ports();

    internal IDisposable ReserveScriptInput()
    {
        try { return Commands.Enter(); }
        catch (ApiException ex) { throw new ControllerOperationException("Busy", ex.Message); }
    }

    private void CheckAvailability()
    {
        if (_controller.InputConnected && !_controller.CanAcceptManualInput) throw McuCommandQueue.Busy();
    }

    /// <summary>当前是否连接着虚拟单片机（mock）；脚本运行据此跳过输入租约并注入虚拟手柄。</summary>
    public bool IsMockConnected => _mock;

    public McuStateDto State() => _mock
        ? new McuStateDto(
            true,
            "mock",
            null,
            null,
            null,
            false,
            _controller.ConnectionEpoch,
            _lastError)
        : new McuStateDto(
            _controller.InputConnected,
            _controller.InputEndpoint ?? _endpoint,
            _controller.FirmwareName,
            _controller.FirmwareVersion,
            _controller.ConsoleConnected,
            _controller.SupportsLegacyCommands,
            _controller.ConnectionEpoch,
            _lastError);

    /// <summary>连接单片机：endpoint 为空/"auto" 自动枚举端口，"mock" 直连虚拟单片机，否则为端口名。</summary>
    public McuStateDto Connect(string? endpoint, CancellationToken token = default)
    {
        using IDisposable reservation = Commands.Enter();
        CheckAvailability();
        string target = string.IsNullOrWhiteSpace(endpoint) ? "auto" : endpoint.Trim();
        if (string.Equals(target, "mock", StringComparison.OrdinalIgnoreCase))
        {
            if (_controller.InputConnected)
                _controller.Disconnect();
            _mock = true;
            _isConnected = true;
            _endpoint = "mock";
            _lastError = null;
            _log.AddLog("使用虚拟单片机(Mock)模式");
            Changed?.Invoke();
            return State();
        }

        if (string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
        {
            _mock = false;
            _log.AddLog("正在自动连接单片机...");
            string? connected = AutoConnectReserved(token);
            if (connected == null)
            {
                _lastError = "自动连接单片机失败";
                Changed?.Invoke();
                throw new ApiException(422, ApiErrorCodes.NotConnected, "自动连接单片机失败");
            }
            Changed?.Invoke();
            return State();
        }

        _mock = false;
        ControllerConnectResult result = _controller.TryConnect(target, token);
        if (result == ControllerConnectResult.Success)
        {
            _isConnected = true;
            _endpoint = target;
            _lastError = null;
            LogConnected(target);
            Changed?.Invoke();
            return State();
        }

        _isConnected = false;
        string detail = $"{result} {_controller.LastConnectionError}".Trim();
        _lastError = detail;
        _log.AddLog($"单片机连接失败: {detail}");
        Changed?.Invoke();
        if (result is ControllerConnectResult.Busy or ControllerConnectResult.ReleaseUnconfirmed)
            throw new ApiException(409, ApiErrorCodes.DeviceBusy, "设备正被其他运行占用");
        throw new ApiException(422, ApiErrorCodes.NotConnected, $"单片机连接失败: {detail}");
    }

    /// <summary>
    /// 自动连接：逐个端口静默尝试（端口间等待 1 秒，与 GUI 行为一致），不逐端口刷失败日志；
    /// 成功只记一条连接结果，全部失败时汇总为一条日志（含端口数与最后错误）。
    /// </summary>
    public string? AutoConnect(CancellationToken token = default)
    {
        using IDisposable reservation = Commands.Enter();
        CheckAvailability();
        return AutoConnectReserved(token);
    }

    internal string? AutoConnectReserved(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<string> ports = GetPorts();
        string? lastError = null;
        for (int i = 0; i < ports.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (TryConnectCore(ports[i], token, out lastError))
                return ports[i];
            if (i < ports.Count - 1 && token.WaitHandle.WaitOne(1000))
                token.ThrowIfCancellationRequested();
        }
        token.ThrowIfCancellationRequested();
        _log.AddLog(ports.Count == 0
            ? "自动连接失败：未枚举到可用串口"
            : $"自动连接失败：{ports.Count} 个端口均未连接成功（{lastError}）");
        return null;
    }

    /// <summary>脚本自动连接：调用方已持有脚本输入预约，不再重复进入命令队列。</summary>
    internal string? AutoConnectForScript(CancellationToken token)
    {
        _mock = false;
        string? port = AutoConnectReserved(token);
        Changed?.Invoke();
        return port;
    }

    private bool TryConnectCore(string port, CancellationToken token, out string? error)
    {
        ControllerConnectResult result = _controller.TryConnect(port, token);
        if (result is ControllerConnectResult.Busy or ControllerConnectResult.ReleaseUnconfirmed)
            throw McuCommandQueue.Busy();
        if (result == ControllerConnectResult.Success)
        {
            _isConnected = true;
            _endpoint = port;
            _lastError = null;
            error = null;
            LogConnected(port);
            return true;
        }
        _isConnected = false;
        error = $"{result} {_controller.LastConnectionError}".Trim();
        _lastError = error;
        return false;
    }

    /// <summary>连接成功日志：端口与固件协议合并为一条；NS 未接管手柄的提示单独保留（可操作告警）。</summary>
    private void LogConnected(string port)
    {
        _log.AddLog($"单片机已连接: {port}（{_controller.FirmwareName} {_controller.FirmwareVersion}）");
        if (_controller.ConsoleConnected == false)
            _log.AddLog("已连接手柄板，NS 尚未接管手柄；请检查 USB 连接或在 NS 的更改握法/顺序中配对。");
    }

    public McuStateDto Disconnect()
    {
        using IDisposable reservation = Commands.Enter();
        CheckAvailability();
        _mock = false;
        _isConnected = false;
        _controller.Disconnect();
        _lastError = null;
        _log.AddLog("单片机已断开");
        Changed?.Invoke();
        return State();
    }

    public async Task<DeviceCommandResultDto> ExecuteAsync(DeviceCommandRequest request, CancellationToken token = default)
    {
        string op = request.Op ?? "";
        // 会话控制不排进命令队列：停止要能立即取消正在按住的方向键，保活只刷新失联计时。
        if (op is "input-end" or "input-keepalive")
        {
            string id = RequireSessionId(request);
            if (!_inputs.TryGetValue(id, out InputCommandSession? active))
                throw new ApiException(404, ApiErrorCodes.RunNotFound, "输入会话不存在或已结束");
            if (op == "input-keepalive")
            {
                active.KeepAlive();
                return new DeviceCommandResultDto(true);
            }
            active.RequestStop();
            try { await active.Completion.WaitAsync(token).ConfigureAwait(false); }
            catch (ControllerOperationException ex) { throw MapControllerError(ex); }
            return new DeviceCommandResultDto(true);
        }
        if (op is "input-press" or "input-release" or "input-click" or "input-stick" or "input-set-stick")
        {
            string id = RequireSessionId(request);
            ValidateInputCommand(request);
            if (!_inputs.TryGetValue(id, out InputCommandSession? active))
                throw new ApiException(404, ApiErrorCodes.RunNotFound, "输入会话不存在或已结束");
            try { return await active.Submit(request).WaitAsync(token).ConfigureAwait(false); }
            catch (ControllerOperationException ex) { throw MapControllerError(ex); }
        }
        if (op == "input-begin")
        {
            string id = RequireSessionId(request);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
            InputCommandSession session = new(id, _shutdown.Token);
            if (!_inputs.TryAdd(id, session)) throw McuCommandQueue.Busy();
            try
            {
                Task<DeviceCommandResultDto> queued = Commands.Enqueue(() => ExecuteInputSession(session), session.StopToken);
                _ = queued.ContinueWith(t =>
                {
                    _inputs.TryRemove(id, out _);
                    if (t.IsFaulted) _log.AddLog($"输入会话异常结束: {t.Exception?.GetBaseException().Message}");
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                try { await session.Started.WaitAsync(linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    session.RequestStop();
                    throw;
                }
                catch (ControllerOperationException ex)
                {
                    session.RequestStop();
                    throw MapControllerError(ex);
                }
                catch
                {
                    session.RequestStop();
                    throw;
                }
                return new DeviceCommandResultDto(true);
            }
            catch
            {
                _inputs.TryRemove(id, out _);
                throw;
            }
        }
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        try { return await Commands.Enqueue(() => ExecuteCore(request), lifetime.Token).ConfigureAwait(false); }
        catch (ControllerOperationException ex) { throw MapControllerError(ex); }
    }

    private DeviceCommandResultDto ExecuteInputSession(InputCommandSession session)
    {
        try
        {
            if (!_controller.InputConnected && !_mock)
                throw new ApiException(409, ApiErrorCodes.NotConnected, "单片机未连接");
            if (_mock)
                throw new ApiException(422, ApiErrorCodes.Unsupported, "虚拟单片机(Mock)模式不支持输入会话");
            Commands.ReleaseManualInput(_controller);
            return session.Run(_controller);
        }
        catch (Exception ex)
        {
            ApiException error = ex as ApiException
                ?? (ex is ControllerOperationException operation ? MapControllerError(operation)
                    : new ApiException(422, ApiErrorCodes.Unsupported, ex.Message));
            session.Abort(error);
            throw error;
        }
    }

    private DeviceCommandResultDto ExecuteCore(DeviceCommandRequest request)
    {
        string op = request.Op ?? "";
        if (string.Equals(op, "debug", StringComparison.Ordinal))
        {
            bool value = request.Mode != null
                ? string.Equals(request.Mode, "on", StringComparison.OrdinalIgnoreCase) || request.Mode == "1" || request.Mode == "true"
                : request.Value is not 0;
            SetDebug(value);
            return new DeviceCommandResultDto(true);
        }

        if (!_controller.InputConnected && !_mock)
            throw new ApiException(409, ApiErrorCodes.NotConnected, "单片机未连接");

        CheckAvailability();

        if (_mock)
        {
            if (string.Equals(op, "reset", StringComparison.Ordinal))
                return new DeviceCommandResultDto(true);
            throw new ApiException(422, ApiErrorCodes.Unsupported, $"虚拟单片机(Mock)模式不支持该设备命令: {op}");
        }

        bool legacy = op is "remote-start" or "remote-stop" or "flash" or "clear-flash" or "get-version" or "unpair"
            or "change-amiibo-index" or "change-controller-mode" or "change-controller-color" or "save-amiibo";
        if (legacy && !RequireLegacy())
            throw new ApiException(422, ApiErrorCodes.Unsupported,
                "当前连接支持在线按键和电脑端脚本；不支持伊机控离线烧录、远程运行及解除配对。请使用运行脚本/停止脚本，配对在 NS 上完成。");

        try
        {
            if (op != "reset") Commands.ReleaseManualInput(_controller);
            return op switch
            {
                "remote-start" => new DeviceCommandResultDto(_controller.RemoteStart()),
                "remote-stop" => new DeviceCommandResultDto(_controller.RemoteStop()),
                "reset" => Reset(),
                "get-version" => new DeviceCommandResultDto(true, _controller.GetVersion()),
                "unpair" => new DeviceCommandResultDto(_controller.UnPair()),
                "flash" => Flash(request.Bytes is { Length: > 0 } bytes ? bytes : throw InvalidRequest("flash 需要非空 bytes")),
                "clear-flash" => Flash(HexWriter.EmptyAsm),
                "change-amiibo-index" => new DeviceCommandResultDto(_controller.ChangeAmiiboIndex(RequireIndex(request))),
                "change-controller-mode" => new DeviceCommandResultDto(_controller.ChangeControllerMode(RequireValue(request))),
                "change-controller-color" => new DeviceCommandResultDto(_controller.ChangeControllerColor(request.Bytes ?? throw InvalidRequest("change-controller-color 需要 bytes"))),
                "save-amiibo" => new DeviceCommandResultDto(_controller.SaveAmiibo(RequireIndex(request), request.Bytes ?? throw InvalidRequest("save-amiibo 需要 bytes"))),
                "start-record" => Record(() => _controller.StartRecord()),
                "stop-record" => Record(() => _controller.StopRecord()),
                "pause-record" => Record(() => _controller.PauseRecord()),
                "get-record-script" => new DeviceCommandResultDto(true, Text: _controller.GetRecordScript()),
                _ => throw InvalidRequest($"未知命令: {op}"),
            };
        }
        catch (ControllerOperationException ex)
        {
            throw MapControllerError(ex);
        }
    }

    private static ApiException MapControllerError(ControllerOperationException ex)
    {
        if (ex.ErrorCode is "Busy" or "ReleaseUnconfirmed")
            return new ApiException(409, ApiErrorCodes.DeviceBusy, ex.Message);
        if (ex.ErrorCode == "InputDisconnected")
            return new ApiException(409, ApiErrorCodes.NotConnected, ex.Message);
        return new ApiException(422, ApiErrorCodes.Unsupported, ex.Message);
    }

    private static string RequireSessionId(DeviceCommandRequest request)
    {
        if (!Guid.TryParseExact(request.SessionId, "N", out _))
            throw InvalidRequest("输入命令需要 32 位无连字符 GUID 的 sessionId");
        return request.SessionId!;
    }

    private static void ValidateInputCommand(DeviceCommandRequest request)
    {
        GamePadKey key = ParseKey(request.Key);
        switch (request.Op)
        {
            case "input-press":
            case "input-release":
                break;
            case "input-click":
                if (request.Duration is not (>= 1 and <= 10000))
                    throw InvalidRequest("input-click 的 duration 必须在 1..10000 之间");
                break;
            case "input-stick":
                RequireStickKey(key, request.Op);
                if (request.X is not (>= 0 and <= 255) || request.Y is not (>= 0 and <= 255))
                    throw InvalidRequest("input-stick 需要 0..255 的 x、y");
                if (request.Duration is not (>= 1 and <= 10000))
                    throw InvalidRequest("input-stick 的 duration 必须在 1..10000 之间");
                break;
            case "input-set-stick":
                RequireStickKey(key, request.Op);
                if (request.X is not (>= 0 and <= 255) || request.Y is not (>= 0 and <= 255))
                    throw InvalidRequest("input-set-stick 需要 0..255 的 x、y");
                break;
        }
    }

    private static GamePadKey ParseKey(string? text)
    {
        if (!Enum.TryParse(text, ignoreCase: true, out GamePadKey key) || key == GamePadKey.None || !Enum.IsDefined(key))
            throw InvalidRequest($"未知按键: {text}");
        return key;
    }

    private static void RequireStickKey(GamePadKey key, string op)
    {
        if (key is not (GamePadKey.LS or GamePadKey.RS))
            throw InvalidRequest($"{op} 的 key 只能是 LS 或 RS");
    }

    private DeviceCommandResultDto Flash(byte[] bytes)
    {
        int version = _controller.GetVersion();
        // 烧录协议按最低兼容版本判断：高于 FlashVersion 的固件视为向后兼容。
        return new(version >= McuProtocol.FlashVersion && _controller.Flash(bytes), version);
    }

    private DeviceCommandResultDto Reset()
    {
        _controller.ResetAndWait();
        return new DeviceCommandResultDto(true);
    }

    private static DeviceCommandResultDto Record(Action action)
    {
        action();
        return new DeviceCommandResultDto(true);
    }

    private static ApiException InvalidRequest(string message) =>
        new(400, ApiErrorCodes.InvalidRequest, message);

    private static byte RequireIndex(DeviceCommandRequest request) =>
        request.Index is { } index and >= 0 and <= byte.MaxValue
            ? (byte)index
            : throw InvalidRequest("index 必须在 0..255 之间");

    private static byte RequireValue(DeviceCommandRequest request) =>
        request.Value is { } value and >= 0 and <= byte.MaxValue
            ? (byte)value
            : throw InvalidRequest("value 必须在 0..255 之间");

    private bool RequireLegacy()
    {
        if (!_mock && _controller.SupportsLegacyCommands) return true;
        _log.AddLog("当前连接支持在线按键和电脑端脚本；不支持伊机控离线烧录、远程运行及解除配对。请使用运行脚本/停止脚本，配对在 NS 上完成。");
        return false;
    }

    /// <summary>调试字节日志开关（GUI 的 ShowDebugInfo 等价物）。</summary>
    public void SetDebug(bool value)
    {
        lock (_debugGate)
        {
            if (_debug == value) return;
            _debug = value;
            if (value)
            {
                _controller.Log += OnControllerLog;
                _controller.BytesSent += OnBytesSent;
                _controller.BytesReceived += OnBytesReceived;
            }
            else
            {
                _controller.Log -= OnControllerLog;
                _controller.BytesSent -= OnBytesSent;
                _controller.BytesReceived -= OnBytesReceived;
            }
        }
    }

    private void OnControllerLog(string message) => _log.AddLog($"NS LOG >> {message}");

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        await Commands.DisposeAsync().ConfigureAwait(false);
        SetDebug(false);
        _controller.StatusChanged -= OnStatusChanged;
        _shutdown.Dispose();
    }

    private void OnBytesSent(string port, byte[] bytes) =>
        _log.AddLog($"{port} >> {string.Join(" ", bytes.Select(b => b.ToString("X2")))}");

    private void OnBytesReceived(string port, byte[] bytes) =>
        _log.AddLog($"{port} << {string.Join(" ", bytes.Select(b => b.ToString("X2")))}");

    private void OnStatusChanged(Status status)
    {
        if (_mock)
            return;
        if (_isConnected && !_controller.IsConnected())
        {
            _isConnected = false;
            _lastError = "单片机已从外部断开";
            _log.AddLog("单片机已从外部断开");
            Changed?.Invoke();
        }
    }
}