#nullable enable

using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyDevice;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>
/// 远程手柄会话：UI 建立 pad 会话并经 WebSocket 上报按键/摇杆/方向/整包；服务端按与本地
/// 输入相同的 <see cref="IControllerSession"/> 手动输入路径应用到设备。会话在脚本运行占用输入时
/// 或串口正在执行命令时以 Busy 拒绝，不补发过期输入。
/// </summary>
public sealed class PadSessionManager : IDisposable
{
    private readonly IControllerSession _controller;
    private readonly ServerLogService _log;
    private readonly McuCommandQueue _commands;
    private readonly ConcurrentDictionary<string, PadSessionState> _sessions = new();

    public event Action? Changed;

    internal PadSessionManager(IControllerSession controller, ServerLogService log, McuCommandQueue commands)
    {
        _controller = controller;
        _log = log;
        _commands = commands;
    }

    private sealed class PadSessionState
    {
        public required string Id { get; init; }
        public string? SourceId { get; init; }
        public WebSocket? Socket { get; set; }
        public CancellationTokenSource? Cts { get; set; }
    }

    public PadSessionDto Create(PadSessionRequest? request)
    {
        string id = Guid.NewGuid().ToString("N");
        string source = string.IsNullOrWhiteSpace(request?.SourceId) ? "ui" : request!.SourceId!.Trim();
        _sessions[id] = new PadSessionState { Id = id, SourceId = source };
        Notify();
        return new PadSessionDto(id, $"{ApiRoutes.PadSessions}/{id}/ws");
    }

    public PadStateDto State()
    {
        PadSessionState[] active = _sessions.Values.Where(s => s.Socket is { State: WebSocketState.Open }).ToArray();
        return new PadStateDto(active.Length > 0, active.FirstOrDefault()?.SourceId, _sessions.Count);
    }

    public bool Contains(string id) => _sessions.ContainsKey(id);

    public bool Remove(string id)
    {
        if (!_sessions.TryRemove(id, out PadSessionState? session)) return false;
        try
        {
            session.Cts?.Cancel();
        }
        catch (ObjectDisposedException) { }
        Notify();
        return true;
    }

    public bool TryAttach(string id, WebSocket socket, CancellationToken token)
    {
        if (!_sessions.TryGetValue(id, out PadSessionState? session)) return false;
        lock (session)
        {
            if (session.Socket != null) return false;
            session.Socket = socket;
            session.Cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        }
        Notify();
        return true;
    }

    public async Task HandleSocketAsync(string id, WebSocket socket, CancellationToken token)
    {
        if (!_sessions.TryGetValue(id, out PadSessionState? session) || !TryAttach(id, socket, token))
        {
            try { await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "unknown or already attached pad session", CancellationToken.None); }
            catch { }
            return;
        }
        byte[] buffer = new byte[64 * 1024];
        using MemoryStream message = new();
        bool busyReported = false;
        try
        {
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (result.MessageType != WebSocketMessageType.Text)
                    continue;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                try
                {
                    HandleFrame(text);
                    busyReported = false;
                }
                catch (ControllerOperationException ex) when (ex.ErrorCode == "Busy")
                {
                    // 旧客户端只发送不读取；同一段连续拒绝仅回报一次，避免回压阻塞输入。
                    if (busyReported) continue;
                    busyReported = true;
                    byte[] error = JsonSerializer.SerializeToUtf8Bytes(new ApiErrorEnvelope(new(ApiErrorCodes.DeviceBusy, ex.Message)), ApiJson.Options);
                    await socket.SendAsync(error, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            _sessions.TryRemove(id, out _);
            Notify();
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None);
            }
            catch { }
        }
    }

    public void HandleFrame(string text)
    {
        PadFrameDto? frame;
        try
        {
            frame = JsonSerializer.Deserialize<PadFrameDto>(text, ApiJson.Options);
        }
        catch (JsonException)
        {
            _log.AddLog("手柄输入帧不是合法 JSON，已忽略");
            return;
        }
        if (frame == null)
        {
            _log.AddLog("手柄输入帧为空，已忽略");
            return;
        }
        try
        {
            _commands.PostManual(() =>
            {
                if (!_controller.CanAcceptManualInput)
                    throw new ControllerOperationException("Busy", "手柄正被占用或尚未连接");
                Apply(frame);
            });
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode != "Busy")
        {
            _log.AddLog($"手柄输入未被接受: {ex.Message}");
        }
        catch (ApiException ex)
        {
            _log.AddLog($"手柄输入帧无效: {ex.Message}");
        }
    }

    private void Apply(PadFrameDto frame)
    {
        switch (frame.Type)
        {
            case "key":
                if (frame.KeyCode is not int code || frame.Down is not bool keyDown)
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "key 帧缺少 keyCode 或 down");
                ECKey key = ResolveKey(code);
                if (keyDown) _controller.Down(key);
                else _controller.Up(key);
                break;
            case "direction":
                if (frame.Side is not ("left" or "right") || frame.Down is not bool dirDown ||
                    !TryParseDirection(frame.Direction, out DirectionKey direction))
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "direction 帧参数无效");
                if (frame.Side == "left") _controller.LeftDirection(direction, dirDown);
                else _controller.RightDirection(direction, dirDown);
                break;
            case "hat":
                if (frame.Down is not bool hatDown || !TryParseDirection(frame.Direction, out DirectionKey hat))
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "hat 帧参数无效");
                _controller.HatDirection(hat, hatDown);
                break;
            case "report":
                if (frame.Report is not { } report)
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "report 帧缺少 report");
                SwitchReport value = new()
                {
                    Button = (ushort)report.Button,
                    HAT = (byte)report.Hat,
                    LX = (byte)report.Lx,
                    LY = (byte)report.Ly,
                    RX = (byte)report.Rx,
                    RY = (byte)report.Ry,
                };
                _controller.ApplyReport(value);
                break;
            case "reset":
                _controller.Reset();
                break;
            default:
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的 pad 帧类型: {frame.Type}");
        }
    }

    private static ECKey ResolveKey(int code)
    {
        if (code == 32) return ECKeyUtil.LStick(SwitchStick.STICK_CENTER, SwitchStick.STICK_CENTER);
        if (code == 33) return ECKeyUtil.RStick(SwitchStick.STICK_CENTER, SwitchStick.STICK_CENTER);
        if ((code & 0x10) != 0)
        {
            int hat = code & 0x0f;
            if (hat > (int)SwitchHAT.CENTER)
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的 HAT 按键码: {code}");
            return ECKeyUtil.HAT((SwitchHAT)hat);
        }
        if (code < 0 || code >= 16)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的按键码: {code}");
        return ECKeyUtil.Button((SwitchButton)(1 << code));
    }

    private static bool TryParseDirection(string? direction, out DirectionKey key)
    {
        key = DirectionKey.None;
        return !string.IsNullOrWhiteSpace(direction) &&
               Enum.TryParse(direction, ignoreCase: true, out key) &&
               key != DirectionKey.None;
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        foreach (string id in _sessions.Keys.ToArray())
            Remove(id);
    }
}