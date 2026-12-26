using EasyCon.Capture;
using EasyCon.Client;

namespace EasyCon2.Avalonia.Services;

public interface ICaptureService
{
    string? ActiveSource => null;
    string? ActiveBackend => null;
    FrameNormalization? Normalization { get => null; set { } }
    CaptureSourceDescriptor? DescribeSelection(string? displayKey) => null;
    bool IsConnected { get; }
    string CaptureType { get; set; }
    event Action? ConnectionLost;
    event Action? ConnectionRestored;
    /// <summary>
    /// 连接状态可能已变化（任意来源的连接/断开成功后触发，含 Flow/agent 经设备桥的外部连接）。
    /// 可能在非 UI 线程触发；订阅方以 <see cref="IsConnected"/> 为唯一事实源做同步。
    /// </summary>
    event Action? ConnectionStateChanged;
    string[] GetAvailableSources();
    bool TryConnect(string sourceName);
    /// <summary>
    /// 异步断开：采集循环可能阻塞在读取上（Dispose 最长等待数秒），
    /// UI 侧应优先使用本方法避免冻结界面。
    /// </summary>
    Task DisconnectAsync();
    /// <summary>
    /// 获取最新一帧的租约。未连接或尚无帧时返回 null。
    /// 调用者须持有租约直至不再使用其中的像素。
    /// </summary>
    FrameLease? AcquireLatestFrame();
    /// <summary>
    /// 设置采集参数（分辨率等）。
    /// </summary>
    void SetCaptureProperties(int width, int height);
    /// <summary>
    /// 登记一个帧消费者（按需拉流）：持有期间保持帧流活跃，Dispose 释放。
    /// 监视器可见、脚本识别运行等场景各持有一份；无消费者时不拉流。
    /// 默认实现为空操作（本地直连等无需按需拉流的实现不必覆写）。
    /// </summary>
    IDisposable AcquireFrameDemand() => NoopFrameDemand.Instance;
}

/// <summary>空操作帧需求凭证（默认实现用）。</summary>
internal sealed class NoopFrameDemand : IDisposable
{
    public static readonly NoopFrameDemand Instance = new();
    public void Dispose() { }
}