#nullable enable

using EasyCon.Protocol;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;

namespace EasyCon.Client;

/// <summary>
/// 原始采集帧 WebSocket 流客户端（<c>/api/v1/capture/stream</c>）。
/// 握手携带 Bearer 鉴权与 owner 请求头，二进制帧经 <see cref="RawFrameCodec"/> 解码后逐帧产出。
/// </summary>
public sealed class FrameStreamClient : IAsyncDisposable, IDisposable
{
    private readonly IServerClient _server;
    private readonly string? _ownerId;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private ClientWebSocket? _socket;
    private bool _disposed;

    public FrameStreamClient(ConnectedServer server, string? ownerId = null)
        : this((IServerClient)(server ?? throw new ArgumentNullException(nameof(server))), ownerId)
    {
    }

    public FrameStreamClient(IServerClient server, string? ownerId = null)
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

            ClientWebSocket socket = new();
            try
            {
                _server.ConfigureOwnerWebSocket(socket.Options);
                string? owner = _ownerId ?? _server.CurrentOwnerId;
                if (!string.IsNullOrEmpty(owner))
                    socket.Options.SetRequestHeader(ApiAuth.OwnerHeaderName, owner);
                await socket.ConnectAsync(_server.BuildWebSocketUri(ApiRoutes.CaptureStream), ct).ConfigureAwait(false);
            }
            catch (WebSocketException ex) when (ex.Message.Contains("409", StringComparison.Ordinal))
            {
                socket.Dispose();
                throw new ServerApiException(ApiErrorCodes.NotConnected, $"采集流连接被拒绝（409）：{ex.Message}", HttpStatusCode.Conflict);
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

    /// <summary>逐帧产出原始采集帧；远端关闭或取消令牌触发时干净结束枚举。</summary>
    public async IAsyncEnumerable<RawCaptureFrame> StreamAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_socket == null)
            await ConnectAsync(ct).ConfigureAwait(false);
        ClientWebSocket socket = _socket!;
        byte[] buffer = new byte[1024 * 1024];
        MemoryStream message = new();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                bool closed = false;
                bool binaryComplete = false;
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
                            binaryComplete = result.MessageType == WebSocketMessageType.Binary;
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
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "capture-stream-end", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                    yield break;
                }
                if (binaryComplete && message.Length > 0
                    && RawFrameCodec.TryParse(message.GetBuffer().AsMemory(0, (int)message.Length), out RawCaptureFrame frame))
                {
                    yield return frame;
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

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}