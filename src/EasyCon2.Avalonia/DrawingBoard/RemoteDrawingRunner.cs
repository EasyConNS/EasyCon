#nullable enable
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon2.Avalonia.Services;

namespace EasyCon2.Avalonia.DrawingBoard;

/// <summary>画板占用手柄的方式。</summary>
public interface IDrawingRunner
{
    bool IsConnected { get; }

    /// <summary>
    /// 独占手柄执行 <paramref name="draw"/>，回调拿到租约下的手柄输入与运行令牌。
    /// 结束（画完、取消或出错）时由租约写出中性报告；手柄已被占用时抛 <see cref="ControllerOperationException"/>（Busy）。
    /// <paramref name="keepAwake"/> 为真时，绘制期间阻止系统休眠与屏幕保护（见 <see cref="KeepAwake"/>）。
    /// </summary>
    void Run(Action<IPadInput, CancellationToken> draw, bool keepAwake, CancellationToken token);
}

/// <summary>
/// 远程画板：手柄输入经前台 pad 会话（WebSocket）发到后台 server，由 server 应用到设备。
/// v1 中画板不独占运行租约，脚本若在绘制期间启动，手动输入会被 server 拒绝。
/// </summary>
public sealed class RemoteDrawingRunner(IControllerDevice controller) : IDrawingRunner
{
    public bool IsConnected => controller.InputConnected;

    public void Run(Action<IPadInput, CancellationToken> draw, bool keepAwake, CancellationToken token)
    {
        using KeepAwake? awake = keepAwake ? KeepAwake.Acquire() : null;
        IPadInput pad = controller.CreatePad();
        draw(pad, token);
    }
}