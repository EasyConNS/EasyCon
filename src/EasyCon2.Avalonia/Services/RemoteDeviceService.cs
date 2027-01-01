#nullable enable
using EasyCon.Client;
using EasyCon.Core.Services;
using EasyCon.Protocol;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 前台 UI 的设备服务：状态读自 server 快照，连接/断开命令经 HTTP 发给 server。
/// 日志由 SSE 追加到本地 <see cref="ILogService"/>，不在此处重复写。
/// </summary>
public sealed class RemoteDeviceService : IDeviceService, IDisposable
{
    private readonly ConnectedServer _server;
    private readonly ILogService _log;
    private readonly PadConnection _pad;
    private readonly RemoteControllerSession _session;
    private readonly RemotePadCommandChannel _commands;
    private bool _showDebug;
    private bool _seen;
    private bool _lastConnected;
    private string? _lastEndpoint;
    private long _lastEpoch;
    private string? _lastError;

    public RemoteDeviceService(ConnectedServer server, ILogService log)
    {
        _server = server;
        _log = log;
        // 服务端每 owner 只允许一条 pad WebSocket，手动输入、画板与设备命令必须复用同一连接。
        _pad = new PadConnection(server, "ui");
        _commands = new RemotePadCommandChannel(server, _pad);
        _session = new RemoteControllerSession(server, log, _commands, _pad);
        _server.SnapshotChanged += OnSnapshot;
        _server.StateChanged += OnStateChanged;
    }

    public PadConnection SharedPad => _pad;

    internal RemotePadCommandChannel Commands => _commands;

    public bool IsConnected => _server.Snapshot?.Mcu?.Connected ?? false;
    public string? ActiveEndpoint => _server.Snapshot?.Mcu?.Endpoint;
    public bool SupportsLegacyCommands => _server.Snapshot?.Mcu?.SupportsLegacyCommands ?? true;

    public bool ShowDebugInfo
    {
        get => _showDebug;
        set
        {
            if (_showDebug == value) return;
            _showDebug = value;
            _ = Task.Run(PushDebugAsync);
        }
    }

    public event Action? ConnectionLost;
    public event Action? ConnectionStateChanged;

    public string[] GetAvailablePorts()
    {
        // server 尚未就绪时静默返回空列表，避免启动竞态刷出 Connection refused；
        // 连接建立后由 ConnectionStateChanged 触发重新枚举。
        if (!_server.IsConnected) return [];
        try { return [.. _server.GetMcuPortsAsync().GetAwaiter().GetResult().Ports]; }
        catch (Exception ex)
        {
            _log.AddLog($"无法枚举串口: {ex.Message}");
            return [];
        }
    }

    public bool TryConnect(string port)
    {
        try
        {
            _server.ConnectMcuAsync(port).GetAwaiter().GetResult();
            return IsConnected;
        }
        catch (ServerApiException ex) when (ex.Code != ApiErrorCodes.DeviceBusy)
        {
            // 服务端已记录失败日志（经 SSE 到达），不在此处重复写。
            return false;
        }
        catch (Exception ex)
        {
            // 传输层失败（服务端不可达）没有服务端日志，仍需本地记录。
            _log.AddLog($"单片机连接失败: {ex.Message}");
            return false;
        }
    }

    public string? AutoConnect()
    {
        try
        {
            _server.ConnectMcuAsync("auto").GetAwaiter().GetResult();
            return _server.Snapshot?.Mcu is { Connected: true } mcu ? mcu.Endpoint : null;
        }
        catch (ServerApiException ex) when (ex.Code != ApiErrorCodes.DeviceBusy)
        {
            // 服务端已记录失败汇总日志（经 SSE 到达），不在此处重复写。
            return null;
        }
        catch (Exception ex)
        {
            // 传输层失败（服务端不可达）没有服务端日志，仍需本地记录。
            _log.AddLog($"自动连接单片机失败: {ex.Message}");
            return null;
        }
    }

    public void Disconnect()
    {
        try { _server.DisconnectMcuAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.AddLog($"断开单片机失败: {ex.Message}"); }
    }

    public IControllerDevice GetDevice() => _session;

    public void Reset()
    {
        try { _commands.SendAsync(new DeviceCommandRequest("reset")).GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.AddLog($"释放按键失败: {ex.Message}"); }
    }

    public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default) =>
        _commands.SendAsync(request, token);

    public bool UnPair() =>
        Command(new DeviceCommandRequest("unpair")).Ok;

    private DeviceCommandResultDto Command(DeviceCommandRequest request)
    {
        try { return _server.McuCommandAsync(request).GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            _log.AddLog($"设备操作失败: {ex.Message}");
            return new DeviceCommandResultDto(false, null, null);
        }
    }

    private async Task PushDebugAsync()
    {
        if (!_server.IsConnected) return;
        try { await _server.SetMcuDebugAsync(_showDebug).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private void OnStateChanged(ServerConnectionState state)
    {
        if (state == ServerConnectionState.Connected)
        {
            _ = Task.Run(PushDebugAsync);
        }
        // 服务连接状态任何变化都重新枚举：断开时下拉框应清空，就绪（含重连）时重新填充。
        ConnectionStateChanged?.Invoke();
    }

    private void OnSnapshot(ServerSnapshotDto snapshot)
    {
        McuStateDto mcu = snapshot.Mcu;
        bool connected = mcu.Connected;
        bool lost = _seen && _lastConnected && !connected;
        bool changed = !_seen
            || _lastConnected != connected
            || _lastEndpoint != mcu.Endpoint
            || _lastEpoch != mcu.ConnectionEpoch
            || _lastError != mcu.LastError;
        _seen = true;
        _lastConnected = connected;
        _lastEndpoint = mcu.Endpoint;
        _lastEpoch = mcu.ConnectionEpoch;
        _lastError = mcu.LastError;
        if (!changed) return;
        if (lost) ConnectionLost?.Invoke();
        ConnectionStateChanged?.Invoke();
    }

    public void Dispose()
    {
        _server.SnapshotChanged -= OnSnapshot;
        _server.StateChanged -= OnStateChanged;
        _session.Dispose();
        _commands.Dispose();
        try { _pad.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
    }
}