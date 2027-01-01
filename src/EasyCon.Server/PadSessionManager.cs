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
/// 远程手柄会话：UI 建立 pad 会话并经 WebSocket 上报按键/摇杆/方向/整包或 owner 绑定的命令帧。
/// 会话绑定创建时的 owner；帧内 ownerId 与握手 owner 冗余校验，脚本运行期间其他 owner 的输入与命令被拒绝。
/// </summary>
public sealed class PadSessionManager : IDisposable
{
    private const int MaxMessageBytes = 8 * 1024 * 1024;
    private const int FlashChunkBytes = 4096;
    internal static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, ServerLogService> _logForOwner;
    private readonly Func<string, (IControllerSession? Controller, McuCommandQueue? Commands)> _mcuForOwner;
    private readonly PadOwnerBridge? _bridge;
    private readonly ConcurrentDictionary<string, PadSessionState> _sessions = new();
    private readonly object _createGate = new();

    public event Action? Changed;

    internal PadSessionManager(IControllerSession controller, ServerLogService log, McuCommandQueue commands, PadOwnerBridge? bridge = null)
        : this(_ => (controller, commands), log, bridge)
    {
    }

    internal PadSessionManager(Func<string, (IControllerSession? Controller, McuCommandQueue? Commands)> mcuForOwner,
        ServerLogService log, PadOwnerBridge? bridge = null, Func<string, ServerLogService>? logForOwner = null)
    {
        _logForOwner = logForOwner ?? (_ => log);
        _mcuForOwner = mcuForOwner;
        _bridge = bridge;
    }

    private sealed class PadSessionState
    {
        public required string Id { get; init; }
        public string? SourceId { get; init; }
        public string OwnerId { get; init; } = "";
        public string InputSessionId { get; } = Guid.NewGuid().ToString("N");
        public WebSocket? Socket { get; set; }
        public CancellationTokenSource? Cts { get; set; }
        public long LastActivityTicks = DateTime.UtcNow.Ticks;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        public SemaphoreSlim CmdGate { get; } = new(1, 1);
        public object FlashGate { get; } = new();
        public SortedDictionary<int, byte[]> FlashChunks { get; } = new();
        public int FlashNextSeq;
        public int? FlashTotalChunks;
        public int FlashReceivedBytes;

        public void TouchActivity() => Interlocked.Exchange(ref LastActivityTicks, DateTime.UtcNow.Ticks);

        public bool IsIdle(TimeSpan timeout) => DateTime.UtcNow.Ticks - Interlocked.Read(ref LastActivityTicks) > timeout.Ticks;
    }

    /// <summary>每租约单例：同一 owner 重复创建返回既有会话（get-or-create），绝不产生第二个手柄会话。</summary>
    public PadSessionDto Create(PadSessionRequest? request, string ownerId = "")
    {
        string owner = ownerId ?? "";
        string source = string.IsNullOrWhiteSpace(request?.SourceId) ? "ui" : request!.SourceId!.Trim();
        lock (_createGate)
        {
            PadSessionState? existing = _sessions.Values.FirstOrDefault(s => s.OwnerId == owner);
            if (existing != null)
                return new PadSessionDto(existing.Id, ApiRoutes.PadCurrentWs);
            string id = Guid.NewGuid().ToString("N");
            _sessions[id] = new PadSessionState { Id = id, SourceId = source, OwnerId = owner };
            Notify();
            return new PadSessionDto(id, ApiRoutes.PadCurrentWs);
        }
    }

    /// <summary>按 owner 头推导其唯一手柄会话 ID（每租约单例）；无会话返回 false。</summary>
    public bool TryGetIdForOwner(string ownerId, out string id)
    {
        string owner = ownerId ?? "";
        PadSessionState? session = _sessions.Values.FirstOrDefault(s => s.OwnerId == owner);
        if (session != null)
        {
            id = session.Id;
            return true;
        }
        id = "";
        return false;
    }

    public bool TryGetOwner(string id, out string ownerId)
    {
        if (_sessions.TryGetValue(id, out PadSessionState? session))
        {
            ownerId = session.OwnerId;
            return true;
        }
        ownerId = "";
        return false;
    }

    public string[] GetSessionIdsForOwner(string ownerId) =>
        _sessions.Values.Where(s => s.OwnerId == (ownerId ?? "")).Select(s => s.Id).ToArray();

    /// <summary>仅返回指定 owner 的手柄会话统计，绝不聚合其他 owner 或全局手柄状态。</summary>
    public PadStateDto State(string? ownerId = null)
    {
        string expectedOwner = ownerId ?? "";
        PadSessionState[] own = _sessions.Values.Where(s => s.OwnerId == expectedOwner).ToArray();
        PadSessionState[] active = own.Where(s => s.Socket is { State: WebSocketState.Open }).ToArray();
        return new PadStateDto(active.Length > 0, active.FirstOrDefault()?.SourceId, own.Length);
    }

    public bool Contains(string id) => _sessions.ContainsKey(id);

    public bool Remove(string id)
    {
        if (!_sessions.TryRemove(id, out PadSessionState? session)) return false;
        CancelSession(session);
        SafeReleaseManualInput(session.OwnerId);
        Notify();
        return true;
    }

    public int RemoveByOwner(string ownerId)
    {
        string[] ids = GetSessionIdsForOwner(ownerId);
        int removed = 0;
        foreach (string id in ids)
        {
            if (Remove(id)) removed++;
        }
        SafeReleaseManualInput(ownerId);
        return removed;
    }

    public bool TryAttach(string id, WebSocket socket, CancellationToken token)
    {
        if (!_sessions.TryGetValue(id, out PadSessionState? session)) return false;
        lock (session)
        {
            if (session.Socket != null) return false;
            session.Socket = socket;
            session.Cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            session.TouchActivity();
        }
        Notify();
        return true;
    }

    public async Task HandleSocketAsync(string id, WebSocket socket, CancellationToken token, string? expectedOwnerId = null)
    {
        if (!_sessions.TryGetValue(id, out PadSessionState? session) ||
            (expectedOwnerId != null && session.OwnerId != expectedOwnerId) ||
            !TryAttach(id, socket, token) ||
            session.Cts == null)
        {
            await CloseSocketAsync(socket, WebSocketCloseStatus.PolicyViolation, "unknown or unauthorized pad session").ConfigureAwait(false);
            return;
        }

        CancellationToken sessionToken = session.Cts.Token;
        CancellationTokenSource watchdogStop = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        Task watchdog = Task.Run(() => WatchdogAsync(id, session, socket, watchdogStop.Token));
        byte[] buffer = new byte[64 * 1024];
        using MemoryStream message = new();
        bool discardMessage = false;
        bool busyReported = false;
        try
        {
            while (socket.State == WebSocketState.Open && !sessionToken.IsCancellationRequested)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), sessionToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                session.TouchActivity();
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    if (result.EndOfMessage) message.SetLength(0);
                    continue;
                }
                if (discardMessage)
                {
                    if (result.EndOfMessage) discardMessage = false;
                    continue;
                }
                if (message.Length + result.Count > MaxMessageBytes)
                {
                    message.SetLength(0);
                    discardMessage = !result.EndOfMessage;
                    continue;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                (bool busy, string? busyMessage) = await ProcessSocketFrameAsync(session, text).ConfigureAwait(false);
                if (busy)
                {
                    if (!busyReported)
                    {
                        busyReported = true;
                        await SendJsonAsync(session, new ApiErrorEnvelope(new ApiError(ApiErrorCodes.DeviceBusy, busyMessage ?? "手柄正被占用"))).ConfigureAwait(false);
                    }
                }
                else
                {
                    busyReported = false;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { watchdogStop.Cancel(); } catch (ObjectDisposedException) { }
            try { await watchdog.ConfigureAwait(false); } catch { }
            watchdogStop.Dispose();
            _sessions.TryRemove(new KeyValuePair<string, PadSessionState>(id, session));
            SafeReleaseManualInput(session.OwnerId);
            try { session.Cts?.Cancel(); } catch { }
            await CloseSocketAsync(socket, WebSocketCloseStatus.NormalClosure, "closed").ConfigureAwait(false);
            Notify();
            try { session.Cts?.Dispose(); } catch { }
        }
    }

    private async Task WatchdogAsync(string id, PadSessionState session, WebSocket socket, CancellationToken stopToken)
    {
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stopToken).ConfigureAwait(false);
                if (socket.State != WebSocketState.Open) return;
                if (!_sessions.TryGetValue(id, out PadSessionState? current) || !ReferenceEquals(current, session)) return;
                if (!session.IsIdle(SessionIdleTimeout)) continue;

                _sessions.TryRemove(new KeyValuePair<string, PadSessionState>(id, session));
                SafeReleaseManualInput(session.OwnerId);
                try { session.Cts?.Cancel(); } catch { }
                Notify();
                await CloseSocketAsync(socket, WebSocketCloseStatus.NormalClosure, "session idle timeout").ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _logForOwner(session.OwnerId).AddLog($"手柄会话看门狗异常: {ex.Message}"); }
    }

    private async Task<(bool Busy, string? BusyMessage)> ProcessSocketFrameAsync(PadSessionState session, string text)
    {
        PadFrameDto? frame;
        try
        {
            frame = JsonSerializer.Deserialize<PadFrameDto>(text, ApiJson.Options);
        }
        catch (JsonException)
        {
            _logForOwner(session.OwnerId).AddLog("手柄输入帧不是合法 JSON，已忽略");
            return (false, null);
        }
        if (frame == null)
        {
            _logForOwner(session.OwnerId).AddLog("手柄输入帧为空，已忽略");
            return (false, null);
        }
        session.TouchActivity();

        if (frame.Type is "keepalive" or "input-keepalive")
        {
            TouchLeaseSafe(session.OwnerId);
            if (frame.Type == "input-keepalive" && _bridge != null)
            {
                DeviceCommandRequest keepAlive = new("input-keepalive", SessionId: ResolveInputSessionId(session, null));
                _ = Task.Run(() => RunCommandAsync(session, "input-keepalive", keepAlive));
            }
            return (false, null);
        }

        if (_bridge != null && session.OwnerId.Length > 0 && !TouchLeaseSafe(session.OwnerId))
        {
            await SendJsonAsync(session, new ApiErrorEnvelope(new ApiError(ApiErrorCodes.OwnerExpired, "owner 租约已过期"))).ConfigureAwait(false);
            return (false, null);
        }

        if (frame.OwnerId != null && frame.OwnerId != session.OwnerId)
        {
            await SendJsonAsync(session, new ApiErrorEnvelope(new ApiError(ApiErrorCodes.DeviceBusy, "帧 ownerId 与握手 owner 不一致"))).ConfigureAwait(false);
            return (false, null);
        }

        string? scriptOwner = GetScriptOwnerSafe(session.OwnerId);
        bool foreignScript = scriptOwner != null && scriptOwner != session.OwnerId;

        if (frame.Type == "cmd" || frame.Type.StartsWith("input-", StringComparison.Ordinal))
        {
            string cmd = string.IsNullOrEmpty(frame.Cmd)
                ? (frame.Type.StartsWith("input-", StringComparison.Ordinal) ? frame.Type : "")
                : frame.Cmd;
            if (cmd.Length == 0)
            {
                await SendJsonAsync(session, new PadCommandResultDto("error", null, "cmd 帧缺少 cmd", false, session.Id)).ConfigureAwait(false);
                return (false, null);
            }
            if (foreignScript)
            {
                await SendJsonAsync(session, new PadCommandResultDto("error", cmd, $"device-busy: 设备被脚本占用 (heldBy={scriptOwner})", false, session.Id)).ConfigureAwait(false);
                return (false, null);
            }
            if (cmd == "flash")
            {
                HandleFlashFrame(session, frame);
                return (false, null);
            }
            DeviceCommandRequest request = new(
                cmd,
                Bytes: frame.Bytes,
                SessionId: cmd.StartsWith("input-", StringComparison.Ordinal) ? ResolveInputSessionId(session, frame.SessionId) : frame.SessionId,
                Key: frame.Key,
                Duration: frame.Duration,
                X: frame.X,
                Y: frame.Y);
            bool isInput = cmd.StartsWith("input-", StringComparison.Ordinal);
            bool sendAck = !isInput || cmd == "input-begin";
            _ = Task.Run(() => RunCommandAsync(session, cmd, request, sendAck, isInput && cmd != "input-begin"));
            return (false, null);
        }

        if (foreignScript)
        {
            await SendJsonAsync(session, new ApiErrorEnvelope(new ApiError(
                ApiErrorCodes.DeviceBusy,
                $"设备被脚本占用 (heldBy={scriptOwner})",
                new Dictionary<string, object?> { ["heldBy"] = scriptOwner }))).ConfigureAwait(false);
            return (false, null);
        }

        try
        {
            ApplyManualFrame(frame, session.OwnerId);
            return (false, null);
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode == "Busy")
        {
            return (true, ex.Message);
        }
    }

    private void HandleFlashFrame(PadSessionState session, PadFrameDto frame)
    {
        byte[] bytes = frame.Bytes ?? Array.Empty<byte>();
        byte[]? complete = null;
        string? error = null;
        int percent = 0;
        lock (session.FlashGate)
        {
            if (frame.ChunkSeq is not int seq)
            {
                complete = bytes;
            }
            else if (seq < 0)
            {
                ResetFlashBuffer(session);
                error = "chunkSeq 不连续";
            }
            else
            {
                if (seq == 0 && session.FlashNextSeq != 0)
                    ResetFlashBuffer(session);
                if (seq != session.FlashNextSeq)
                {
                    ResetFlashBuffer(session);
                    error = "chunkSeq 不连续";
                }
                else
                {
                    session.FlashChunks[seq] = bytes;
                    session.FlashReceivedBytes += bytes.Length;
                    session.FlashNextSeq = seq + 1;
                    session.FlashTotalChunks = frame.TotalChunks ?? session.FlashTotalChunks;
                    if (session.FlashTotalChunks is int total && total > 0)
                        percent = Math.Min(99, session.FlashNextSeq * 100 / total);
                    else
                        percent = Math.Min(99, session.FlashNextSeq * 5);

                    bool done = (session.FlashTotalChunks is int t && t > 0 && session.FlashNextSeq >= t)
                        || (session.FlashTotalChunks == null && bytes.Length < FlashChunkBytes)
                        || (seq > 0 && bytes.Length == 0);
                    if (done)
                    {
                        complete = CombineFlashChunks(session.FlashChunks);
                        ResetFlashBuffer(session);
                    }
                }
            }
        }

        if (error != null)
        {
            try { _bridge?.FlashProgressChanged?.Invoke(session.OwnerId, new McuFlashProgressDto(session.OwnerId, 0, error)); } catch { }
            _ = SendJsonAsync(session, new PadCommandResultDto("error", "flash", error, false, session.Id));
            return;
        }
        if (complete != null)
        {
            _ = Task.Run(() => ExecuteFlashAsync(session, complete));
            return;
        }
        if (_bridge?.FlashProgressChanged != null)
        {
            try { _bridge.FlashProgressChanged.Invoke(session.OwnerId, new McuFlashProgressDto(session.OwnerId, percent, null)); } catch { }
        }
    }

    private static byte[] CombineFlashChunks(SortedDictionary<int, byte[]> chunks)
    {
        int length = 0;
        foreach (byte[] part in chunks.Values) length += part.Length;
        byte[] all = new byte[length];
        int offset = 0;
        foreach (byte[] part in chunks.Values)
        {
            Buffer.BlockCopy(part, 0, all, offset, part.Length);
            offset += part.Length;
        }
        return all;
    }

    private static void ResetFlashBuffer(PadSessionState session)
    {
        session.FlashChunks.Clear();
        session.FlashNextSeq = 0;
        session.FlashTotalChunks = null;
        session.FlashReceivedBytes = 0;
    }

    private async Task ExecuteFlashAsync(PadSessionState session, byte[] payload)
    {
        CancellationToken token = GetSessionToken(session);
        bool gateHeld = false;
        try
        {
            await session.CmdGate.WaitAsync(token).ConfigureAwait(false);
            gateHeld = true;
            DeviceCommandResultDto result;
            if (_bridge != null)
            {
                result = await _bridge.ExecuteCommandAsync(session.OwnerId, new DeviceCommandRequest("flash", Bytes: payload), token).ConfigureAwait(false);
            }
            else
            {
                (IControllerSession? ctrl, McuCommandQueue? queue) = _mcuForOwner(session.OwnerId);
                if (ctrl == null || queue == null)
                    throw new ApiException(409, ApiErrorCodes.NotConnected, "当前 owner 租约未连接单片机");
                result = await queue.Enqueue(
                    () => new DeviceCommandResultDto(ctrl.Flash(payload)),
                    token).ConfigureAwait(false);
            }
            if (result.Ok)
            {
                try { _bridge?.FlashProgressChanged?.Invoke(session.OwnerId, new McuFlashProgressDto(session.OwnerId, 100, null)); } catch { }
                await SendJsonAsync(session, new PadCommandResultDto("result", "flash", null, true, session.Id, result.Value)).ConfigureAwait(false);
            }
            else
            {
                string message = result.Text ?? "flash 失败：设备固件版本或写入结果不匹配";
                try { _bridge?.FlashProgressChanged?.Invoke(session.OwnerId, new McuFlashProgressDto(session.OwnerId, 0, message)); } catch { }
                await SendJsonAsync(session, new PadCommandResultDto("error", "flash", message, false, session.Id, result.Value)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            try { _bridge?.FlashProgressChanged?.Invoke(session.OwnerId, new McuFlashProgressDto(session.OwnerId, 0, ex.Message)); } catch { }
            await SendJsonAsync(session, new PadCommandResultDto("error", "flash", ex.Message, false, session.Id)).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) session.CmdGate.Release();
        }
    }

    private async Task RunCommandAsync(PadSessionState session, string cmd, DeviceCommandRequest request, bool sendAck = false, bool silentErrors = false)
    {
        CancellationToken token = GetSessionToken(session);
        bool gateHeld = false;
        try
        {
            await session.CmdGate.WaitAsync(token).ConfigureAwait(false);
            gateHeld = true;
            DeviceCommandResultDto result;
            if (_bridge != null)
            {
                result = await _bridge.ExecuteCommandAsync(session.OwnerId, request, token).ConfigureAwait(false);
            }
            else if (cmd is "remote-start" or "remote-stop")
            {
                (IControllerSession? ctrl, McuCommandQueue? queue) = _mcuForOwner(session.OwnerId);
                if (ctrl == null || queue == null)
                    throw new ApiException(409, ApiErrorCodes.NotConnected, "当前 owner 租约未连接单片机");
                bool ok = false;
                queue.PostManual(() =>
                {
                    if (!ctrl.CanAcceptManualInput)
                        throw new ControllerOperationException("Busy", "手柄正被占用或尚未连接");
                    ok = cmd == "remote-start" ? ctrl.RemoteStart() : ctrl.RemoteStop();
                });
                result = new DeviceCommandResultDto(ok);
            }
            else
            {
                result = new DeviceCommandResultDto(true);
            }

            if (sendAck)
            {
                string ackSession = cmd == "input-begin" ? request.SessionId ?? session.Id : session.Id;
                await SendJsonAsync(session, new PadCommandResultDto("result", cmd, result.Text ?? result.Value?.ToString(), result.Ok, ackSession, result.Value)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (ApiException ex)
        {
            bool busy = ex.ErrorCode == ApiErrorCodes.DeviceBusy;
            bool suppress = silentErrors || (cmd.StartsWith("input-", StringComparison.Ordinal) && busy && cmd != "input-begin");
            if (!suppress)
            {
                string message = busy && !ex.Message.StartsWith("device-busy", StringComparison.Ordinal) ? $"device-busy: {ex.Message}" : ex.Message;
                await SendJsonAsync(session, new PadCommandResultDto("error", cmd, message, false, session.Id)).ConfigureAwait(false);
            }
        }
        catch (ControllerOperationException ex)
        {
            bool busy = ex.ErrorCode == "Busy";
            bool suppress = silentErrors || (cmd.StartsWith("input-", StringComparison.Ordinal) && busy && cmd != "input-begin");
            if (!suppress)
            {
                string message = busy && !ex.Message.StartsWith("device-busy", StringComparison.Ordinal) ? $"device-busy: {ex.Message}" : ex.Message;
                await SendJsonAsync(session, new PadCommandResultDto("error", cmd, message, false, session.Id)).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (!silentErrors)
                await SendJsonAsync(session, new PadCommandResultDto("error", cmd, ex.Message, false, session.Id)).ConfigureAwait(false);
        }
        finally
        {
            if (gateHeld) session.CmdGate.Release();
        }
    }

    private static string ResolveInputSessionId(PadSessionState session, string? frameSessionId) =>
        !string.IsNullOrWhiteSpace(frameSessionId) && Guid.TryParseExact(frameSessionId, "N", out _)
            ? frameSessionId
            : session.InputSessionId;

    private CancellationToken GetSessionToken(PadSessionState session)
    {
        try { return session.Cts?.Token ?? CancellationToken.None; }
        catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
    }

    private bool TouchLeaseSafe(string ownerId)
    {
        if (_bridge == null || ownerId.Length == 0) return true;
        try { return _bridge.TouchLease(ownerId); }
        catch (Exception ex)
        {
            _logForOwner(ownerId).AddLog($"刷新 owner 租约失败: {ex.Message}");
            return false;
        }
    }

    private string? GetScriptOwnerSafe(string ownerId)
    {
        try { return _bridge?.GetScriptOwnerId?.Invoke(ownerId); }
        catch (Exception ex)
        {
            _logForOwner(ownerId).AddLog($"查询脚本 owner 失败: {ex.Message}");
            return null;
        }
    }

    private async Task SendJsonAsync<T>(PadSessionState session, T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, ApiJson.Options);
        await SendTextAsync(session, bytes).ConfigureAwait(false);
    }

    private async Task SendTextAsync(PadSessionState session, byte[] bytes)
    {
        if (session.Socket is not { State: WebSocketState.Open }) return;
        bool gateHeld = false;
        try
        {
            await session.SendGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            gateHeld = true;
            WebSocket? socket = session.Socket;
            if (socket is not { State: WebSocketState.Open }) return;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (WebSocketException) { }
        catch (InvalidOperationException) { }
        finally
        {
            if (gateHeld) session.SendGate.Release();
        }
    }

    public void HandleFrame(string text) => HandleFrame(text, "");

    public void HandleFrame(string text, string ownerId)
    {
        PadFrameDto? frame;
        try
        {
            frame = JsonSerializer.Deserialize<PadFrameDto>(text, ApiJson.Options);
        }
        catch (JsonException)
        {
            _logForOwner(ownerId).AddLog("手柄输入帧不是合法 JSON，已忽略");
            return;
        }
        if (frame == null)
        {
            _logForOwner(ownerId).AddLog("手柄输入帧为空，已忽略");
            return;
        }
        ApplyManualFrame(frame, ownerId);
    }

    private void ApplyManualFrame(PadFrameDto frame, string ownerId)
    {
        try
        {
            (IControllerSession? ctrl, McuCommandQueue? queue) = _mcuForOwner(ownerId);
            if (ctrl == null || queue == null)
            {
                _logForOwner(ownerId).AddLog("当前 owner 租约未连接单片机，手柄输入帧已忽略");
                return;
            }
            queue.PostManual(() =>
            {
                if (!ctrl.CanAcceptManualInput)
                    throw new ControllerOperationException("Busy", "手柄正被占用或尚未连接");
                Apply(frame, ctrl);
            });
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode != "Busy")
        {
            _logForOwner(ownerId).AddLog($"手柄输入未被接受: {ex.Message}");
        }
        catch (ApiException ex)
        {
            _logForOwner(ownerId).AddLog($"手柄输入帧无效: {ex.Message}");
        }
    }

    private static void Apply(PadFrameDto frame, IControllerSession controller)
    {
        switch (frame.Type)
        {
            case "key":
                if (frame.KeyCode is not int code || frame.Down is not bool keyDown)
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "key 帧缺少 keyCode 或 down");
                ECKey key = ResolveKey(code);
                if (keyDown) controller.Down(key);
                else controller.Up(key);
                break;
            case "direction":
                if (frame.Side is not ("left" or "right") || frame.Down is not bool dirDown ||
                    !TryParseDirection(frame.Direction, out DirectionKey direction))
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "direction 帧参数无效");
                if (frame.Side == "left") controller.LeftDirection(direction, dirDown);
                else controller.RightDirection(direction, dirDown);
                break;
            case "hat":
                if (frame.Down is not bool hatDown || !TryParseDirection(frame.Direction, out DirectionKey hat))
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "hat 帧参数无效");
                controller.HatDirection(hat, hatDown);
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
                controller.ApplyReport(value);
                break;
            case "reset":
                controller.Reset();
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

    private void CancelSession(PadSessionState session)
    {
        try { session.Cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { lock (session.FlashGate) ResetFlashBuffer(session); } catch { }
        try
        {
            WebSocket? socket = session.Socket;
            if (socket != null && socket.State is not (WebSocketState.Closed or WebSocketState.Aborted))
                socket.Abort();
        }
        catch { }
    }

    private void SafeReleaseManualInput(string ownerId)
    {
        try
        {
            (IControllerSession? ctrl, McuCommandQueue? queue) = _mcuForOwner(ownerId);
            if (ctrl != null && queue != null) queue.ReleaseManualInput(ctrl);
        }
        catch { }
    }

    private static async Task CloseSocketAsync(WebSocket socket, WebSocketCloseStatus status, string description)
    {
        try
        {
            if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
            await socket.CloseAsync(status, description, timeout.Token).ConfigureAwait(false);
        }
        catch
        {
            try { socket.Abort(); } catch { }
        }
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        foreach (string id in _sessions.Keys.ToArray())
            Remove(id);
    }
}