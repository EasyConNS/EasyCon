#nullable enable
using EasyCon.Capture;
using EasyCon.Client;
using EasyCon.Core.Maa;
using EasyCon.Core.Services;
using EasyCon.Protocol;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 前台 UI 的采集服务：连接/断开/状态经 server API，画面经原始帧 WebSocket 流（跳过 JPEG 编解码）
/// 回传并发布到本地 <see cref="FrameSlotStore"/>；Monitor/TagEditor/AI 继续用 <see cref="AcquireLatestFrame"/> 取帧。
/// 按需拉流：仅当存在帧消费者（<see cref="AcquireFrameDemand"/>）时才拉流；无消费者时监视器隐藏不消费，
/// 偶发取帧走一次性单帧拉取。
/// </summary>
public sealed class RemoteCaptureService : ICaptureService, IDisposable
{
    private readonly ConnectedServer _server;
    private readonly ILogService _log;
    private readonly FrameSlotStore _store = new();
    private readonly Dictionary<string, CaptureSourceDto> _sources = new();
    private readonly object _sourceLock = new();
    private readonly object _streamGate = new();
    private CancellationTokenSource? _streamCts;
    private Task? _streamTask;
    private FrameNormalization? _normalization;
    private bool _seen;
    private bool _lastConnected;
    private long _lastEpoch;
    private string? _lastSource;
    private string? _lastError;
    private int _demandCount;
    private int _oneShotBusy;

    public RemoteCaptureService(ConnectedServer server, ILogService log)
    {
        _server = server;
        _log = log;
        _server.SnapshotChanged += OnSnapshot;
        _server.StateChanged += OnStateChanged;
    }

    public string CaptureType { get; set; } = "ANY";
    public FrameNormalization? Normalization { get => _normalization; set => _normalization = value; }
    public bool IsConnected => _server.Snapshot?.Capture?.Connected ?? false;
    public string? ActiveSource => _server.Snapshot?.Capture?.SourceName ?? _server.Snapshot?.Capture?.SourceId;
    public string? ActiveBackend => _server.Snapshot?.Capture?.Backend;

    public event Action? ConnectionLost;
    public event Action? ConnectionRestored;
    public event Action? ConnectionStateChanged;

    public string[] GetAvailableSources()
    {
        // server 尚未就绪时静默返回空列表，避免启动竞态刷出 Connection refused；
        // 连接建立后由 ConnectionStateChanged 触发重新枚举。
        if (!_server.IsConnected)
        {
            lock (_sourceLock) _sources.Clear();
            return [];
        }
        try
        {
            CaptureSourcesDto response = _server.GetCaptureSourcesAsync(CaptureType).GetAwaiter().GetResult();
            lock (_sourceLock)
            {
                _sources.Clear();
                foreach (CaptureSourceDto source in response.Sources)
                    _sources[source.DisplayKey] = source;
            }
            return [.. response.Sources.Select(source => source.DisplayKey)];
        }
        catch (Exception ex)
        {
            _log.AddLog($"无法枚举所选采集后端: {ex.Message}");
            lock (_sourceLock) _sources.Clear();
            return [];
        }
    }

    public CaptureSourceDescriptor? DescribeSelection(string? displayKey)
    {
        lock (_sourceLock)
        {
            if (displayKey == null || !_sources.TryGetValue(displayKey, out CaptureSourceDto? source))
                return null;
            CaptureBackend backend;
            try { backend = CaptureBackends.Parse(source.Backend); }
            catch (InvalidDataException) { backend = CaptureBackend.ANY; }
            return new CaptureSourceDescriptor(source.SourceId, source.Name, 0, backend, false, "");
        }
    }

    public bool TryConnect(string sourceName)
    {
        CaptureSourceDto? source;
        lock (_sourceLock) _sources.TryGetValue(sourceName, out source);
        if (source == null)
        {
            GetAvailableSources();
            lock (_sourceLock) _sources.TryGetValue(sourceName, out source);
        }
        if (source == null)
        {
            _log.AddLog($"视频来源不可用，请刷新并重新选择: {sourceName}");
            return false;
        }

        // 后端合法性由服务端校验；前端只转发来源列表中的源标识。
        try
        {
            _server.ConnectCaptureAsync(new CaptureConnectRequest(source.SourceId, source.Backend, ToDto(_normalization)))
                .GetAwaiter().GetResult();
            return IsConnected;
        }
        catch (ServerApiException)
        {
            // 服务端已记录失败日志（经 SSE 到达），不在此处重复写。
            return false;
        }
        catch (Exception ex)
        {
            // 传输层失败（服务端不可达）没有服务端日志，仍需本地记录。
            _log.AddLog($"视频源连接失败: {ex.Message}");
            return false;
        }
    }

    public Task DisconnectAsync() => Task.Run(() =>
    {
        try { _server.DisconnectCaptureAsync().GetAwaiter().GetResult(); }
        catch (ServerApiException)
        {
            // 服务端已记录日志（经 SSE 到达，如「正在停止」409）；调用方按服务端快照回显状态，
            // 不重复写日志，也不把受控 API 错误再抛给 UI。传输层异常仍向上传播由调用方记录。
        }
    });

    public FrameLease? AcquireLatestFrame()
    {
        FrameLease? lease = _store.AcquireLatest();
        if (lease != null) return lease;
        if (!IsConnected || !_server.IsConnected) return null;
        // 有活跃消费者时帧流在跑，帧稍后即到，不做一次性拉取
        if (Volatile.Read(ref _demandCount) > 0) return null;
        return FetchOneFrame();
    }

    /// <summary>登记帧消费者：持有期间保持帧流活跃，Dispose 释放（按需拉流）。</summary>
    public IDisposable AcquireFrameDemand()
    {
        Interlocked.Increment(ref _demandCount);
        UpdateStreamState();
        return new FrameDemand(this);
    }

    private void ReleaseDemand()
    {
        Interlocked.Decrement(ref _demandCount);
        UpdateStreamState();
    }

    private sealed class FrameDemand(RemoteCaptureService owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseDemand();
        }
    }

    /// <summary>
    /// 无活跃消费者（监视器隐藏）时的按需单帧：短暂拉流取到一帧即停。
    /// 供 TagEditor 截图 / AI 取帧等偶发消费者使用，避免为它们常开帧流。
    /// </summary>
    private FrameLease? FetchOneFrame()
    {
        if (Interlocked.CompareExchange(ref _oneShotBusy, 1, 0) != 0)
            return _store.AcquireLatest();
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
            TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    using FrameStreamClient stream = new(_server);
                    await stream.ConnectAsync(cts.Token).ConfigureAwait(false);
                    await foreach (RawCaptureFrame frame in stream.StreamAsync(cts.Token).WithCancellation(cts.Token).ConfigureAwait(false))
                    {
                        _store.Publish(FrameLease.Create(frame.Width, frame.Height, frame.Channels, frame.Pixels, frame.FrameId, frame.SourceEpoch));
                        first.TrySetResult();
                        cts.Cancel();
                        break;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
                finally { first.TrySetResult(); }
            });
            first.Task.Wait(TimeSpan.FromSeconds(2));
            cts.Cancel();
            return _store.AcquireLatest();
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _oneShotBusy, 0);
        }
    }

    public void SetCaptureProperties(int width, int height)
    {
        if (width != FrameNormalization.Width || height != FrameNormalization.Height)
            throw new ArgumentException("统一帧源固定为 1920×1080；变换请配置 FrameNormalization");
    }

    private void OnSnapshot(ServerSnapshotDto snapshot)
    {
        CaptureStateDto capture = snapshot.Capture;
        bool connected = capture.Connected;
        bool lost = _seen && _lastConnected && !connected;
        bool changed = !_seen
            || _lastConnected != connected
            || _lastEpoch != capture.SourceEpoch
            || _lastSource != capture.SourceId
            || _lastError != capture.LastError;
        _seen = true;
        _lastConnected = connected;
        _lastEpoch = capture.SourceEpoch;
        _lastSource = capture.SourceId;
        _lastError = capture.LastError;
        UpdateStreamState();
        if (!changed) return;
        if (lost) ConnectionLost?.Invoke();
        ConnectionStateChanged?.Invoke();
    }

    private void OnStateChanged(ServerConnectionState state)
    {
        // 服务连接状态任何变化都重新枚举：断开时下拉框应清空，就绪（含重连）时重新填充。
        ConnectionStateChanged?.Invoke();
        UpdateStreamState();
    }

    /// <summary>按需拉流闸门：已连接且存在帧消费者才拉流，否则停流。</summary>
    private void UpdateStreamState()
    {
        bool want = IsConnected && _server.IsConnected && Volatile.Read(ref _demandCount) > 0;
        if (want) StartStream();
        else StopStream();
    }

    private void StartStream()
    {
        lock (_streamGate)
        {
            if (_streamCts != null) return;
            CancellationTokenSource cts = new();
            _streamCts = cts;
            _streamTask = Task.Run(() => StreamLoopAsync(cts));
        }
    }

    private void StopStream()
    {
        CancellationTokenSource? cts;
        lock (_streamGate)
        {
            cts = _streamCts;
            _streamCts = null;
        }
        if (cts == null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task StreamLoopAsync(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested && IsConnected && _server.IsConnected)
            {
                try
                {
                    using FrameStreamClient stream = new(_server);
                    await stream.ConnectAsync(token).ConfigureAwait(false);
                    await foreach (RawCaptureFrame frame in stream.StreamAsync(token).WithCancellation(token).ConfigureAwait(false))
                        _store.Publish(FrameLease.Create(frame.Width, frame.Height, frame.Channels, frame.Pixels, frame.FrameId, frame.SourceEpoch));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception) { }
                if (token.IsCancellationRequested || !IsConnected || !_server.IsConnected) break;
                try { await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_streamGate)
            {
                if (ReferenceEquals(_streamCts, cts)) _streamCts = null;
            }
            cts.Dispose();
        }
    }

    private static CaptureNormalizationDto? ToDto(FrameNormalization? normalization)
    {
        if (normalization == null) return null;
        CaptureCropDto? crop = normalization.Crop is { } c ? new CaptureCropDto(c.X, c.Y, c.Width, c.Height) : null;
        return new CaptureNormalizationDto(crop, normalization.Rotation, normalization.Interpolation.ToString());
    }

    public void Dispose()
    {
        _server.SnapshotChanged -= OnSnapshot;
        _server.StateChanged -= OnStateChanged;
        StopStream();
        Task? streamTask;
        lock (_streamGate) streamTask = _streamTask;
        if (streamTask != null)
        {
            try { streamTask.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
    }
}