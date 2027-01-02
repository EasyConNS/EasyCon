#nullable enable
using EasyCon.Native;
using MaaFramework.Binding;
using System.Runtime.CompilerServices;

namespace EasyCon.Core.Maa;

/// <summary>首次加载 Maa 原生库前登记发布布局中的 native/ 搜索目录。</summary>
internal static class MaaNativeBootstrap
{
    private static int _initialized;

    [ModuleInitializer]
    internal static void Init() => EnsureInitialized();

    internal static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
            return;
        NativeLibraryBootstrap.EnsureRegistered();
        string nativeDirectory = NativeLibraryBootstrap.NativeDirectory;
        if (!Directory.Exists(nativeDirectory))
            return;
        try
        {
            NativeBindingContext.AppendNativeLibrarySearchPaths(new string[] { nativeDirectory });
        }
        catch (InvalidOperationException)
        {
            // Maa 原生库已加载时不能再修改搜索路径，保留既有加载结果。
        }
    }
}