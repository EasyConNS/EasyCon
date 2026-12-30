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
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>
/// 服务端组合根：脚本运行服务、事件总线与租约表。
/// 不持有任何全局 MCU / 采集会话或全局连接状态：每个 owner 租约各自拥有独立的 <see cref="McuSession"/>
/// （含独立控制器与命令队列）与 <see cref="CaptureSession"/>（含独立 FrameHub）；快照、SSE 状态事件、
/// 设备端点与脚本输入/取帧只读取该 owner 自己的会话；租约释放/过期只回收该 owner 的资源。
/// </summary>
public sealed class ServerRuntime : IAsyncDisposable
{
    private const int MaxRunRecords = 64;
    private static readonly HashSet<string> HttpAllowedMcuOps = new(StringComparer.Ordinal)
    {
        "get-version",
        "unpair",
        "change-amiibo-index",
        "change-controller-mode",
        "change-controller-color",
        "save-amiibo",
        "record",
    };

    private static readonly HashSet<string> PadAllowedMcuOps = new(StringComparer.Ordinal)
    {
        "flash",
        "clear-flash",
        "reset",
        "remote-start",
        "remote-stop",
        "start-record",
        "stop-record",
        "pause-record",
        "get-record-script",
        "get-version",
    };

    private static readonly HashSet<string> PadInputOps = new(StringComparer.Ordinal)
    {
        "input-begin",
        "input-press",
        "input-release",
        "input-click",
        "input-stick",
        "input-set-stick",
        "input-end",
        "input-keepalive",
    };

    private readonly IAudioCaptureSource? _audio;
    private readonly Func<IReadOnlyList<string>>? _mcuPorts;
    private readonly string _optionsPath;
    private readonly object _optionsGate = new();
    private readonly object _runsGate = new();
    private readonly List<RunRecordDto> _runRecords = [];
    private readonly Dictionary<string, RunMeta> _runMeta = new();

    private readonly ConcurrentDictionary<string, McuSession> _mcuByOwner = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _mockInputSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CaptureSession> _captureByOwner = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _captureSourceOwners = new(StringComparer.Ordinal);
    private readonly object _ownerDeviceGate = new();
    private readonly ConcurrentDictionary<string, McuFlashProgressDto> _mcuFlashByOwner = new(StringComparer.Ordinal);
    private readonly IControllerSession _fallbackScriptController = new MaaControllerSession();
    private string? _lastScriptDirectory;

    private readonly ConcurrentDictionary<string, AlertsStreamEntry> _alertsStreams = new(StringComparer.Ordinal);

    public ServerInfoDto Info { get; }
    public ServerLogService Log { get; }
    public EventHub Events { get; }
    public PadSessionManager Pad { get; }
    public RecognitionService Recognition { get; }
    public ScriptRunService Scripts { get; }
    public ServerAlertService Alerts { get; }
    public LeaseTable Leases { get; }
    public ServerAudioService Audio { get; }
    public IReadOnlyDictionary<string, McuSession> McuByOwner => _mcuByOwner;

    private sealed record RunMeta(string Name, string? Source, string SourceKind, DateTimeOffset StartedAt);

    private sealed class AlertsStreamEntry
    {
        public required string OwnerId { get; init; }
        public ConcurrentDictionary<Guid, AlertsStreamSocket> Clients { get; } = new();
    }

    private sealed class AlertsStreamSocket
    {
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendGate { get; } = new(1, 1);
    }

    public ServerRuntime(string? ocrProfilePath = null, string? optionsPath = null, string? alertConfigPath = null,
        HttpClient? alertHttp = null, string? pythonDllPath = null, TimeSpan? ownerTtl = null,
        Func<IReadOnlyList<string>>? mcuPorts = null)
    {
        _mcuPorts = mcuPorts;
        string version = typeof(ServerRuntime).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        Info = new ServerInfoDto(Guid.NewGuid().ToString("N"), version, 1, DateTimeOffset.UtcNow, SupportsOwner: true);
        Log = new ServerLogService();
        _optionsPath = optionsPath ?? AppPaths.ServerOptionsConfig;
        PersistedOptions? persisted = LoadOptions();
        string? storedOcrProfile = persisted?.OcrProfile;
        Leases = new LeaseTable(ownerTtl);
        Leases.DescribeHoldings = DescribeHoldingsForOwner;
        Leases.Released += OnLeaseReleased;

        _audio = CreateAudio();
        Alerts = new ServerAlertService(Log, imageProvider: CaptureAlertImage, configPath: alertConfigPath,
            http: alertHttp);
        Scripts = new ScriptRunService(_fallbackScriptController, null, Log, Alerts, _audio, ct => AutoConnectForScriptOwner(null, ct),
            LegacyCompatibilityProfile.LegacyGui,
            ocrProfilePath: ocrProfilePath ?? storedOcrProfile,
            frameHubForOwner: ResolveScriptFrameHub, isMcuConnectedForOwner: IsMcuConnectedForScriptOwner,
            isMockMcuForOwner: IsMockMcuForScriptOwner, autoConnectMcuForOwner: AutoConnectForScriptOwner,
            controllerForOwner: ResolveControllerForScriptOwner, reserveInputForOwner: ReserveInputForScriptOwner);
        if (!string.IsNullOrWhiteSpace(pythonDllPath))
            Scripts.PythonOptions = new PythonSessionOptions { PythonDllPath = pythonDllPath };
        PadOwnerBridge bridge = new(
            Leases.Touch,
            ExecutePadCommandAsync,
            _ => Scripts.Snapshot is { State: "running" } s ? s.OwnerId : null,
            OnFlashProgressChanged);
        Pad = new PadSessionManager(ResolveOwnerMcuForPad, Log, bridge);
        Recognition = new RecognitionService(() => Scripts.OcrProfilePath);
        Events = new EventHub(Log, () => Scripts.Snapshot.RunId);
        Audio = new ServerAudioService(_audio, Log, OnAudioStateChanged, () => _lastScriptDirectory);

        Pad.Changed += PublishStateToActiveOwners;
        Scripts.StateChanged += OnScriptChanged;
        Alerts.AlertDispatched += OnAlertDispatched;
    }

    private void OnAudioStateChanged() => PublishStateToActiveOwners();

    private void PublishOwnerState(string? ownerId)
    {
        if (string.IsNullOrEmpty(ownerId))
            PublishStateToActiveOwners();
        else
            Events.PublishOwnerSnapshot(ownerId, Snapshot(ownerId));
    }

    private void PublishStateToActiveOwners()
    {
        foreach (LeaseDto lease in Leases.Active())
            Events.PublishOwnerSnapshot(lease.OwnerId, Snapshot(lease.OwnerId));
    }

    private void OnFlashProgressChanged(string owner, McuFlashProgressDto progress)
    {
        if (!string.IsNullOrEmpty(owner))
            _mcuFlashByOwner[owner] = progress;
        PublishOwnerState(owner);
    }

    private void OnAlertDispatched(AlertEventDto alert)
    {
        Events.PublishAlert(alert);
        PushAlertToStreams(alert);
    }

    private static readonly McuStateDto DisconnectedMcu = new(false, null, null, null, null, false, 0, null);
    private static readonly CaptureStateDto DisconnectedCapture = new(false, null, null, null, 0, 0, 0, null);

    private byte[]? CaptureAlertImage()
    {
        FrameHub? hub = null;
        if (Scripts.Snapshot is { State: "running", OwnerId: { Length: > 0 } runOwner })
            hub = ResolveScriptFrameHub(runOwner);
        hub ??= _captureByOwner.Values.FirstOrDefault(s => s.State().Connected)?.Frames;
        if (hub == null) return null;
        using FrameLease? lease = hub.AcquireLatest();
        return NotificationImage.FromFrame(lease?.Mat);
    }

    /// <summary>返回指定 owner 自己的连接状态快照；ownerId 为空（系统/无租约）时不包含任何 owner 的 MCU/采集状态。</summary>
    public ServerSnapshotDto Snapshot(string? ownerId = null) => new(
        Info,
        BuildMcuState(ownerId),
        BuildCaptureState(ownerId),
        Pad.State(ownerId),
        ScriptState(ownerId),
        Options(),
        new LeaseListDto(ActiveLeases()),
        Audio.GetState());

    public IReadOnlyList<LeaseDto> ActiveLeases() => Leases.Active();

    public LeaseDto? GetLease(string ownerId) => Leases.Get(ownerId);

    private (IReadOnlyList<string>? HeldDevices, IReadOnlyList<string>? HeldPadSessions) DescribeHoldingsForOwner(string ownerId)
    {
        List<string> devices = [];
        if (_mcuByOwner.TryGetValue(ownerId, out McuSession? mcu) && mcu.State().Connected)
            devices.Add("mcu");
        if (_captureByOwner.TryGetValue(ownerId, out CaptureSession? session) && session.State().Connected)
            devices.Add("capture");

        string[] padIds = Pad.GetSessionIdsForOwner(ownerId);
        return (devices, padIds);
    }

    private static ApiException DeviceBusyHeldBy(string? heldBy, string message = "设备被占用") =>
        new(409, ApiErrorCodes.DeviceBusy, message, new Dictionary<string, object?> { ["heldBy"] = heldBy });

    public McuSession GetOrCreateOwnerMcu(string ownerId) =>
        _mcuByOwner.GetOrAdd(ownerId, id =>
        {
            McuSession session = new(new MaaControllerSession(), Log, _mcuPorts);
            session.Changed += () => PublishOwnerState(id);
            return session;
        });

    public McuSession GetOwnerMcu(string ownerId) => GetOrCreateOwnerMcu(ownerId);

    private (IControllerSession? Controller, McuCommandQueue? Commands) ResolveOwnerMcuForPad(string ownerId) =>
        !string.IsNullOrEmpty(ownerId) && _mcuByOwner.TryGetValue(ownerId, out McuSession? session)
            ? (session.Controller, session.Commands)
            : (null, null);

    private McuStateDto BuildMcuState(string? ownerId)
    {
        if (string.IsNullOrEmpty(ownerId)) return DisconnectedMcu;
        McuStateDto state = _mcuByOwner.TryGetValue(ownerId, out McuSession? session) ? session.State() : DisconnectedMcu;
        return _mcuFlashByOwner.TryGetValue(ownerId, out McuFlashProgressDto? flash) ? state with { FlashProgress = flash } : state;
    }

    public McuStateDto ConnectMcuForOwner(string ownerId, ConnectMcuRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Leases.IsActive(ownerId))
            throw new ApiException(409, ApiErrorCodes.OwnerExpired, "owner 租约不存在或已过期");
        McuSession session = GetOrCreateOwnerMcu(ownerId);
        string target = string.IsNullOrWhiteSpace(request.Endpoint) ? "auto" : request.Endpoint.Trim();
        if (!string.Equals(target, "mock", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
        {
            foreach ((string otherOwner, McuSession otherSession) in _mcuByOwner)
            {
                if (string.Equals(otherOwner, ownerId, StringComparison.Ordinal)) continue;
                McuStateDto otherState = otherSession.State();
                if (otherState.Connected && string.Equals(otherState.Endpoint, target, StringComparison.OrdinalIgnoreCase))
                    throw DeviceBusyHeldBy(otherOwner, "该单片机端口正被其他 owner 租约占用");
            }
        }
        session.Connect(request.Endpoint, ct);
        PublishOwnerState(ownerId);
        return BuildMcuState(ownerId);
    }

    public McuStateDto DisconnectMcuForOwner(string ownerId)
    {
        if (_mcuByOwner.TryGetValue(ownerId, out McuSession? session))
        {
            session.Disconnect();
            PublishOwnerState(ownerId);
            return session.State();
        }
        PublishOwnerState(ownerId);
        return DisconnectedMcu;
    }

    public async Task<DeviceCommandResultDto> ExecuteMcuCommandForOwner(string ownerId, DeviceCommandRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string op = request.Op ?? "";
        if (!HttpAllowedMcuOps.Contains(op))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"该命令已移至 pad WebSocket cmd 帧，HTTP 不支持: {op}");

        McuSession session = GetOrCreateOwnerMcu(ownerId);
        if (op == "record")
            return await ExecuteRecordSequenceAsync(session, request.Duration, ct).ConfigureAwait(false);
        return await session.ExecuteAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<DeviceCommandResultDto> ExecutePadCommandAsync(string ownerId, DeviceCommandRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string op = request.Op ?? "";
        ScriptRunStateSnapshot script = Scripts.Snapshot;
        if (script.State == "running" && !string.IsNullOrEmpty(script.OwnerId) && !string.Equals(script.OwnerId, ownerId, StringComparison.Ordinal))
            throw DeviceBusyHeldBy(script.OwnerId, "脚本正在运行");

        McuSession session = GetOrCreateOwnerMcu(ownerId);
        bool isMock = session.IsMockConnected;
        if (isMock && (op == "record" || PadInputOps.Contains(op) || op is "remote-start" or "remote-stop" or "clear-flash"))
        {
            if (op == "input-begin")
            {
                string sessionId = string.IsNullOrEmpty(request.SessionId) ? Guid.NewGuid().ToString("N") : request.SessionId;
                _mockInputSessions[MockSessionKey(ownerId, sessionId)] = 1;
            }
            else if (op == "input-end" && !string.IsNullOrEmpty(request.SessionId))
            {
                _mockInputSessions.TryRemove(MockSessionKey(ownerId, request.SessionId), out _);
            }
            return new DeviceCommandResultDto(true);
        }

        if (op == "record")
            return await ExecuteRecordSequenceAsync(session, request.Duration, ct).ConfigureAwait(false);
        if (PadInputOps.Contains(op))
        {
            DeviceCommandRequest mapped = request;
            if (op == "input-begin" && string.IsNullOrEmpty(request.SessionId))
                mapped = request with { SessionId = Guid.NewGuid().ToString("N") };
            return await session.ExecuteAsync(mapped, ct).ConfigureAwait(false);
        }
        if (PadAllowedMcuOps.Contains(op))
            return await session.ExecuteAsync(request, ct).ConfigureAwait(false);
        throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"不支持的手柄命令: {op}");
    }

    private static string MockSessionKey(string ownerId, string sessionId) => $"{ownerId}:{sessionId}";

    private async Task<DeviceCommandResultDto> ExecuteRecordSequenceAsync(McuSession session, int? durationMs, CancellationToken ct)
    {
        int delayMs = durationMs is > 0 ? Math.Min(durationMs.Value, 60000) : 1000;
        await session.ExecuteAsync(new DeviceCommandRequest("start-record"), ct).ConfigureAwait(false);
        try
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
        finally
        {
            try { await session.ExecuteAsync(new DeviceCommandRequest("stop-record"), CancellationToken.None).ConfigureAwait(false); } catch { }
        }
        return await session.ExecuteAsync(new DeviceCommandRequest("get-record-script"), ct).ConfigureAwait(false);
    }

    private CaptureSession GetOrCreateCaptureSessionLocked(string ownerId)
    {
        if (_captureByOwner.TryGetValue(ownerId, out CaptureSession? existing))
            return existing;
        FrameHub hub = new();
        CaptureSession session = new(hub, Log);
        string capturedOwner = ownerId;
        session.Changed += () => PublishOwnerState(capturedOwner);
        _captureByOwner[ownerId] = session;
        return session;
    }

    public CaptureStateDto ConnectCaptureForOwner(string ownerId, CaptureConnectRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Leases.IsActive(ownerId))
            throw new ApiException(409, ApiErrorCodes.OwnerExpired, "owner 租约不存在或已过期");
        CaptureSession session;
        lock (_ownerDeviceGate)
        {
            if (!string.IsNullOrWhiteSpace(request.SourceId)
                && _captureSourceOwners.TryGetValue(request.SourceId, out string? holder)
                && !string.Equals(holder, ownerId, StringComparison.Ordinal))
            {
                if (_captureByOwner.TryGetValue(holder, out CaptureSession? holderSession) && holderSession.State().Connected)
                    throw DeviceBusyHeldBy(holder, "该视频源已被其他 owner 占用");
                _captureSourceOwners.Remove(request.SourceId);
            }
            session = GetOrCreateCaptureSessionLocked(ownerId);
        }

        if (session.State().Connected && !string.Equals(session.State().SourceId, request.SourceId, StringComparison.Ordinal))
            session.Disconnect();
        session.Connect(request);

        lock (_ownerDeviceGate)
        {
            foreach (string stale in _captureSourceOwners.Where(kv => kv.Value == ownerId).Select(kv => kv.Key).ToList())
                _captureSourceOwners.Remove(stale);
            string? sourceKey = session.State().SourceId ?? request.SourceId;
            if (!string.IsNullOrWhiteSpace(sourceKey))
                _captureSourceOwners[sourceKey] = ownerId;
        }
        PublishOwnerState(ownerId);
        return session.State();
    }

    public CaptureStateDto DisconnectCaptureForOwner(string ownerId) =>
        DisconnectCaptureForOwnerCore(ownerId, throwOnError: true);

    private CaptureStateDto DisconnectCaptureForOwnerCore(string ownerId, bool throwOnError)
    {
        CaptureSession? session;
        lock (_ownerDeviceGate)
        {
            if (!_captureByOwner.TryRemove(ownerId, out session))
            {
                PublishOwnerState(ownerId);
                return DisconnectedCapture;
            }
            foreach (string stale in _captureSourceOwners.Where(kv => kv.Value == ownerId).Select(kv => kv.Key).ToList())
                _captureSourceOwners.Remove(stale);
        }

        try { session.Disconnect(); }
        catch when (!throwOnError) { }
        FrameHub hub = session.Frames;
        try { session.Dispose(); } catch { }
        try { hub.Dispose(); } catch { }
        PublishOwnerState(ownerId);
        return DisconnectedCapture;
    }

    public bool TryGetOwnerCaptureSession(string ownerId, out CaptureSession session)
    {
        if (!string.IsNullOrEmpty(ownerId)
            && _captureByOwner.TryGetValue(ownerId, out CaptureSession? found)
            && found.State().Connected)
        {
            session = found;
            return true;
        }
        session = null!;
        return false;
    }

    public FrameHub? GetOwnerCaptureHub(string? ownerId) =>
        !string.IsNullOrEmpty(ownerId) && TryGetOwnerCaptureSession(ownerId, out CaptureSession? session) ? session.Frames : null;

    public ICaptureSource? GetOwnerCaptureSource(string? ownerId) =>
        GetOwnerCaptureHub(ownerId) is { } hub ? new FrameHubCaptureSource(hub) : null;

    public IReadOnlyList<CaptureSourceDto> GetCaptureSources(string ownerId, string? backend) =>
        GetOrCreateCaptureSessionLocked(ownerId).GetSources(backend);

    /// <summary>测试夹具：为指定 owner 挂载已用假帧源连接的 <see cref="CaptureSession"/>，走真实释放回收路径。</summary>
    internal void AttachOwnerCaptureForTest(string ownerId, CaptureSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_ownerDeviceGate)
            _captureByOwner[ownerId] = session;
        PublishOwnerState(ownerId);
    }

    public string? GetCaptureSourceHolder(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return null;
        lock (_ownerDeviceGate)
            return _captureSourceOwners.GetValueOrDefault(sourceId);
    }

    private CaptureStateDto BuildCaptureState(string? ownerId) =>
        !string.IsNullOrEmpty(ownerId) && _captureByOwner.TryGetValue(ownerId, out CaptureSession? session)
            ? session.State()
            : DisconnectedCapture;

    private void OnLeaseReleased(string ownerId)
    {
        if (Scripts.Snapshot is { State: "running", OwnerId: var runOwner } && string.Equals(runOwner, ownerId, StringComparison.Ordinal))
        {
            Scripts.StopForOwner(ownerId, $"owner 租约已释放，终止该租约名下的运行脚本: {Scripts.Snapshot.Name}");
            try { Scripts.WaitForIdleAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); } catch { }
        }

        try { Pad.RemoveByOwner(ownerId); } catch { }
        try { DisconnectCaptureForOwnerCore(ownerId, throwOnError: false); } catch { }

        _mcuFlashByOwner.TryRemove(ownerId, out _);
        if (_mcuByOwner.TryRemove(ownerId, out McuSession? mcuSession))
        {
            try { mcuSession.Disconnect(); } catch { }
            try { mcuSession.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            try { mcuSession.Controller.Dispose(); } catch { }
        }

        CloseAlertsStreamsForOwner(ownerId);
        PublishOwnerState(ownerId);
    }

    public AlertsStreamDto CreateAlertsStream(string ownerId, int port)
    {
        string streamId = Guid.NewGuid().ToString("N");
        _alertsStreams[streamId] = new AlertsStreamEntry { OwnerId = ownerId };
        return new AlertsStreamDto($"ws://127.0.0.1:{port}{ApiRoutes.AlertsStreamWsPath(streamId)}");
    }

    public bool TryGetAlertsStreamOwner(string streamId, out string ownerId)
    {
        if (_alertsStreams.TryGetValue(streamId, out AlertsStreamEntry? entry))
        {
            ownerId = entry.OwnerId;
            return true;
        }
        ownerId = "";
        return false;
    }

    public async Task HandleAlertsStreamWebSocketAsync(string streamId, WebSocket socket, CancellationToken ct)
    {
        if (!_alertsStreams.TryGetValue(streamId, out AlertsStreamEntry? entry))
        {
            try { await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unknown alerts stream", CancellationToken.None).ConfigureAwait(false); } catch { }
            socket.Dispose();
            return;
        }
        AlertsStreamSocket client = new() { Socket = socket };
        Guid clientId = Guid.NewGuid();
        entry.Clients[clientId] = client;
        byte[] buffer = new byte[1024];
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        finally
        {
            entry.Clients.TryRemove(clientId, out _);
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "alerts-stream-end", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
        }
    }

    private void PushAlertToStreams(AlertEventDto alert)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new ServerEventEnvelope(
            "alert",
            Message: alert.Message,
            AlertKind: alert.Kind,
            Channel: alert.Channel,
            Name: alert.Name,
            Provider: alert.Provider,
            Ok: alert.Ok,
            Detail: alert.Detail,
            OccurredAt: alert.OccurredAt), ApiJson.Options);

        foreach (AlertsStreamEntry entry in _alertsStreams.Values)
        {
            foreach (AlertsStreamSocket client in entry.Clients.Values)
                _ = SendAlertFrameAsync(client, payload);
        }
    }

    private static async Task SendAlertFrameAsync(AlertsStreamSocket client, byte[] payload)
    {
        try
        {
            await client.SendGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (client.Socket.State == WebSocketState.Open)
                    await client.Socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                client.SendGate.Release();
            }
        }
        catch
        {
            // 连接断开由接收循环或下次清理回收。
        }
    }

    private void CloseAlertsStreamsForOwner(string ownerId)
    {
        foreach ((string streamId, AlertsStreamEntry entry) in _alertsStreams)
        {
            if (!string.Equals(entry.OwnerId, ownerId, StringComparison.Ordinal)) continue;
            if (!_alertsStreams.TryRemove(streamId, out AlertsStreamEntry? removed)) continue;
            foreach (AlertsStreamSocket client in removed.Clients.Values)
                _ = CloseSocketQuietlyAsync(client.Socket);
        }
    }

    private static async Task CloseSocketQuietlyAsync(WebSocket socket)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "lease-released", CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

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

    public void PublishSnapshot() => PublishStateToActiveOwners();

    public RunAcceptedDto StartRun(ScriptRunRequestDto request) => StartRun(request, null);

    public RunAcceptedDto StartRun(ScriptRunRequestDto request, string? ownerId)
    {
        if (ownerId != null && !Leases.IsActive(ownerId))
            throw new ApiException(409, ApiErrorCodes.OwnerExpired, "owner 租约不存在或已过期，无法启动脚本");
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
        if (!string.IsNullOrWhiteSpace(parsed.ProjectPath))
            _lastScriptDirectory = Path.GetFullPath(parsed.ProjectPath);
        else if (!string.IsNullOrWhiteSpace(parsed.FilePath))
            _lastScriptDirectory = Path.GetDirectoryName(Path.GetFullPath(parsed.FilePath));

        ScriptStartResult result;
        try
        {
            result = Scripts.Start(parsed, ownerId);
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
                Dictionary<string, object?> details = new()
                {
                    ["runId"] = result.BusyRunId,
                    ["currentRunId"] = result.BusyRunId,
                    ["heldBy"] = Scripts.Snapshot.OwnerId,
                };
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
        PublishSnapshot();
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

    private ScriptStateDto ScriptState(string? ownerId)
    {
        ScriptRunStateSnapshot s = Scripts.Snapshot;
        if (!string.IsNullOrEmpty(ownerId))
        {
            if (!string.Equals(s.OwnerId, ownerId, StringComparison.Ordinal))
                return s.State == "running"
                    ? new ScriptStateDto("running", null, null, null, false, null, s.OwnerId)
                    : new ScriptStateDto("idle", null, null, null, false, null, null);
        }
        ScriptLastResultDto? last = s.LastResult is { } r
            ? new ScriptLastResultDto(r.RunId, r.Outcome, r.ErrorCode, r.ElapsedMs, r.Cleanup, r.DiagnosticPath)
            : null;
        return new ScriptStateDto(s.State, s.RunId, s.Name, s.StartedAt, s.StopRequested, last, s.OwnerId);
    }

    private void OnScriptChanged()
    {
        ScriptRunStateSnapshot snapshot = Scripts.Snapshot;
        PublishOwnerState(snapshot.OwnerId);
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

    private string? AutoConnectForScriptOwner(string? ownerId, CancellationToken token)
    {
        if (string.IsNullOrEmpty(ownerId)) return null;
        if (!Leases.IsActive(ownerId))
            throw new ControllerOperationException("owner-expired", "owner 租约已失效，无法为脚本连接单片机");

        McuSession session = GetOrCreateOwnerMcu(ownerId);
        try
        {
            if (session.IsMockConnected) return "mock";
            if (session.Controller.InputConnected) return session.State().Endpoint;
            string? port = session.AutoConnectReserved(token);
            token.ThrowIfCancellationRequested();
            if (port != null && !Leases.IsActive(ownerId))
            {
                try { session.Disconnect(); } catch { }
                throw new ControllerOperationException("owner-expired", "单片机自动连接期间 owner 租约已失效");
            }
            return port;
        }
        catch (ApiException ex) when (ex.ErrorCode == ApiErrorCodes.DeviceBusy)
        {
            throw new ControllerOperationException("Busy", ex.Message);
        }
        finally { PublishOwnerState(ownerId); }
    }

    private FrameHub? ResolveScriptFrameHub(string? ownerId) => GetOwnerCaptureHub(ownerId);

    private IControllerSession ResolveControllerForScriptOwner(string? ownerId) =>
        !string.IsNullOrEmpty(ownerId) ? GetOrCreateOwnerMcu(ownerId).Controller : _fallbackScriptController;

    private IDisposable? ReserveInputForScriptOwner(string? ownerId)
    {
        if (string.IsNullOrEmpty(ownerId)) return null;
        if (!Leases.IsActive(ownerId))
            throw new ControllerOperationException("owner-expired", "owner 租约已失效，无法预留脚本输入");
        return GetOrCreateOwnerMcu(ownerId).ReserveScriptInput();
    }

    private bool IsMcuConnectedForScriptOwner(string? ownerId) =>
        !string.IsNullOrEmpty(ownerId)
        && _mcuByOwner.TryGetValue(ownerId, out McuSession? session)
        && session.Controller.InputConnected;

    private bool IsMockMcuForScriptOwner(string? ownerId) =>
        !string.IsNullOrEmpty(ownerId)
        && _mcuByOwner.TryGetValue(ownerId, out McuSession? session)
        && session.IsMockConnected;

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
        Leases.Released -= OnLeaseReleased;
        Alerts.AlertDispatched -= OnAlertDispatched;
        Pad.Changed -= PublishStateToActiveOwners;
        Scripts.StateChanged -= OnScriptChanged;

        foreach (AlertsStreamEntry entry in _alertsStreams.Values)
            foreach (AlertsStreamSocket client in entry.Clients.Values)
                try { client.Socket.Dispose(); } catch { }
        _alertsStreams.Clear();
        Leases.Dispose();
        Audio.Dispose();

        foreach (CaptureSession session in _captureByOwner.Values.ToArray())
        {
            FrameHub hub = session.Frames;
            try { session.Dispose(); } catch { }
            try { hub.Dispose(); } catch { }
        }
        _captureByOwner.Clear();

        foreach (McuSession session in _mcuByOwner.Values.ToArray())
        {
            try { session.Disconnect(); } catch { }
            try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            try { session.Controller.Dispose(); } catch { }
        }
        _mcuByOwner.Clear();

        try
        {
            Scripts.Stop();
            await Scripts.WaitForIdleAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch { }
        Pad.Dispose();
        try { _fallbackScriptController.Dispose(); } catch { }
        if (_audio != null)
        {
            try { await _audio.DisconnectAsync().ConfigureAwait(false); } catch { }
            _audio.Dispose();
        }
        Recognition.Dispose();
        Alerts.Dispose();
        Events.Dispose();
        Log.Dispose();
    }
}