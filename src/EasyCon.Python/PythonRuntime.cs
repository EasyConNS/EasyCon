#nullable enable

using Python.Runtime;
using PyEngine = global::Python.Runtime.PythonEngine;
using PyRuntime = global::Python.Runtime.Runtime;

namespace EasyCon.Python;

/// <summary>
/// 进程级共享 CPython 解释器生命周期。CPython 不可卸载，故解释器只初始化一次；
/// 会话隔离靠每次运行独立模块命名空间与 <c>sys.path</c>/<c>sys.modules</c>/<c>sys.stdout</c> 快照恢复完成。
/// </summary>
public static class PythonRuntime
{
    private static readonly object Sync = new();
    private static string? _initializedDllPath;

    public static string? InitializedDllPath
    {
        get { lock (Sync) { return _initializedDllPath; } }
    }

    public static string Version
    {
        get
        {
            EnsureInitialized();
            using (Py.GIL())
            {
                using PyObject version = Py.Import("sys").GetAttr("version");
                string raw = version.As<string>();
                int space = raw.IndexOf(' ');
                return space > 0 ? raw[..space] : raw;
            }
        }
    }

    public static void EnsureInitialized(string? pythonDllPath = null, string? libraryDirectory = null)
    {
        lock (Sync)
        {
            if (_initializedDllPath is null)
            {
                string dll = PythonDllLocator.Resolve(pythonDllPath);
                PyRuntime.PythonDLL = dll;
                Environment.SetEnvironmentVariable("PYTHONNET_PYDLL", dll);
                PyEngine.Initialize();
                // Release the init thread's GIL via pythonnet so script threads can enter with Py.GIL().
                // Every C# method called back from Python must also wrap PyObject access in Py.GIL()
                // (pythonnet releases GIL when entering a managed method call).
                PyEngine.BeginAllowThreads();
                _initializedDllPath = dll;
            }

            EnsureLibraryPathUnderLock(libraryDirectory);
        }
    }

    private static void EnsureLibraryPathUnderLock(string? libraryDirectory)
    {
        string? pylibDir = ResolveLibraryDirectory(libraryDirectory);
        if (pylibDir is null)
        {
            return;
        }

        using (Py.GIL())
        {
            using PyObject path = Py.Import("sys").GetAttr("path");
            using PyObject contains = Py.Import("operator").GetAttr("contains").Invoke(new PyObject[] { path, new PyString(pylibDir) });
            if (!contains.As<bool>())
            {
                path.InvokeMethod("insert", new PyObject[] { new PyInt(0), new PyString(pylibDir) });
            }
        }
    }

    /// <summary>解析包内 Python 支撑库 <c>pylib/</c>（含 <c>easycon/</c> 包）所在目录。</summary>
    public static string ResolveLibraryDirectory(string? explicitDirectory = null)
    {
        string? envDir = Environment.GetEnvironmentVariable("EZCON_PYTHON_LIB");
        foreach (string? candidate in EnumerateLibraryCandidates(explicitDirectory, envDir))
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                File.Exists(Path.Combine(candidate, "easycon", "__init__.py")))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new DirectoryNotFoundException(
            "未找到内置 Python 包目录 pylib（缺少 easycon/__init__.py）。" +
            "请确认发布产物包含 pylib 目录，或通过 libraryDirectory / EZCON_PYTHON_LIB 指定。");
    }

    private static IEnumerable<string?> EnumerateLibraryCandidates(string? explicitDirectory, string? envDir)
    {
        yield return explicitDirectory;
        yield return envDir;

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "pylib");
        yield return Path.Combine(baseDir, "..", "..", "pylib");

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "pylib");
            yield return Path.Combine(dir.FullName, "src", "EasyCon.Python", "pylib");
        }

        yield return Path.Combine(Directory.GetCurrentDirectory(), "pylib");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "src", "EasyCon.Python", "pylib");
    }
}