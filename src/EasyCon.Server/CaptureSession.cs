#nullable enable

using EasyCon.Capture;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using OpenCvSharp;

namespace EasyCon.Server;

/// <summary>
/// 视频采集会话：拥有服务端唯一的 <see cref="FrameHub"/>。来源枚举、连接、断开、状态；
/// 画面由 <see cref="ApiHost"/> 直接读 <see cref="FrameHub.Store"/> 推送 MJPEG。
/// </summary>
public sealed class CaptureSession : IDisposable
{
    private readonly FrameHub _frames;
    private readonly ServerLogService _log;
    private string? _lastError;

    public event Action? Changed;

    public CaptureSession(FrameHub frames, ServerLogService log)
    {
        _frames = frames;
        _log = log;
        _frames.Unavailable += OnUnavailable;
    }

    public FrameHub Frames => _frames;

    public IReadOnlyList<CaptureSourceDto> GetSources(string? backend)
    {
        CaptureBackend api = ParseBackend(backend);
        try
        {
            return CaptureSourceCatalog.Enumerate(api)
                .Select(d => new CaptureSourceDto(d.Id, d.Name, d.Backend.ToString(), d.DisplayKey))
                .ToList();
        }
        catch (NotSupportedException ex)
        {
            throw new ApiException(400, ApiErrorCodes.Unsupported, ex.Message);
        }
    }

    public CaptureStateDto State()
    {
        bool connected = _frames.CaptureConnected;
        return new CaptureStateDto(
            connected,
            _frames.Selection?.Id ?? _frames.SourceId,
            _frames.Selection?.Name,
            _frames.Backend?.ToString(),
            connected ? FrameNormalization.Width : 0,
            connected ? FrameNormalization.Height : 0,
            _frames.SourceEpoch,
            _frames.LastError ?? _lastError,
            MapNormalization(_frames.Normalization));
    }

    public CaptureStateDto Connect(CaptureConnectRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SourceId))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "sourceId 不能为空");
        CaptureBackend backend = ParseBackend(request.Backend);
        IReadOnlyList<CaptureSourceDescriptor> sources;
        try
        {
            sources = CaptureSourceCatalog.Enumerate(backend);
        }
        catch (NotSupportedException ex)
        {
            throw new ApiException(400, ApiErrorCodes.Unsupported, ex.Message);
        }
        CaptureSourceDescriptor[] matches = sources
            .Where(s => s.Id == request.SourceId && s.Backend == backend)
            .ToArray();
        if (matches.Length != 1)
            throw new ApiException(404, ApiErrorCodes.CaptureNotFound, "找不到所选的视频来源，请刷新来源列表");
        FrameNormalization normalization;
        try
        {
            normalization = MapNormalization(request.Normalization);
        }
        catch (ArgumentException ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
        }
        bool connected;
        try
        {
            connected = _frames.Connect(matches[0], normalization);
        }
        catch (UnauthorizedAccessException ex)
        {
            // 权限被拒/等待授权超时属于可预期的用户侧失败：写入日志与快照，映射为 422 而非 500。
            _lastError = ex.Message;
            _log.AddLog($"视频源连接失败: {ex.Message}");
            Changed?.Invoke();
            throw new ApiException(422, ApiErrorCodes.NotConnected, ex.Message);
        }
        if (!connected)
        {
            string detail = _frames.LastError ?? "视频源连接失败";
            _lastError = detail;
            _log.AddLog($"视频源连接失败: {detail}");
            Changed?.Invoke();
            if (_frames.CaptureConnected)
                throw new ApiException(409, ApiErrorCodes.CaptureBusy, "另一个视频源仍在停止中，请稍后重试");
            throw new ApiException(422, ApiErrorCodes.NotConnected, detail);
        }
        _lastError = null;
        _log.AddLog($"视频源已连接: {matches[0].Name} ({matches[0].Backend})");
        Changed?.Invoke();
        return State();
    }

    public CaptureStateDto Disconnect()
    {
        if (!_frames.Disconnect())
        {
            _log.AddLog("视频源正在停止，等待采集线程退出后重试");
            Changed?.Invoke();
            throw new ApiException(409, ApiErrorCodes.CaptureBusy, "视频源正在停止，等待采集线程退出后重试");
        }
        _lastError = null;
        _log.AddLog("视频源已断开");
        Changed?.Invoke();
        return State();
    }

    private static CaptureBackend ParseBackend(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return CaptureBackends.Resolve(CaptureBackend.ANY);
        CaptureBackend api;
        try { api = CaptureBackends.Parse(name); }
        catch (InvalidDataException)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的采集后端: {name}");
        }
        CaptureBackend resolved = CaptureBackends.Resolve(api);
        bool supported = CaptureBackends.GetBackendOptions().Any(option =>
        {
            try { return CaptureBackends.Resolve(CaptureBackends.Parse(option)) == resolved; }
            catch (InvalidDataException) { return false; }
        });
        if (!supported)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知的采集后端: {name}");
        return resolved;
    }

    private static CaptureNormalizationDto MapNormalization(FrameNormalization normalization) => new(
        normalization.Crop is { } crop ? new CaptureCropDto(crop.X, crop.Y, crop.Width, crop.Height) : null,
        normalization.Rotation,
        normalization.Interpolation.ToString());

    private static FrameNormalization MapNormalization(CaptureNormalizationDto? dto)
    {
        if (dto == null) return new FrameNormalization();
        if (dto.Rotation is not (0 or 90 or 180 or 270))
            throw new ArgumentException("旋转只支持 0/90/180/270 度");
        FrameCrop? crop = dto.Crop is { } c ? new FrameCrop(c.X, c.Y, c.Width, c.Height) : null;
        FrameInterpolation interpolation = string.IsNullOrWhiteSpace(dto.Interpolation)
            ? FrameInterpolation.Nearest
            : Enum.TryParse(dto.Interpolation, true, out FrameInterpolation parsed)
                ? parsed
                : throw new ArgumentException($"未知的插值方式: {dto.Interpolation}");
        return new FrameNormalization(crop, dto.Rotation, interpolation);
    }

    private void OnUnavailable(CaptureFailure reason)
    {
        string detail = _frames.LastError ?? reason.ToString();
        _lastError = detail;
        if (reason != CaptureFailure.HostShutdown)
            _log.AddLog($"视频源不可用: {detail}");
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _frames.Unavailable -= OnUnavailable;
    }
}