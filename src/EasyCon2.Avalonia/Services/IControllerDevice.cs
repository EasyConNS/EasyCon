using EasyCon.Core.Capabilities;
using EasyDevice;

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

    bool Flash(byte[] bytes);
    bool RemoteStart();
    bool RemoteStop();
    int GetVersion();
    bool UnPair();
    bool ChangeAmiiboIndex(byte index);
    bool ChangeControllerMode(byte mode);
    bool ChangeControllerColor(byte[] color);
    bool SaveAmiibo(byte index, byte[] data);
    void StartRecord();
    void StopRecord();
    void PauseRecord();
    string GetRecordScript();
}