#nullable enable
using EasyCon.Protocol;

namespace EasyCon.Server;

/// <summary>
/// Pad 会话与 ServerRuntime 之间的桥接回调：由 ServerRuntime 提供 owner 租约续期、
/// owner 绑定的 MCU/输入命令执行与烧录进度发布；PadSessionManager 不直接依赖 ServerRuntime。
/// </summary>
public sealed record PadOwnerBridge(
    Func<string, bool> TouchLease,
    Func<string, DeviceCommandRequest, CancellationToken, Task<DeviceCommandResultDto>> ExecuteCommandAsync,
    Func<string, string?>? GetScriptOwnerId = null,
    Action<string, McuFlashProgressDto>? FlashProgressChanged = null);