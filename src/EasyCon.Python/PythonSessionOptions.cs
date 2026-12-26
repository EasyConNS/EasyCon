#nullable enable

namespace EasyCon.Python;

/// <summary>单次 Python 会话配置。</summary>
public sealed record PythonSessionOptions
{
    /// <summary>显式指定 libpython 共享库路径；为空时自动探测。</summary>
    public string? PythonDllPath { get; init; }

    /// <summary>显式指定内置 Python 包目录（含 <c>easycon/</c> 的 <c>pylib</c> 目录）。</summary>
    public string? LibraryDirectory { get; init; }

    /// <summary>项目根目录（用于默认插件发现与 <c>sys.path</c> 搜索路径）。</summary>
    public string? ProjectDirectory { get; init; }

    /// <summary>
    /// 是否自动加载项目 <c>plugins/</c> 下的插件（autoexec）。
    /// 安全默认 false：第三方插件包含任意代码，必须显式开启或显式指定插件。
    /// </summary>
    public bool EnablePlugins { get; init; }

    /// <summary>自定义插件根目录；默认 <c>&lt;ProjectDirectory 或脚本目录&gt;/plugins</c>。</summary>
    public string? PluginsDirectory { get; init; }

    /// <summary>用户显式指定要加载的插件目录或 <c>ezcon_plugin.toml</c> 路径（不受 autoexec 开关限制）。</summary>
    public IReadOnlyList<string> PreloadPlugins { get; init; } = Array.Empty<string>();

    /// <summary>脚本主体结束后是否继续泵送非持久 timer 直到无待执行任务或调用 <c>easycon.quit()</c>。</summary>
    public bool DrainTimers { get; init; } = true;

    /// <summary>脚本命令行参数（追加在 <c>sys.argv</c> 脚本名之后）。</summary>
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();

    /// <summary>插件生命周期与内部日志回调；为空时走 console 端口或宿主标准输出。</summary>
    public Action<string>? Log { get; init; }
}