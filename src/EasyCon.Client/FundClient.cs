#nullable enable

using EasyCon.Protocol;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace EasyCon.Client;

/// <summary>
/// 告警分发 WebSocket 流客户端：先通过 <see cref="IServerClient.OpenAlertsStreamAsync"/>（带 owner 头）申请流地址，
/// 再携带 Bearer 与 owner 头连接该 WS 并持续反序列化 <see cref="ServerEventEnvelope"/>。
/// </summary>
public sealed class FundClient : IFundClient
{
    private readonly IServerClient _server;
    private readonly string? _ownerId;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private ClientWebSocket? _socket;
    private bool _disposed;

    public FundClient(IServerClient server, string? ownerId = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _ownerId = ownerId;
    }

    public bool IsOpen => _socket is { State: WebSocketState.Open };

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsOpen) return;
            if (_socket != null)
            {
                try { _socket.Dispose(); } catch (Exception) { }
                _socket = null;
            }

            AlertsStreamDto stream = await _server.OpenAlertsStreamAsync(ct).ConfigureAwait(false);
            ClientWebSocket socket = new();
            try
            {
                _server.ConfigureOwnerWebSocket(socket.Options);
                string? owner = _ownerId ?? _server.CurrentOwnerId;
                if (!string.IsNullOrEmpty(owner))
                    socket.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, owner);
                await socket.ConnectAsync(_server.BuildWebSocketUri(stream.WsUrl), ct).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            _socket = socket;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>逐条产出告警事件信封；未显式调用 <see cref="ConnectAsync"/> 时自动连接。</summary>
    public async IAsyncEnumerable<ServerEventEnvelope> StreamAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_socket == null)
            await ConnectAsync(ct).ConfigureAwait(false);
        ClientWebSocket socket = _socket!;
        byte[] buffer = new byte[65536];
        MemoryStream message = new();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                bool closed = false;
                bool textComplete = false;
                try
                {
                    while (true)
                    {
                        WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, buffer.Length), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            closed = true;
                            break;
                        }
                        message.Write(buffer, 0, result.Count);
                        if (result.EndOfMessage)
                        {
                            textComplete = result.MessageType == WebSocketMessageType.Text;
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    closed = true;
                }
                catch (WebSocketException) when (socket.State is WebSocketState.Closed or WebSocketState.Aborted or WebSocketState.CloseReceived)
                {
                    closed = true;
                }

                if (closed)
                {
                    try
                    {
                        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "alerts-stream-end", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                    yield break;
                }
                if (textComplete && message.Length > 0)
                {
                    ServerEventEnvelope? envelope = null;
                    try
                    {
                        envelope = JsonSerializer.Deserialize<ServerEventEnvelope>(
                            message.GetBuffer().AsSpan(0, (int)message.Length), ApiJson.Options);
                    }
                    catch (JsonException)
                    {
                    }
                    if (envelope != null)
                    {
                        if (string.IsNullOrEmpty(envelope.Kind) && envelope.Message != null)
                            envelope = envelope with { Kind = "alert" };
                        yield return envelope;
                    }
                }
            }
        }
        finally
        {
            message.Dispose();
        }
    }

    public async Task CloseAsync()
    {
        ClientWebSocket? socket = _socket;
        _socket = null;
        if (socket == null) return;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "close", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            socket.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseAsync().ConfigureAwait(false);
    }
}