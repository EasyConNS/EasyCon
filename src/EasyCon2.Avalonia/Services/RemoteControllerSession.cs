#nullable enable
using EasyCon.Client;
using EasyCon.Core;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyDevice;
using EasyScript;
using System.Threading.Channels;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 前台 UI 使用的远程控制会话：状态读自 server 快照，手动输入经 pad WebSocket 交给 server，
/// 旧版 MCU/ESP/录制动作经 <c>/api/v1/devices/mcu/command</c>。不持有真实设备，也不申请运行租约。
/// </summary>
public sealed class RemoteControllerSession : IControllerDevice
{
    private readonly ConnectedServer _server;
    private readonly ILogService _log;
    private readonly PadConnection _pad;
    private readonly bool _ownsPad;
    private readonly RemotePadCommandChannel? _commands;
    private readonly Channel<PadFrameDto> _frames;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writer;
    private readonly object _reportGate = new();
    private readonly SwitchReport _report = new();

    public RemoteControllerSession(ConnectedServer server, ILogService log, RemotePadCommandChannel? commands = null)
        : this(server, log, commands, null)
    {
    }

    public RemoteControllerSession(ConnectedServer server, ILogService log, RemotePadCommandChannel? commands, PadConnection? sharedPad)
    {
        _server = server;
        _log = log;
        _commands = commands;
        _ownsPad = sharedPad == null;
        _pad = sharedPad ?? new PadConnection(server, "ui");
        _frames = Channel.CreateBounded<PadFrameDto>(new BoundedChannelOptions(512)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _writer = Task.Run(WriteLoopAsync);
    }

    internal PadConnection InputPad => _pad;

    private McuStateDto? Mcu => _server.Snapshot?.Mcu;

    public bool InputConnected => Mcu?.Connected ?? false;
    public bool SupportsLegacyCommands => Mcu?.SupportsLegacyCommands ?? true;
    public string? FirmwareName => Mcu?.FirmwareName;
    public string? FirmwareVersion => Mcu?.FirmwareVersion;
    public bool? ConsoleConnected => Mcu?.ConsoleConnected;
    public string? LastConnectionError => Mcu?.LastError;
    public string? InputEndpoint => Mcu?.Endpoint;
    public long InputEpoch => Mcu?.ConnectionEpoch ?? 0;
    public long ConnectionEpoch => Mcu?.ConnectionEpoch ?? 0;
    public bool ControllerConnected => InputConnected;
    public bool IsConnected() => InputConnected;
    public bool CanAcceptManualInput => InputConnected && (_server.Snapshot?.Script?.State ?? "idle") != "running";

    public SwitchReport GetReport()
    {
        lock (_reportGate)
            return (SwitchReport)_report.Clone();
    }

    public IPadInput CreatePad() => new RemotePadInput(this);

    /// <summary>手柄控制抽象的命令通道：允许的指令走 HTTP，其余走手柄 WS 命令帧（失败返回 Ok=false 并记日志）。</summary>
    public async Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
    {
        try
        {
            if (_commands != null)
                return await _commands.SendAsync(request, token).ConfigureAwait(false);
            return await _server.McuCommandAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string detail = ex is ServerApiException api && RemotePadCommandChannel.IsBusyCode(api.Code)
                ? RemotePadCommandChannel.BusyText()
                : "设备命令未完成";
            _log.AddLog($"设备操作失败: {detail}");
            return new DeviceCommandResultDto(false, null, null);
        }
    }

    public void Down(ECKey key)
    {
        lock (_reportGate) key.Down(_report);
        PostKey(key.KeyCode, true);
    }

    public void Up(ECKey key)
    {
        lock (_reportGate) key.Up(_report);
        PostKey(key.KeyCode, false);
    }

    public void LeftDirection(DirectionKey key, bool down)
    {
        lock (_reportGate) ApplyDirection(_report, key, down, left: true);
        Post(new PadFrameDto("direction", Down: down, Side: "left", Direction: key.ToString()));
    }

    public void RightDirection(DirectionKey key, bool down)
    {
        lock (_reportGate) ApplyDirection(_report, key, down, left: false);
        Post(new PadFrameDto("direction", Down: down, Side: "right", Direction: key.ToString()));
    }

    public void HatDirection(DirectionKey key, bool down)
    {
        lock (_reportGate)
        {
            if (down) _report.HAT = (byte)ToHat(key);
        }
        Post(new PadFrameDto("hat", Down: down, Direction: key.ToString()));
    }

    public void ApplyReport(SwitchReport report)
    {
        lock (_reportGate) CopyReport(report, _report);
        Post(new PadFrameDto("report", Report: ToDto(_report)));
    }

    public void Reset()
    {
        lock (_reportGate) _report.Reset();
        Post(new PadFrameDto("reset"));
    }

    public bool UnPair() => Exec(new DeviceCommandRequest("unpair")).Ok;

    public bool ChangeAmiiboIndex(byte index) => Exec(new DeviceCommandRequest("change-amiibo-index", Index: index)).Ok;

    public bool ChangeControllerMode(byte mode) => Exec(new DeviceCommandRequest("change-controller-mode", Value: mode)).Ok;

    public bool ChangeControllerColor(byte[] color) => Exec(new DeviceCommandRequest("change-controller-color", Bytes: color)).Ok;

    public bool SaveAmiibo(byte index, byte[] data) => Exec(new DeviceCommandRequest("save-amiibo", Index: index, Bytes: data)).Ok;

    public void Dispose()
    {
        _cts.Cancel();
        _frames.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
        if (_ownsPad)
        {
            try { _pad.CloseAsync().Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
        _cts.Dispose();
    }

    // ── 供 RemotePadInput 使用 ──────────────────────────────

    internal void PressPulse(GamePadKey key, int duration, CancellationToken token)
    {
        ECKey ec = key.ToECKey();
        PressButtons(key);
        try
        {
            if (duration > 0)
                Task.Delay(duration, token).GetAwaiter().GetResult();
        }
        finally
        {
            ReleaseButtons(key);
        }
    }

    internal void PressButtons(GamePadKey key)
    {
        ECKey ec = key.ToECKey();
        lock (_reportGate) ec.Down(_report);
        PostKey(ec.KeyCode, true);
    }

    internal void ReleaseButtons(GamePadKey key)
    {
        ECKey ec = key.ToECKey();
        lock (_reportGate) ec.Up(_report);
        PostKey(ec.KeyCode, false);
    }

    internal void SetStick(GamePadKey key, byte x, byte y)
    {
        lock (_reportGate)
        {
            if (key is GamePadKey.LS) { _report.LX = x; _report.LY = y; }
            else if (key is GamePadKey.RS) { _report.RX = x; _report.RY = y; }
            Post(new PadFrameDto("report", Report: ToDto(_report)));
        }
    }

    internal void PulseStick(GamePadKey key, byte x, byte y, int duration, CancellationToken token)
    {
        SetStick(key, x, y);
        try
        {
            if (duration > 0)
                Task.Delay(duration, token).GetAwaiter().GetResult();
        }
        finally
        {
            SetStick(key, SwitchStick.STICK_CENTER, SwitchStick.STICK_CENTER);
        }
    }

    internal bool ChangeAmiibo(uint index) => ChangeAmiiboIndex((byte)(index & 0x0F));

    private void PostKey(int keyCode, bool down) => Post(new PadFrameDto("key", KeyCode: keyCode, Down: down));

    private void Post(PadFrameDto frame) => _frames.Writer.TryWrite(frame);

    private DeviceCommandResultDto Exec(DeviceCommandRequest request)
    {
        try { return _server.McuCommandAsync(request).GetAwaiter().GetResult(); }
        catch (ServerApiException ex)
        {
            _log.AddLog($"设备操作失败: {ex.Message}");
            return new DeviceCommandResultDto(false, null, null);
        }
        catch (Exception ex)
        {
            _log.AddLog($"设备操作失败: {ex.Message}");
            return new DeviceCommandResultDto(false, null, null);
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (PadFrameDto frame in _frames.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                try { await _pad.SendAsync(frame, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* server 暂不可用：丢弃本帧，下一帧再触发重连 */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static PadReportDto ToDto(SwitchReport report) =>
        new(report.Button, report.HAT, report.LX, report.LY, report.RX, report.RY);

    private static void CopyReport(SwitchReport from, SwitchReport to)
    {
        to.Button = from.Button;
        to.HAT = from.HAT;
        to.LX = from.LX;
        to.LY = from.LY;
        to.RX = from.RX;
        to.RY = from.RY;
    }

    private static SwitchHAT ToHat(DirectionKey key)
    {
        bool up = key.HasFlag(DirectionKey.Up);
        bool down = key.HasFlag(DirectionKey.Down);
        bool left = key.HasFlag(DirectionKey.Left);
        bool right = key.HasFlag(DirectionKey.Right);
        if (up && left) return SwitchHAT.TOP_LEFT;
        if (up && right) return SwitchHAT.TOP_RIGHT;
        if (down && left) return SwitchHAT.BOTTOM_LEFT;
        if (down && right) return SwitchHAT.BOTTOM_RIGHT;
        if (up) return SwitchHAT.TOP;
        if (down) return SwitchHAT.BOTTOM;
        if (left) return SwitchHAT.LEFT;
        if (right) return SwitchHAT.RIGHT;
        return SwitchHAT.CENTER;
    }

    private static void ApplyDirection(SwitchReport report, DirectionKey key, bool down, bool left)
    {
        byte center = SwitchStick.STICK_CENTER;
        if (left)
        {
            if (key.HasFlag(DirectionKey.Up)) report.LY = down ? (byte)0 : center;
            if (key.HasFlag(DirectionKey.Down)) report.LY = down ? (byte)255 : center;
            if (key.HasFlag(DirectionKey.Left)) report.LX = down ? (byte)0 : center;
            if (key.HasFlag(DirectionKey.Right)) report.LX = down ? (byte)255 : center;
        }
        else
        {
            if (key.HasFlag(DirectionKey.Up)) report.RY = down ? (byte)0 : center;
            if (key.HasFlag(DirectionKey.Down)) report.RY = down ? (byte)255 : center;
            if (key.HasFlag(DirectionKey.Left)) report.RX = down ? (byte)0 : center;
            if (key.HasFlag(DirectionKey.Right)) report.RX = down ? (byte)255 : center;
        }
    }
}

/// <summary>前台 IPadInput：按键/摇杆/脉冲经 pad WebSocket 发给 server，由 server 写入真实控制器。</summary>
public sealed class RemotePadInput(RemoteControllerSession owner) : IPadInput
{
    public void ClickButtons(GamePadKey key, int duration, CancellationToken token) =>
        owner.PressPulse(key, duration, token);

    public void PressButtons(GamePadKey key) => owner.PressButtons(key);

    public void ReleaseButtons(GamePadKey key) => owner.ReleaseButtons(key);

    public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken token) =>
        owner.PulseStick(key, x, y, duration, token);

    public void SetStick(GamePadKey key, byte x, byte y) => owner.SetStick(key, x, y);

    public void ChangeAmiibo(uint index) => owner.ChangeAmiibo(index);
}