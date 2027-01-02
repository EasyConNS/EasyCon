using Avalonia;
using EasyCon.Native;
using EasyCon2.Avalonia.Services;
using System;

namespace EasyCon2.Avalonia;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        NativeLibraryBootstrap.EnsureRegistered();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UsePlatformWindowFrame()
            .WithInterFont()
            .LogToTrace();
}