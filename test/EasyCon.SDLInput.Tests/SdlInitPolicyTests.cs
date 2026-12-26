using SDL;
using System.Runtime.InteropServices;

namespace EasyCon.SDLInput.Tests;

/// <summary>校验各平台 SDL 子系统初始化策略与降级路径（纯策略，不加载原生库）。</summary>
[TestFixture]
public class SdlInitPolicyTests
{
    [Test]
    public void MacOS_InitializesGamepadOnly()
    {
        SDL_InitFlags flags = SdlInitPolicy.GetPreferredFlags(OSPlatform.OSX);

        Assert.That(flags, Is.EqualTo(SDL_InitFlags.SDL_INIT_GAMEPAD));
        Assert.That(flags.HasFlag(SDL_InitFlags.SDL_INIT_VIDEO), Is.False);
    }

    [Test]
    public void WindowsAndLinux_InitializeVideoAndGamepad()
    {
        SDL_InitFlags expected = SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_GAMEPAD;

        Assert.Multiple(() =>
        {
            Assert.That(SdlInitPolicy.GetPreferredFlags(OSPlatform.Windows), Is.EqualTo(expected));
            Assert.That(SdlInitPolicy.GetPreferredFlags(OSPlatform.Linux), Is.EqualTo(expected));
        });
    }

    [Test]
    public void Fallback_KeepsGamepadWhenVideoWasRequested()
    {
        SDL_InitFlags preferred = SDL_InitFlags.SDL_INIT_VIDEO | SDL_InitFlags.SDL_INIT_GAMEPAD;

        Assert.That(SdlInitPolicy.GetFallbackFlags(preferred), Is.EqualTo(SDL_InitFlags.SDL_INIT_GAMEPAD));
    }

    [Test]
    public void Fallback_IsNullWhenVideoWasNotRequested()
    {
        Assert.That(SdlInitPolicy.GetFallbackFlags(SDL_InitFlags.SDL_INIT_GAMEPAD), Is.Null);
    }
}