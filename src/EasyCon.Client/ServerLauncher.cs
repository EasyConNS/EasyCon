#nullable enable

using EasyCon.Protocol;
using System.Diagnostics;
using System.Text;

namespace EasyCon.Client;

/// <summary>查找并启动同级 ezcon serve；UI 自己去连接它，不直接向它发命令。</summary>
internal static class ServerLauncher
{
    public static bool TryStart(ServerConnectionOptions options, out Process? process, out string? error)
    {
        process = null;
        error = null;
        string? executable = FindExecutable(options.ServerExecutable);
        if (executable == null)
        {
            error = "未找到 ezcon（请构建 CLI，或手动运行 ezcon serve）";
            return false;
        }
        try
        {
            ProcessStartInfo info = new()
            {
                FileName = executable,
                Arguments = $"serve --port {options.BaseUri.Port} --parent-pid {options.ParentProcessId}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
            };
            Process? started = Process.Start(info);
            if (started == null)
            {
                error = "启动后台服务失败: 进程未创建";
                return false;
            }
            // 必须持续读取重定向管道，否则子进程写满缓冲区后会阻塞。
            started.OutputDataReceived += (_, _) => { };
            started.ErrorDataReceived += (_, _) => { };
            started.BeginOutputReadLine();
            started.BeginErrorReadLine();
            process = started;
            return true;
        }
        catch (Exception ex)
        {
            error = $"启动后台服务失败: {ex.Message}";
            return false;
        }
    }

    private static string? FindExecutable(string? explicitPath)
    {
        // 1. 显式指定的路径（最高优先级覆盖）
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        // 2. 程序自身目录：发布时 CLI 与 GUI 生成在同一目录，发布脚本统一重命名为 ezcon。
        string[] siblingNames = OperatingSystem.IsWindows()
            ? ["ezcon.exe"]
            : ["ezcon"];
        foreach (string name in siblingNames)
        {
            string sibling = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(sibling))
                return sibling;
        }

        // 3. 环境变量
        string? environment = Environment.GetEnvironmentVariable("EASYCON_SERVER_EXE");
        if (!string.IsNullOrWhiteSpace(environment) && File.Exists(environment))
            return environment;

        // 4. PATH
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string name in siblingNames)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }
}