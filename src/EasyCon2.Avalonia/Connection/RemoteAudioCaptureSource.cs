#nullable enable
using EasyCon.Capture.Audio;
using EasyCon.Client;
using EasyCon.Protocol;
using System.Diagnostics;
using System.Net.WebSockets;

namespace EasyCon2.Avalonia.Connection;

/// <summary>Marks audio capture backed by the connected server rather than local hardware.</summary>
public interface IRemoteAudioCaptureSource : IAudioCaptureSource
{
    IServerClient ServerClient { get; }

    Task<IReadOnlyList<AudioDeviceInfo>> RefreshDevicesAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Server-backed <see cref="IAudioCaptureSource"/>: device enumeration/connect/recognize happen on the server,
/// PCM blocks arrive over the global <c>/audio/stream</c> WebSocket and are re-published to local subscribers
/// (e.g. label clip buffer) with callback timestamps. Does not own the shared <see cref="IServerClient"/>.
/// </summary>
public sealed class RemoteAudioCaptureSource : IRemoteAudioCaptureSource
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly AudioFormat DefaultFormat = new(48000, 2, 16, "pcm");

    private readonly IServerClient _server;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _gate = new();
    private IReadOnlyList<AudioDeviceInfo> _devices = [];
    private AudioCaptureState _state = new(AudioCaptureStatus.Disconnected);
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private bool _disposed;

    public RemoteAudioCaptureSource(IServerClient server)
    {
        _server = server;
        _server.StateChanged += OnServerStateChanged;
        _ = RefreshSafelyAsync(_lifetime.Token);
    }

    public IServerClient ServerClient => _server;

    public bool IsSupported => true;

    public AudioCaptureState State
    {
        get { lock (_gate) return _state; }
    }

    public event Action<AudioCaptureState>? StateChanged;
    public event Action<AudioLevel>? LevelChanged;
    public event Action<AudioChunk>? DataAvailable;

    public IReadOnlyList<AudioDeviceInfo> GetAvailableDevices()
    {
        IReadOnlyList<AudioDeviceInfo> snapshot;
        lock (_gate) snapshot = _devices;
        if (snapshot.Count == 0 && _server.IsConnected)
            _ = RefreshSafelyAsync(_lifetime.Token);
        return snapshot;
    }

    public async Task<IReadOnlyList<AudioDeviceInfo>> RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        AudioDevicesDto dto = await _server.GetAudioDevicesAsync(cancellationToken).ConfigureAwait(false);
        List<AudioDeviceInfo> devices = [.. dto.Devices.Select(d => new AudioDeviceInfo(d.DeviceId, d.Name, "server"))];
        lock (_gate) _devices = devices;
        return devices;
    }

    private async Task RefreshSafelyAsync(CancellationToken token)
    {
        try { await RefreshDevicesAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private void OnServerStateChanged(ServerConnectionState state)
    {
        if (state == ServerConnectionState.Connected)
            _ = RefreshSafelyAsync(_lifetime.Token);
    }

    public bool TryConnect(string deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        StopSessionAsync(bestEffortServerDisconnect: true).GetAwaiter().GetResult();

        AudioDeviceInfo device = ResolveDevice(deviceId);
        AudioCaptureState connecting = new(AudioCaptureStatus.Connecting, device);
        SetState(connecting);

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(ConnectTimeout);
        try
        {
            ConnectAsync(device, linked.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.IsCancellationRequested)
        {
            SetState(new AudioCaptureState(AudioCaptureStatus.Disconnected, device));
            return false;
        }
        catch (Exception)
        {
            _ = StopSessionAsync(bestEffortServerDisconnect: true);
            SetState(new AudioCaptureState(AudioCaptureStatus.Failed, device));
            return false;
        }
    }

    private AudioDeviceInfo ResolveDevice(string deviceId)
    {
        lock (_gate)
        {
            foreach (AudioDeviceInfo candidate in _devices)
            {
                if (candidate.Id == deviceId)
                    return candidate;
            }
        }
        return new AudioDeviceInfo(deviceId, deviceId, "server");
    }

    private async Task ConnectAsync(AudioDeviceInfo device, CancellationToken token)
    {
        await _server.ConnectAudioAsync(new AudioConnectRequest(device.Id), token).ConfigureAwait(false);

        ClientWebSocket ws = new();
        _server.ConfigureOwnerWebSocket(ws.Options);
        try
        {
            await ws.ConnectAsync(_server.BuildWebSocketUri(ApiRoutes.AudioStream), token).ConfigureAwait(false);
        }
        catch
        {
            ws.Dispose();
            throw;
        }

        AudioCaptureState connected = new(AudioCaptureStatus.Connected, device, DefaultFormat);
        CancellationTokenSource streamCts = new();
        lock (_gate)
        {
            if (_disposed)
            {
                ws.Dispose();
                streamCts.Dispose();
                throw new OperationCanceledException(token);
            }
            _ws = ws;
            _streamCts = streamCts;
            _state = connected;
        }

        StateChanged?.Invoke(connected);
        Task reader = Task.Run(() => ReadLoopAsync(ws, streamCts.Token), CancellationToken.None);
        lock (_gate)
        {
            if (ReferenceEquals(_ws, ws))
                _streamTask = reader;
        }
        _ = reader;
    }

    private async Task ReadLoopAsync(ClientWebSocket ws, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        try
        {
            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using MemoryStream message = new();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        HandleStreamEnded(ws);
                        return;
                    }
                    if (result.Count > 0)
                        message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (message.Length <= 64 || !AudioFrameCodec.TryParse(message.GetBuffer().AsMemory(0, (int)message.Length), out RawAudioFrame frame))
                    continue;
                if (frame.Pcm.Length == 0 || frame.SampleRate <= 0 || frame.Channels <= 0)
                    continue;

                AudioCaptureState current;
                AudioCaptureState? changed = null;
                lock (_gate)
                {
                    if (!ReferenceEquals(_ws, ws) || _state.Status != AudioCaptureStatus.Connected)
                        return;
                    if (_state.Format == null
                        || _state.Format.SampleRate != frame.SampleRate
                        || _state.Format.Channels != frame.Channels
                        || _state.Format.BitsPerSample != frame.BitsPerSample)
                    {
                        _state = new AudioCaptureState(
                            AudioCaptureStatus.Connected,
                            _state.Device,
                            new AudioFormat(frame.SampleRate, frame.Channels, frame.BitsPerSample, "pcm"));
                        changed = _state;
                    }
                    current = _state;
                }

                if (changed != null)
                    StateChanged?.Invoke(changed);

                long ticks = Stopwatch.GetTimestamp();
                long nowNs = (ticks / Stopwatch.Frequency * 1_000_000_000L)
                    + (ticks % Stopwatch.Frequency * 1_000_000_000L / Stopwatch.Frequency);
                AudioFormat format = current.Format ?? DefaultFormat;
                DataAvailable?.Invoke(new AudioChunk(nowNs, format, frame.Pcm, frame.Pcm.Length) { Session = current });
                LevelChanged?.Invoke(AudioLevelCalculator.Calculate(frame.Pcm.Span, format));
            }
            HandleStreamEnded(ws);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (WebSocketException)
        {
            HandleStreamEnded(ws);
        }
        catch (Exception)
        {
            HandleStreamEnded(ws);
        }
    }

    private void HandleStreamEnded(ClientWebSocket ws)
    {
        bool wasActive;
        lock (_gate)
        {
            wasActive = ReferenceEquals(_ws, ws);
        }
        if (!wasActive)
            return;

        _ = StopSessionAsync(bestEffortServerDisconnect: true);
    }

    public async Task DisconnectAsync()
        => await StopSessionAsync(bestEffortServerDisconnect: true).ConfigureAwait(false);

    public async Task<bool> DisconnectIfConnectingAsync()
    {
        if (State.Status != AudioCaptureStatus.Connecting)
            return false;
        await StopSessionAsync(bestEffortServerDisconnect: true).ConfigureAwait(false);
        return true;
    }

    private async Task StopSessionAsync(bool bestEffortServerDisconnect)
    {
        ClientWebSocket? ws;
        CancellationTokenSource? streamCts;
        Task? streamTask;
        lock (_gate)
        {
            ws = _ws;
            streamCts = _streamCts;
            streamTask = _streamTask;
            _ws = null;
            _streamCts = null;
            _streamTask = null;
            _state = new AudioCaptureState(AudioCaptureStatus.Disconnected);
        }

        if (ws != null)
        {
            try { streamCts?.Cancel(); } catch (ObjectDisposedException) { }
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client-disconnect", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception) { }
            ws.Dispose();
            streamCts?.Dispose();

            if (streamTask != null && Task.CurrentId != streamTask.Id)
            {
                try { await streamTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }

        if (bestEffortServerDisconnect && _server.IsConnected)
        {
            try { await _server.DisconnectAudioAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) { }
        }

        SetState(new AudioCaptureState(AudioCaptureStatus.Disconnected));
    }

    private void SetState(AudioCaptureState state)
    {
        lock (_gate)
        {
            if (_disposed && state.Status != AudioCaptureStatus.Disconnected)
                return;
            _state = state;
        }
        StateChanged?.Invoke(state);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _server.StateChanged -= OnServerStateChanged;
        _lifetime.Cancel();
        _ = StopSessionAsync(bestEffortServerDisconnect: false);
        _lifetime.Dispose();
    }
}