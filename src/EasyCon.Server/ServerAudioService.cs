#nullable enable

using EasyCon.Capture.Audio;
using EasyCon.Protocol;
using System.Buffers.Binary;
using System.Diagnostics;

namespace EasyCon.Server;

/// <summary>
/// 服务端全局音频服务：所有 owner 共享同一 <see cref="IAudioCaptureSource"/>（不需要 owner 头）。
/// 负责设备枚举/连接/断开、电平与 <see cref="AudioStateDto"/>、PCM16 帧事件（供 WS 音频流）、
/// audiolabel 目录枚举与基于 <see cref="AudioRecognition"/> 的服务端实时模板匹配。
/// </summary>
public sealed class ServerAudioService : IDisposable
{
    private readonly IAudioCaptureSource? _source;
    private readonly ServerLogService _log;
    private readonly Action? _stateChanged;
    private readonly Func<string?>? _projectDirectoryProvider;
    private readonly object _connectGate = new();
    private double _level;
    private long _lastLevelMs;
    private long _lastLevelPushMs;
    private double _lastPushedLevel;
    private string? _preferredDeviceId;
    private string? _lastError;
    private int _disposed;

    /// <summary>参数依次为：PCM16 LE 字节、采样率、声道数、时间戳（ns）。在采集回调线程触发，订阅者不得抛异常。</summary>
    public event Action<byte[], int, int, long>? Pcm16Available;

    public ServerAudioService(IAudioCaptureSource? source, ServerLogService log,
        Action? stateChanged = null, Func<string?>? projectDirectoryProvider = null)
    {
        _source = source;
        _log = log;
        _stateChanged = stateChanged;
        _projectDirectoryProvider = projectDirectoryProvider;
        if (_source != null)
        {
            _source.StateChanged += OnStateChanged;
            _source.DataAvailable += OnDataAvailable;
        }
    }

    public bool IsConnected => _source is { State.Status: AudioCaptureStatus.Connected };

    public AudioStateDto GetState()
    {
        if (_source == null)
            return new AudioStateDto(false, null, 0, null, "unsupported", "当前环境不支持音频采集");
        AudioCaptureState state = _source.State;
        bool connected = state.Status == AudioCaptureStatus.Connected;
        return new AudioStateDto(
            connected,
            state.Device?.Id ?? (connected ? _preferredDeviceId : null),
            connected ? Volatile.Read(ref _level) : 0,
            state.Device?.Name,
            state.Status.ToString().ToLowerInvariant(),
            state.Error ?? (state.Status == AudioCaptureStatus.Failed ? _lastError : null));
    }

    public AudioDevicesDto GetDevices()
    {
        if (_source == null || !_source.IsSupported)
            return new AudioDevicesDto(Array.Empty<AudioDeviceDto>());
        try
        {
            AudioDeviceDto[] devices = _source.GetAvailableDevices()
                .Select(d => new AudioDeviceDto(d.Id, d.Name))
                .ToArray();
            return new AudioDevicesDto(devices);
        }
        catch (Exception ex)
        {
            _log.AddLog($"枚举音频设备失败: {ex.Message}");
            return new AudioDevicesDto(Array.Empty<AudioDeviceDto>());
        }
    }

    /// <summary>连接全局音频设备；同设备重复连接幂等成功，不同设备已连接返回 409 audio-busy。</summary>
    public AudioStateDto Connect(string deviceId, int? sampleRate = null, CancellationToken ct = default)
    {
        if (_source == null || !_source.IsSupported)
            throw new ApiException(422, ApiErrorCodes.NotConnected, "当前环境不支持音频采集");
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "deviceId 不能为空");
        _ = sampleRate; // IAudioCaptureSource 按设备默认格式采集。

        lock (_connectGate)
        {
            AudioCaptureState current = _source.State;
            if (current.Status is AudioCaptureStatus.Connected or AudioCaptureStatus.Connecting)
            {
                string? currentId = current.Device?.Id ?? _preferredDeviceId;
                if (string.Equals(currentId, deviceId, StringComparison.Ordinal))
                    return GetState();
                throw new ApiException(409, ApiErrorCodes.AudioBusy, "另一音频设备已连接",
                    new Dictionary<string, object?> { ["deviceId"] = currentId });
            }

            bool ok;
            try
            {
                ok = _source.TryConnect(deviceId, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
            {
                _lastError = ex.Message;
                throw new ApiException(422, ApiErrorCodes.NotConnected, $"音频设备连接失败: {ex.Message}");
            }
            AudioCaptureState after = _source.State;
            if (!ok || after.Status == AudioCaptureStatus.Failed)
            {
                string detail = after.Error ?? _lastError ?? "音频设备连接失败";
                _lastError = detail;
                throw new ApiException(422, ApiErrorCodes.NotConnected, detail);
            }
            _preferredDeviceId = deviceId;
            _lastError = null;
        }

        _stateChanged?.Invoke();
        return GetState();
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_source != null)
        {
            try
            {
                await _source.DisconnectAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.AddLog($"断开音频设备失败: {ex.Message}");
            }
        }
        Volatile.Write(ref _level, 0);
        _stateChanged?.Invoke();
    }

    public AudioLabelsDto GetLabels()
    {
        Dictionary<string, AudioLabelItemDto> byName = new(StringComparer.Ordinal);
        foreach (string root in GetCandidateRoots())
        {
            string labelDir = Path.Combine(root, "audiolabel");
            if (!Directory.Exists(labelDir)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(labelDir, "*.audiolabel", SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (string dir in dirs)
            {
                string metadataPath = Path.Combine(dir, "label.json");
                if (!File.Exists(metadataPath)) continue;
                try
                {
                    AudioLabel label = AudioLabelStore.Load(metadataPath);
                    if (!byName.ContainsKey(label.Metadata.Name))
                        byName[label.Metadata.Name] = new AudioLabelItemDto(label.Metadata.Name, Path.GetFullPath(metadataPath));
                }
                catch (Exception ex)
                {
                    _log.AddLog($"读取音频标签失败({metadataPath}): {ex.Message}");
                }
            }
        }
        return new AudioLabelsDto(byName.Values.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray());
    }

    public async Task<AudioRecognizeResultDto> RecognizeAsync(AudioRecognizeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_source == null || _source.State.Status != AudioCaptureStatus.Connected)
            throw new ApiException(409, ApiErrorCodes.AudioNotFound, "音频设备未连接");

        double rawSeconds = request.SampleSeconds ?? 2.0;
        double sampleSeconds = double.IsFinite(rawSeconds) ? Math.Clamp(rawSeconds, 0.2, 30.0) : 2.0;
        AudioMatchTemplate template;
        string? resolvedLabel = request.LabelName;

        if (request.TemplatePcm is { Length: > 0 })
        {
            int sampleRate = request.TemplateSampleRate is > 0
                ? request.TemplateSampleRate.Value
                : _source.State.Format?.SampleRate ?? 48000;
            try
            {
                AudioClip clip = new(new AudioFormat(sampleRate, 1, 16, "pcm"), request.TemplatePcm);
                template = AudioMatchTemplate.Create(clip, ct)
                    ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "音频模板无有效特征");
            }
            catch (ApiException)
            {
                throw;
            }
            catch (ArgumentException ex)
            {
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"音频模板无效: {ex.Message}");
            }
        }
        else
        {
            string labelPath;
            if (!string.IsNullOrWhiteSpace(request.LabelName))
            {
                if (!AudioLabelStore.IsValidName(request.LabelName))
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"无效音频标签名: {request.LabelName}");
                labelPath = FindLabelPath(request.LabelName!)
                    ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"找不到音频标签: {request.LabelName}");
            }
            else
            {
                AudioLabelItemDto? first = GetLabels().Labels.FirstOrDefault();
                if (first == null)
                    throw new ApiException(400, ApiErrorCodes.InvalidRequest, "没有可用音频标签");
                labelPath = first.MetadataPath;
                resolvedLabel = first.Name;
            }

            try
            {
                AudioLabel label = AudioLabelStore.Load(labelPath);
                resolvedLabel = label.Metadata.Name;
                template = AudioMatchTemplate.Create(label.Clip, ct)
                    ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "音频标签无有效特征");
            }
            catch (ApiException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"读取音频标签失败: {ex.Message}");
            }
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AudioRecognition recognition;
        try
        {
            recognition = new AudioRecognition(_source, template, linked.Token);
        }
        catch (InvalidOperationException ex)
        {
            throw new ApiException(409, ApiErrorCodes.AudioNotFound, ex.Message);
        }

        using (recognition)
        {
            Stopwatch watch = Stopwatch.StartNew();
            int maxScore = 0;
            int frameCount = 0;
            while (watch.Elapsed.TotalSeconds < sampleSeconds)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    int score = recognition.Score;
                    if (score > maxScore) maxScore = score;
                    frameCount++;
                }
                catch (InvalidOperationException)
                {
                    // 音频会话中断或格式变化时返回当前已观测峰值。
                    break;
                }
                await Task.Delay(25, linked.Token).ConfigureAwait(false);
            }
            return new AudioRecognizeResultDto(maxScore, resolvedLabel, frameCount, sampleSeconds);
        }
    }

    private string? FindLabelPath(string labelName)
    {
        foreach (string root in GetCandidateRoots())
        {
            string path = Path.Combine(root, "audiolabel", labelName + ".audiolabel", "label.json");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private IEnumerable<string> GetCandidateRoots()
    {
        List<string> roots = [];
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                string full = Path.GetFullPath(candidate);
                if (!roots.Contains(full, StringComparer.Ordinal))
                    roots.Add(full);
            }
            catch { }
        }
        try { Add(_projectDirectoryProvider?.Invoke()); } catch { }
        Add(Directory.GetCurrentDirectory());
        Add(AppContext.BaseDirectory);
        return roots;
    }

    private void OnStateChanged(AudioCaptureState state)
    {
        if (state.Status != AudioCaptureStatus.Connected)
            Volatile.Write(ref _level, 0);
        _stateChanged?.Invoke();
    }

    private void OnDataAvailable(AudioChunk chunk)
    {
        int bytes = chunk.BytesRecorded;
        if (bytes <= 0 || bytes > chunk.Pcm.Length) return;
        long nowMs = Environment.TickCount64;

        long lastMs = Interlocked.Read(ref _lastLevelMs);
        if (nowMs - lastMs >= 100 && Interlocked.CompareExchange(ref _lastLevelMs, nowMs, lastMs) == lastMs)
        {
            try
            {
                AudioLevel level = AudioLevelCalculator.Calculate(chunk.Pcm.Span[..bytes], chunk.Format);
                Volatile.Write(ref _level, level.Peak);
            }
            catch { }
        }

        Action<byte[], int, int, long>? pcmHandler = Pcm16Available;
        if (pcmHandler != null)
        {
            try
            {
                if (TryConvertToPcm16(chunk, bytes, out byte[] pcm16, out int sampleRate, out int channels))
                    pcmHandler(pcm16, sampleRate, channels, chunk.TimestampNs);
            }
            catch { }
        }

        long lastPush = Interlocked.Read(ref _lastLevelPushMs);
        if (nowMs - lastPush >= 200 && Interlocked.CompareExchange(ref _lastLevelPushMs, nowMs, lastPush) == lastPush)
        {
            double current = Volatile.Read(ref _level);
            if (Math.Abs(current - _lastPushedLevel) > 0.01)
            {
                _lastPushedLevel = current;
                _stateChanged?.Invoke();
            }
        }
    }

    internal static bool TryConvertToPcm16(AudioChunk chunk, int bytes, out byte[] pcm16, out int sampleRate, out int channels)
    {
        AudioFormat format = chunk.Format;
        sampleRate = format.SampleRate;
        channels = format.Channels;
        ReadOnlySpan<byte> span = chunk.Pcm.Span[..bytes];

        if (format.Encoding == "pcm" && format.BitsPerSample == 16)
        {
            pcm16 = span.ToArray();
            return true;
        }
        if (format.Encoding == "float" && format.BitsPerSample == 32)
        {
            int sampleCount = span.Length / 4;
            pcm16 = new byte[sampleCount * 2];
            for (int i = 0; i < sampleCount; i++)
            {
                float value = BitConverter.ToSingle(span.Slice(i * 4, 4));
                if (!float.IsFinite(value)) value = 0f;
                short s = (short)Math.Clamp((int)Math.Round(value * 32767f), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), s);
            }
            return true;
        }
        if (format.Encoding == "pcm" && format.BitsPerSample == 8)
        {
            pcm16 = new byte[span.Length * 2];
            for (int i = 0; i < span.Length; i++)
            {
                short s = (short)((span[i] - 128) << 8);
                BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(i * 2, 2), s);
            }
            return true;
        }
        pcm16 = Array.Empty<byte>();
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_source != null)
        {
            _source.StateChanged -= OnStateChanged;
            _source.DataAvailable -= OnDataAvailable;
        }
    }
}