#nullable enable

using System.Diagnostics;

namespace EasyCon.Client;

/// <summary>查找并启动同级 ezcon serve；UI 自己去连接它，不直接向它发命令。</summary>
internal static class ServerLauncher
{
    public static bool TryStart(ServerConnectionOptions options, out string? error)
    {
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
                Arguments = $"serve --port {options.BaseUri.Port} --exit-when-idle",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
            };
            using Process? started = Process.Start(info);
            if (started == null)
            {
                error = "启动后台服务失败: 进程未创建";
                return false;
            }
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

        // 3. PATH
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