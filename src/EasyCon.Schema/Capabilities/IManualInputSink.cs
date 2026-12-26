using EasyDevice;
using EasyScript;

namespace EasyCon.Core.Capabilities;

/// <summary>
/// 手动输入 sink：SDLBinder 只依赖此端口，不感知 Maa/Core；
/// IControllerSession 与 Client 的 pad 会话适配层均可实现它。
/// </summary>
public interface IManualInputSink
{
    bool CanAcceptManualInput { get; }
    void Down(ECKey key);
    void Up(ECKey key);
    void LeftDirection(DirectionKey key, bool down);
    void RightDirection(DirectionKey key, bool down);
    void HatDirection(DirectionKey key, bool down);
    void ApplyReport(SwitchReport report);
    void Reset();
}