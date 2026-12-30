#nullable enable

using EasyCon.Protocol;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Client;

/// <summary>
/// 手动输入会话：首次发送或 <see cref="OpenAsync"/> 时创建 pad session 并连接 WebSocket，关闭时发送 reset 并删除会话。
/// 所有 WebSocket 发送经 <see cref="_sendGate"/> 串行化；连接断开后下一次发送自动重建会话。
/// 进程内 owner token 随帧与握手请求头携带，后台接收循环分发命令回执/错误并定期发送 keepalive。
/// </summary>
public sealed class PadConnection : IPadInputSink, IAsyncDisposable
{
    private readonly ConnectedServer _server;
    private readonly string _sourceId;
    private readonly string? _ownerId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _socket;
    private string? _sessionId;
    private CancellationTokenSource? _lifetimeCts;
    private bool _disposed;

    public PadConnection(ConnectedServer server, string sourceId = "ui", string? ownerId = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _sourceId = sourceId;
        _ownerId = ownerId;
    }

    public string? OwnerId => _ownerId ?? _server.OwnerId;

    public string? SessionId
    {
        get { return _sessionId; }
    }

    public bool IsOpen => _socket is { State: WebSocketState.Open } && _sessionId != null;

    public event Action<PadCommandResultDto>? CommandResultReceived;
    public event Action<string>? ErrorReceived;

    /// <summary>显式建立（或确保已建立）pad WebSocket 会话，不发送任何手柄帧。</summary>
    public async Task OpenAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            if (_socket == null || _socket.State != WebSocketState.Open)
            {
                await ResetCoreAsync().ConfigureAwait(false);
                await ConnectCoreAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary><see cref="OpenAsync"/> 的等价别名。</summary>
    public Task EnsureConnectedAsync(CancellationToken ct = default) => OpenAsync(ct);

    public void Send(PadFrameDto frame)
    {
        SendAsync(frame, CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task SendAsync(PadFrameDto frame, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            if (_socket == null || _socket.State != WebSocketState.Open)
            {
                await ResetCoreAsync().ConfigureAwait(false);
                await ConnectCoreAsync(ct).ConfigureAwait(false);
            }
            try
            {
                await SendCoreAsync(frame, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // 服务端可能已重启/会话超时：重建会话后重试一次。
                await ResetCoreAsync().ConfigureAwait(false);
                await ConnectCoreAsync(ct).ConfigureAwait(false);
                await SendCoreAsync(frame, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>发送 <c>type="cmd"</c> 命令帧。</summary>
    public Task SendCommandAsync(string cmd, string? key = null, int? duration = null, string? sessionId = null, int? x = null, int? y = null, CancellationToken ct = default)
        => SendAsync(new PadFrameDto("cmd", Cmd: cmd, Key: key, Duration: duration, SessionId: sessionId, X: x, Y: y, OwnerId: OwnerId), ct);

    /// <summary>把 <see cref="DeviceCommandRequest"/> 映射为 <c>type="cmd"</c> 命令帧。</summary>
    public Task SendCommandAsync(DeviceCommandRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendAsync(new PadFrameDto(
            "cmd",
            Cmd: request.Op,
            Key: request.Key,
            Duration: request.Duration,
            SessionId: request.SessionId,
            X: request.X,
            Y: request.Y,
            OwnerId: OwnerId), ct);
    }

    /// <summary>把固件字节分块作为 <c>cmd="flash"</c> 命令帧依序发送。</summary>
    public async Task SendFlashAsync(byte[] bytes, int chunkSize = 4096, CancellationToken ct = default)
    {
        if (bytes == null || bytes.Length == 0)
            throw new ArgumentException("烧录数据不能为空。", nameof(bytes));
        if (chunkSize < 1 || chunkSize > 65536)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "chunkSize 必须在 1..65536 之间。");

        int total = Math.Max(1, (bytes.Length + chunkSize - 1) / chunkSize);
        for (int i = 0; i < total; i++)
        {
            int offset = i * chunkSize;
            int count = Math.Min(chunkSize, bytes.Length - offset);
            byte[] slice = bytes[offset..(offset + count)];
            await SendAsync(new PadFrameDto(
                "cmd",
                Cmd: "flash",
                ChunkSeq: i,
                TotalChunks: total,
                Bytes: slice,
                OwnerId: OwnerId), ct).ConfigureAwait(false);
        }
    }

    /// <summary>发送 <c>type="keepalive"</c> 保活帧，避免服务端空闲超时断开。</summary>
    public Task SendKeepAliveAsync(CancellationToken ct = default)
        => SendAsync(new PadFrameDto("keepalive", OwnerId: OwnerId), ct);

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        PadSessionDto session = await _server.CreatePadSessionAsync(_sourceId, ct).ConfigureAwait(false);
        ClientWebSocket socket = new();
        try
        {
            _server.ConfigureOwnerWebSocket(socket.Options);
            string? owner = OwnerId;
            if (!string.IsNullOrEmpty(owner))
                socket.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, owner);
            await socket.ConnectAsync(_server.ResolveWebSocketUri(session.WsUrl), ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            socket.Dispose();
            await TryDeleteAsync(session.SessionId).ConfigureAwait(false);
            throw;
        }
        _socket = socket;
        _sessionId = session.SessionId;
        CancellationTokenSource lifetime = new();
        _lifetimeCts = lifetime;
        _ = Task.Run(() => ReceiveLoopAsync(socket, lifetime.Token), CancellationToken.None);
        _ = Task.Run(() => KeepAliveLoopAsync(socket, lifetime.Token), CancellationToken.None);
    }

    private async Task SendCoreAsync(PadFrameDto frame, CancellationToken ct)
    {
        PadFrameDto effective = frame.OwnerId != null ? frame : frame with { OwnerId = OwnerId };
        string json = JsonSerializer.Serialize(effective, ApiJson.Options);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        ClientWebSocket socket = _socket!;
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        byte[] buffer = new byte[16384];
        MemoryStream message = new();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, buffer.Length), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "pad-close", CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || message.Length == 0) continue;
                try
                {
                    HandleIncomingText(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            message.Dispose();
        }
    }

    private void HandleIncomingText(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return;
        JsonElement root = document.RootElement;

        if (root.TryGetProperty("type", out JsonElement typeElement)
            && typeElement.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(typeElement.GetString()))
        {
            PadCommandResultDto? result = JsonSerializer.Deserialize<PadCommandResultDto>(json, ApiJson.Options);
            if (result == null) return;
            RaiseCommandResult(result);
            if (string.Equals(result.Type, "error", StringComparison.OrdinalIgnoreCase)
                || string.Equals(result.Type, ApiErrorCodes.DeviceBusy, StringComparison.OrdinalIgnoreCase)
                || result.Ok == false)
            {
                string message = !string.IsNullOrWhiteSpace(result.Message) ? result.Message : (result.Cmd ?? result.Type);
                RaiseError(message);
            }
            return;
        }

        if (root.TryGetProperty("error", out JsonElement errorElement) && errorElement.ValueKind == JsonValueKind.Object)
        {
            ApiErrorEnvelope? envelope = JsonSerializer.Deserialize<ApiErrorEnvelope>(json, ApiJson.Options);
            if (envelope?.Error == null) return;
            string message = !string.IsNullOrWhiteSpace(envelope.Error.Message) ? envelope.Error.Message : envelope.Error.Code;
            RaiseError(message);
            RaiseCommandResult(new PadCommandResultDto("error", Cmd: envelope.Error.Code, Message: envelope.Error.Message, Ok: false));
        }
    }

    private void RaiseCommandResult(PadCommandResultDto result)
    {
        try { CommandResultReceived?.Invoke(result); } catch (Exception) { }
    }

    private void RaiseError(string message)
    {
        try { ErrorReceived?.Invoke(message); } catch (Exception) { }
    }

    private async Task KeepAliveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || socket.State != WebSocketState.Open || !ReferenceEquals(_socket, socket)) break;
                try
                {
                    await SendKeepAliveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // 发送失败交由下一次用户输入或循环自身重试；不在保活线程抛出。
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task ResetCoreAsync()
    {
        CancellationTokenSource? lifetime = _lifetimeCts;
        _lifetimeCts = null;
        if (lifetime != null)
        {
            try { lifetime.Cancel(); } catch (Exception) { }
        }

        ClientWebSocket? socket = _socket;
        string? sessionId = _sessionId;
        _socket = null;
        _sessionId = null;
        if (socket != null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(500));
                    byte[] reset = Encoding.UTF8.GetBytes("{\"type\":\"reset\"}");
                    await _sendGate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        await socket.SendAsync(reset, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _sendGate.Release();
                    }
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "close", cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
            socket.Dispose();
        }
        lifetime?.Dispose();
        if (sessionId != null)
            await TryDeleteAsync(sessionId).ConfigureAwait(false);
    }

    private async Task TryDeleteAsync(string sessionId)
    {
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(1));
            await _server.DeletePadSessionAsync(sessionId, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public async Task CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await ResetCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _sendGate.Dispose();
        _gate.Dispose();
    }
}