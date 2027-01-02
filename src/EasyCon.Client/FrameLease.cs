#nullable enable

using EasyCon.Protocol;

namespace EasyCon.Client;

/// <summary>
/// 纯像素帧租约：服务端原始帧（BGR8/灰度/4 通道紧凑排列）+ 身份元数据。
/// 不依赖 OpenCV/Mat；回调期间有效，需要跨回调保留请调用 <see cref="Copy"/>。
/// </summary>
public sealed class FrameLease : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public long FrameId { get; }
    public long SourceEpoch { get; }
    public ReadOnlyMemory<byte> Pixels { get; }
    public bool IsBgr8 => Channels == 3;

    internal FrameLease(RawCaptureFrame frame)
    {
        Width = frame.Width;
        Height = frame.Height;
        Channels = frame.Channels;
        FrameId = frame.FrameId;
        SourceEpoch = frame.SourceEpoch;
        Pixels = frame.Pixels;
    }

    /// <summary>构造纯像素帧租约（本地测试、静态帧与工具适配使用）。</summary>
    public static FrameLease Create(int width, int height, int channels, ReadOnlyMemory<byte> pixels,
        long frameId = 0, long sourceEpoch = 0)
        => new(new RawCaptureFrame(width, height, channels, frameId, sourceEpoch, pixels));

    public FrameLease Copy()
    {
        byte[] copy = Pixels.ToArray();
        return new FrameLease(new RawCaptureFrame(Width, Height, Channels, FrameId, SourceEpoch, copy));
    }

    public void Dispose()
    {
    }
}

/// <summary>纯像素本地最新帧存储：只保留一份紧凑字节缓冲，不依赖 OpenCV。</summary>
public sealed class FrameSlotStore
{
    private readonly object _gate = new();
    private byte[] _pixels = [];
    private int _width;
    private int _height;
    private int _channels;
    private long _frameId;
    private long _sourceEpoch;
    private bool _hasFrame;

    public FrameLease? AcquireLatest()
    {
        lock (_gate)
        {
            if (!_hasFrame) return null;
            RawCaptureFrame frame = new(_width, _height, _channels, _frameId, _sourceEpoch, _pixels.AsMemory());
            return new FrameLease(frame);
        }
    }

    public void Publish(FrameLease lease)
    {
        lock (_gate)
        {
            int length = lease.Pixels.Length;
            if (_pixels.Length < length) _pixels = new byte[length];
            lease.Pixels.Span.CopyTo(_pixels);
            _width = lease.Width;
            _height = lease.Height;
            _channels = lease.Channels;
            _frameId = lease.FrameId;
            _sourceEpoch = lease.SourceEpoch;
            _hasFrame = true;
        }
    }

    public void Clear()
    {
        lock (_gate) { _hasFrame = false; _pixels = []; }
    }
}