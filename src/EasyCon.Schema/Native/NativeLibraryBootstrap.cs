#nullable enable
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace EasyCon.Native;

/// <summary>
/// 发布产物把各平台原生共享库统一收拢到程序目录下的 native/。
/// 这里为 P/Invoke 与显式 NativeLibrary.Load 提供统一的回退查找，并配置 Windows 依赖搜索目录。
/// </summary>
public static class NativeLibraryBootstrap
{
    private static int _registered;
    private static readonly string NativeDirectoryPath = Path.Combine(AppContext.BaseDirectory, "native");

    public static string NativeDirectory => NativeDirectoryPath;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0)
            return;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += static (_, libraryName) =>
            TryLoadNativeLibrary(libraryName, out IntPtr handle) ? handle : IntPtr.Zero;
        if (OperatingSystem.IsWindows() && Directory.Exists(NativeDirectoryPath))
            ConfigureWindowsSearchPath(NativeDirectoryPath);
    }

    public static string? FindNativeLibrary(string libraryName)
    {
        if (string.IsNullOrWhiteSpace(libraryName)
            || Path.IsPathRooted(libraryName)
            || libraryName.Contains('/')
            || libraryName.Contains('\\'))
            return null;
        if (!Directory.Exists(NativeDirectoryPath))
            return null;

        foreach (string candidate in CandidateFileNames(libraryName))
        {
            string path = Path.Combine(NativeDirectoryPath, candidate);
            if (File.Exists(path))
                return path;
        }

        if (OperatingSystem.IsLinux())
        {
            foreach (string prefix in LinuxVersionedPrefixes(libraryName))
            {
                string[] matches = Directory.GetFiles(NativeDirectoryPath, prefix + ".*");
                Array.Sort(matches, StringComparer.Ordinal);
                for (int i = matches.Length - 1; i >= 0; i--)
                {
                    if (IsVersionedSharedLibrary(matches[i], prefix))
                        return matches[i];
                }
            }
        }
        return null;
    }

    public static bool TryLoadNativeLibrary(string libraryName, out IntPtr handle)
    {
        string? path = FindNativeLibrary(libraryName);
        if (path is not null && NativeLibrary.TryLoad(path, out handle))
            return true;
        handle = IntPtr.Zero;
        return false;
    }

    private static IEnumerable<string> CandidateFileNames(string libraryName)
    {
        HashSet<string> seen = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        List<string> names = [];
        void Add(string name)
        {
            if (seen.Add(name))
                names.Add(name);
        }

        if (OperatingSystem.IsWindows())
        {
            Add(libraryName);
            if (!libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                Add(libraryName + ".dll");
        }
        else if (OperatingSystem.IsMacOS())
        {
            Add(libraryName);
            if (libraryName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                return names;
            Add(libraryName + ".dylib");
            if (!libraryName.StartsWith("lib", StringComparison.Ordinal))
                Add("lib" + libraryName + ".dylib");
        }
        else
        {
            Add(libraryName);
            if (libraryName.EndsWith(".so", StringComparison.OrdinalIgnoreCase))
                return names;
            Add(libraryName + ".so");
            if (!libraryName.StartsWith("lib", StringComparison.Ordinal))
                Add("lib" + libraryName + ".so");
        }
        return names;
    }

    private static IEnumerable<string> LinuxVersionedPrefixes(string libraryName)
    {
        string stem = libraryName;
        int versionIndex = stem.IndexOf(".so.", StringComparison.Ordinal);
        if (versionIndex > 0)
            stem = stem[..versionIndex];
        else if (stem.EndsWith(".so", StringComparison.Ordinal))
            stem = stem[..^3];
        yield return stem;
        if (!stem.StartsWith("lib", StringComparison.Ordinal))
            yield return "lib" + stem;
    }

    private static bool IsVersionedSharedLibrary(string path, string prefix)
    {
        string fileName = Path.GetFileName(path);
        if (!fileName.StartsWith(prefix + ".so.", StringComparison.Ordinal))
            return false;
        string suffix = fileName[(prefix.Length + 4)..];
        if (suffix.Length == 0)
            return false;
        foreach (char c in suffix)
        {
            if (c != '.' && !char.IsAsciiDigit(c))
                return false;
        }
        return true;
    }

    private static void ConfigureWindowsSearchPath(string directory)
    {
        try
        {
            // 让原生库内部按裸名再次 LoadLibrary 依赖时也能命中 native/（例如 OpenCV 的 ffmpeg 后端）
            SetDllDirectory(directory);
        }
        catch (Exception)
        {
            // 受限环境无法修改搜索路径时仍可依赖按完整路径加载的回退解析
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDllDirectory(string lpPathName);
}