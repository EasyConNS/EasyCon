#nullable enable

using EasyCon.Protocol;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Client;

/// <summary>手动输入 sink：发送 pad 帧与重置；实现由 Client 的会话句柄与 UI 适配层提供。</summary>
public interface IPadInputSink
{
    string? SessionId { get; }
    bool IsOpen { get; }
    void Send(PadFrameDto frame);
    Task SendAsync(PadFrameDto frame, CancellationToken ct = default);
    Task CloseAsync();
}

/// <summary>经 <see cref="IServerClient"/> 建立的 pad 输入会话句柄：首次发送自动建会话，关闭时 reset 并删除会话。</summary>
public sealed class PadSessionHandle : IPadInputSink, IAsyncDisposable
{
    private readonly IServerClient _server;
    private readonly string _sourceId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ClientWebSocket? _socket;
    private string? _sessionId;
    private bool _disposed;

    public PadSessionHandle(IServerClient server, string sourceId = "ui")
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _sourceId = sourceId;
    }

    public string? SessionId => _sessionId;
    public bool IsOpen => _socket is { State: WebSocketState.Open } && _sessionId != null;

    public void Send(PadFrameDto frame) => SendAsync(frame, CancellationToken.None).GetAwaiter().GetResult();

    public async Task SendAsync(PadFrameDto frame, CancellationToken ct = default)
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
            try
            {
                await SendCoreAsync(frame, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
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

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        PadSessionDto session = await _server.Pads.CreateSessionAsync(_sourceId, ct).ConfigureAwait(false);
        ClientWebSocket socket = new();
        try
        {
            await _server.ConnectWebSocketAsync(socket, _server.ResolveWebSocketUri(session.WsUrl), ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            socket.Dispose();
            await TryDeleteAsync(session.SessionId).ConfigureAwait(false);
            throw;
        }
        _socket = socket;
        _sessionId = session.SessionId;
    }

    private async Task SendCoreAsync(PadFrameDto frame, CancellationToken ct)
    {
        PadFrameDto effective = frame.OwnerId != null ? frame : frame with { OwnerId = _server.CurrentOwnerId };
        string json = JsonSerializer.Serialize(effective, ApiJson.Options);
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _socket!.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private async Task ResetCoreAsync()
    {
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
                    await socket.SendAsync(reset, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "close", cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
            socket.Dispose();
        }
        if (sessionId != null)
            await TryDeleteAsync(sessionId).ConfigureAwait(false);
    }

    private async Task TryDeleteAsync(string sessionId)
    {
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(1));
            await _server.Pads.DeleteSessionAsync(sessionId, cts.Token).ConfigureAwait(false);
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
        _gate.Dispose();
    }
}