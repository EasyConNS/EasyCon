using SDL;
using System.Runtime.InteropServices;

namespace EasyCon.SDLInput;

/// <summary>
/// 平台 SDL 初始化策略：macOS 的 VIDEO 子系统（Cocoa）只能在主线程初始化，
/// 而 SDL 事件循环固定跑在后台线程，因此 macOS 只启用 GAMEPAD
/// （键盘输入走 VPadOverlay 的 Avalonia 事件，不依赖 SDL VIDEO）。
/// 其它平台的全局键盘捕获依赖 VIDEO，仍同时初始化 VIDEO | GAMEPAD。
/// </summary>
public static class SdlInitPolicy
{
    public static SDL_InitFlags GetPreferredFlags(OSPlatform os)
    {
        return os == OSPlatform.OSX
            ? SDL_InitFlags.SDL_INIT_GAMEPAD
            : SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_GAMEPAD;
    }

    public static SDL_InitFlags GetPreferredFlagsForCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS())
            return GetPreferredFlags(OSPlatform.OSX);
        if (OperatingSystem.IsWindows())
            return GetPreferredFlags(OSPlatform.Windows);
        if (OperatingSystem.IsLinux())
            return GetPreferredFlags(OSPlatform.Linux);
        return SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_GAMEPAD;
    }

    /// <summary>
    /// VIDEO 初始化失败时的降级 flags：保留手柄能力；首选已不含 VIDEO 时无可降级。
    /// </summary>
    public static SDL_InitFlags? GetFallbackFlags(SDL_InitFlags preferred)
    {
        return (preferred & SDL_InitFlags.SDL_INIT_VIDEO) != 0
            ? SDL_InitFlags.SDL_INIT_GAMEPAD
            : null;
    }
}