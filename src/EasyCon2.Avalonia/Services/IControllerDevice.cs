using EasyCon.Core.Capabilities;
using EasyCon.Protocol;
using EasyDevice;
using System.Threading;
using System.Threading.Tasks;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// UI 侧的手柄/单片机端口：替代 server/Core 内部的控制器会话。
/// 读状态来自 server 快照，手动输入经 pad WebSocket，旧版 MCU 动作经兼容端点。
/// </summary>
public interface IControllerDevice : IManualInputSink, IReporter
{
    bool InputConnected { get; }
    bool SupportsLegacyCommands { get; }
    string? FirmwareName { get; }
    string? FirmwareVersion { get; }
    bool? ConsoleConnected { get; }
    string? LastConnectionError { get; }
    string? InputEndpoint { get; }
    long InputEpoch { get; }
    long ConnectionEpoch { get; }
    bool ControllerConnected { get; }
    bool IsConnected();

    IPadInput CreatePad();

    /// <summary>
    /// 经手柄控制抽象下发单片机串口命令（烧录/清除/配对等）。实现层负责串口通讯；
    /// 与画板经 <see cref="IPadInput"/> 下发输入同构——功能侧只依赖本抽象，不直连设备服务。
    /// </summary>
    Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default);

    bool UnPair();
    bool ChangeAmiiboIndex(byte index);
    bool ChangeControllerMode(byte mode);
    bool ChangeControllerColor(byte[] color);
    bool SaveAmiibo(byte index, byte[] data);
}