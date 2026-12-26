#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EasyCon.Python;

/// <summary>定位可供 Python.NET 加载的 CPython 动态库（优先 python3.13，回退 3.12/3.11）。</summary>
public static class PythonDllLocator
{
    public const string EnvironmentVariable = "EZCON_PYTHON_DLL";

    private static readonly string[] SupportedVersions = ["3.13", "3.12", "3.11"];

    public static string Resolve(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return RequireFile(explicitPath, "--python-dll");
        }

        string? fromEnv = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return RequireFile(fromEnv, EnvironmentVariable);
        }

        foreach (string version in SupportedVersions)
        {
            if (TryProbeInterpreter($"python{version}", out string? dllPath))
            {
                return dllPath!;
            }
            if (OperatingSystem.IsWindows() && TryProbeInterpreter($"py", $"-{version}", out string? pyLauncherDll))
            {
                return pyLauncherDll!;
            }
        }

        if (TryProbeInterpreter("python3", out string? python3Path))
        {
            return python3Path!;
        }

        foreach (string candidate in EnumerateWellKnownPaths())
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException(
            "未找到 CPython 3.11–3.13 共享库（libpython3.13.dylib / libpython3.13.so / python313.dll）。" +
            $"请安装 Python 3.13 并通过 {EnvironmentVariable} 环境变量或 --python-dll 指定共享库路径。");
    }

    public static bool TryResolve(out string? dllPath, out string? error)
    {
        try
        {
            dllPath = Resolve();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            dllPath = null;
            error = ex.Message;
            return false;
        }
    }

    private static string RequireFile(string path, string source)
    {
        string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"Python 共享库不存在（来源 {source}）：{full}", full);
        }

        return full;
    }

    private static bool TryProbeInterpreter(string executable, out string? dllPath)
        => TryProbeInterpreter(executable, null, out dllPath);

    private static bool TryProbeInterpreter(string executable, string? prefixArgs, out string? dllPath)
    {
        dllPath = null;
        // Exclude free-threaded builds (libpython3.13t / python313t) which pythonnet does not support.
        string arguments = OperatingSystem.IsWindows()
            ? "-c \"import sys,os; print(os.path.join(sys.exec_prefix,'python%d%d.dll'%sys.version_info[:2]) if sys.version_info >= (3,11) and sys.version_info[:2] <= (3,13) else '')\""
            : "-c \"import sysconfig,sys,os; p=os.path.join(sysconfig.get_config_var('LIBDIR') or os.path.join(sys.exec_prefix,'lib'), sysconfig.get_config_var('LDLIBRARY') or ('libpython%d.%d.so'%sys.version_info[:2])); print(p if sys.version_info >= (3,11) and sys.version_info[:2] <= (3,13) and 't.' not in os.path.basename(p) else '')\"";

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = prefixArgs is null ? arguments : prefixArgs + " " + arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };

            if (!process.Start())
            {
                return false;
            }

            Task<string> readTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }

            string output = readTask.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0 || output.Length == 0)
            {
                return false;
            }

            string firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
            // Skip free-threaded builds (libpython3.13t) which pythonnet does not support.
            if (firstLine.Contains("t.", StringComparison.Ordinal) && firstLine.Contains("libpython", StringComparison.Ordinal))
            {
                return false;
            }

            if (File.Exists(firstLine))
            {
                dllPath = Path.GetFullPath(firstLine);
                return true;
            }
        }
        catch
        {
            // Interpreter missing on PATH — fall through to next probe.
        }

        return false;
    }

    private static IEnumerable<string> EnumerateWellKnownPaths()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();

        foreach (string version in SupportedVersions)
        {
            string tag = version.Replace(".", string.Empty, StringComparison.Ordinal);
            if (OperatingSystem.IsMacOS())
            {
                candidates.Add($"/opt/homebrew/opt/python@{version}/lib/libpython{version}.dylib");
                candidates.Add($"/usr/local/opt/python@{version}/lib/libpython{version}.dylib");
            }
            else if (OperatingSystem.IsLinux())
            {
                candidates.Add($"/usr/lib/libpython{version}.so");
                candidates.Add($"/usr/lib/x86_64-linux-gnu/libpython{version}.so");
                candidates.Add($"/usr/local/lib/libpython{version}.so");
            }
            else if (OperatingSystem.IsWindows())
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                candidates.Add(Path.Combine(localAppData, "Programs", "Python", $"Python{tag}", $"python{tag}.dll"));
                candidates.Add(Path.Combine(programFiles, $"Python{tag}", $"python{tag}.dll"));
            }

            string uvRoot = Path.Combine(home, ".local", "share", "uv", "python");
            if (Directory.Exists(uvRoot))
            {
                foreach (string dir in Directory.EnumerateDirectories(uvRoot, $"cpython-{version}*")
                             .OrderByDescending(d => d, StringComparer.Ordinal))
                {
                    if (OperatingSystem.IsMacOS())
                    {
                        candidates.Add(Path.Combine(dir, "lib", $"libpython{version}.dylib"));
                    }
                    else if (OperatingSystem.IsLinux())
                    {
                        candidates.Add(Path.Combine(dir, "lib", $"libpython{version}.so.1.0"));
                        candidates.Add(Path.Combine(dir, "lib", $"libpython{version}.so"));
                    }
                    else if (OperatingSystem.IsWindows())
                    {
                        candidates.Add(Path.Combine(dir, $"python{tag}.dll"));
                    }
                }
            }
        }

        return candidates;
    }
}