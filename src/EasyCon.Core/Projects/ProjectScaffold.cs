#nullable enable
using EasyCon.Python;
using System.Text;

namespace EasyCon.Core.Projects;

/// <summary>脚手架布局路径（相对项目根；与运行时识别规则对齐：docs/Script.md §11、
/// ModuleGraphBuilder R3 自动导入、ECCore.ImgDir 标签目录、models/ 为脚本相对路径约定）。</summary>
public static class ProjectLayout
{
    /// <summary>主脚本文件名（同目录可并列多个主脚本，各自独立编译）。</summary>
    public const string MainFile = "main.ecs";

    /// <summary>库目录：主脚本同目录 lib/*.ecs 自动导入（R3），无需 IMPORT。</summary>
    public const string LibDir = "lib";

    /// <summary>示例库模块相对路径（lib/ 内模块与 main 之间同目录互见/自动导入）。</summary>
    public const string ModuleFile = "lib/mod1.ecs";

    /// <summary>模型资产目录（运行约定：脚本按项目相对路径引用，如 NET_LOAD("models/...")）。</summary>
    public const string ModelsDir = "models";

    /// <summary>识图标签目录（唯一识别名，见 <see cref="ECCore.ImgDir"/>；init 生成空目录）。</summary>
    public const string LabelsDir = ECCore.ImgDir;
}

/// <summary>Python 脚手架布局路径（由 <c>initpy</c> 命令生成；相对项目根）。</summary>
public static class PythonScaffoldLayout
{
    /// <summary>Python 示例主脚本相对路径（通过 <c>ezcon py main.py</c> 或编辑器打开后运行）。</summary>
    public const string MainPyFile = "main.py";

    /// <summary>插件根目录（autoexec 默认关闭，须显式加载或开启）。</summary>
    public const string PluginsDir = "plugins";

    /// <summary>示例插件目录。</summary>
    public const string HelloPluginDir = PluginsDir + "/hello_ezcon";

    /// <summary>示例插件 manifest 相对路径。</summary>
    public const string PluginManifestFile = HelloPluginDir + "/ezcon_plugin.toml";

    /// <summary>示例插件 Python 入口相对路径。</summary>
    public const string PluginInitFile = HelloPluginDir + "/__init__.py";

    /// <summary>Python 类型存根目录（Pylance/Pyright 默认识别 typings/ 下的 easycon/*.pyi）。</summary>
    public const string TypingsDir = "typings";

    /// <summary>typings/ 下的 easycon 包目录。</summary>
    public const string TypingsPackageDir = TypingsDir + "/easycon";
}

/// <summary>init 命令的执行结果。</summary>
public sealed class ScaffoldResult
{
    public required string RootPath { get; init; }

    /// <summary>已创建的目录（相对项目根）。</summary>
    public List<string> CreatedDirectories { get; } = [];

    /// <summary>已存在并保留的目录（相对项目根）。</summary>
    public List<string> ExistingDirectories { get; } = [];

    /// <summary>已创建的文件（相对项目根）。</summary>
    public List<string> CreatedFiles { get; } = [];

    /// <summary>冲突项：已存在且未被覆盖的路径（相对项目根）。</summary>
    public List<string> Conflicts { get; } = [];

    /// <summary>IO/权限失败信息；非 null 时 <see cref="Success"/> 为 false。</summary>
    public string? Error { get; internal set; }

    public bool Success => Conflicts.Count == 0 && Error == null;
}

/// <summary>
/// 脚本项目脚手架：初始化基础项目框架（main.ecs + lib/mod1.ecs + models/ + ImgLabel/）。
/// 目录即包（类 Go）：main 同目录 lib/*.ecs 自动可见；ImgLabel/ 只识别顶层 *.IL；
/// models/ 只是脚本相对路径约定，无运行时识别。预检发现冲突时不写入；默认不覆盖并发新建的文件。
/// </summary>
public static class ProjectScaffold
{
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public const string MainTemplate =
        """
        # main.ecs — 伊机控脚本项目入口
        # 目录约定：
        #   lib/*.ecs      自动导入，可直接调用其中的 FUNC（本例 ADD 在 lib/mod1.ecs）
        #   ImgLabel/*.IL  识图标签（可留空）
        #   models/        本地模型/字典资产（可留空；脚本按项目相对路径引用）
        #
        # 运行：在项目根目录执行
        #   ezcon run main.ecs --port mock
        # 编译：ezcon compile main.ecs
        #
        # 如需 Python 脚本与插件，请额外运行：ezcon initpy

        $sum = ADD(1, 2)
        PRINT "欢迎使用伊机控"
        PRINT "ADD(1, 2) = " & $sum
        """;

    public const string ModuleTemplate =
        """
        # lib/mod1.ecs — 项目库模块（main 自动可见，无需 IMPORT）
        FUNC ADD($a, $b):INT
            RETURN $a + $b
        ENDFUNC
        """;

    /// <summary>
    /// 初始化 ECS 项目框架（main.ecs + lib/mod1.ecs + models/ + ImgLabel/）。
    /// rootPath 不存在时自动创建；已存在时只补缺失项。
    /// 预检发现模板文件已存在（force=false），或文件/目录位置被另一种类型占据时，不做任何写入。
    /// 默认不覆盖预检后并发新建的文件；IO 失败可能保留已完成项，记录于结果中。
    /// force 仅覆盖模板文件，不删除/清空任何目录。
    /// Python 相关脚手架（main.py / plugins/ / typings/）由 <c>initpy</c>（<see cref="PythonScaffold.Create"/>）单独生成。
    /// </summary>
    public static ScaffoldResult Create(string rootPath, bool force = false)
    {
        string root = Path.GetFullPath(rootPath);

        // 路径目标是已存在文件（如 init a.txt）→ 直接拒绝
        if (File.Exists(root))
            return new ScaffoldResult { RootPath = root, Error = $"目标路径是文件而非目录: {root}" };

        string[] dirs = [ProjectLayout.LibDir, ProjectLayout.ModelsDir, ProjectLayout.LabelsDir];
        string[] files = [ProjectLayout.MainFile, ProjectLayout.ModuleFile];

        var result = new ScaffoldResult { RootPath = root };

        // 目录占用预检：目录位置被同名文件占据属硬错误（--force 也不删除文件）
        foreach (string dir in dirs)
        {
            string full = Path.Combine(root, dir);
            if (File.Exists(full))
                return new ScaffoldResult { RootPath = root, Error = $"目录位置被文件占据: {full}" };
        }

        // 模板位置被目录占据时始终拒绝；force 只允许覆盖文件。
        foreach (string file in files)
        {
            string full = Path.Combine(root, file);
            if (Directory.Exists(full))
                return new ScaffoldResult { RootPath = root, Error = $"文件位置被目录占据: {full}" };
            if (!force && File.Exists(full))
                result.Conflicts.Add(file);
        }
        if (result.Conflicts.Count > 0)
            return result;

        try
        {
            Directory.CreateDirectory(root);
            foreach (string dir in dirs)
            {
                string full = Path.Combine(root, dir);
                if (Directory.Exists(full))
                    result.ExistingDirectories.Add(dir);
                else
                {
                    Directory.CreateDirectory(full);
                    result.CreatedDirectories.Add(dir);
                }
            }
            WriteTemplate(Path.Combine(root, ProjectLayout.MainFile), MainTemplate, force);
            result.CreatedFiles.Add(ProjectLayout.MainFile);
            WriteTemplate(Path.Combine(root, ProjectLayout.ModuleFile), ModuleTemplate, force);
            result.CreatedFiles.Add(ProjectLayout.ModuleFile);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Error = ex.Message;
            return result;
        }
    }

    /// <summary>统一 UTF-8 无 BOM + LF + 结尾换行，避免检出平台 EOL 影响生成结果。</summary>
    static void WriteTemplate(string path, string content, bool force)
    {
        // CreateNew 将不覆盖保证放在写入时，避免预检后并发创建的文件被截断。
        using FileStream stream = new(path, force ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
        using StreamWriter writer = new(stream, Utf8NoBom);
        writer.Write(content.Replace("\r\n", "\n") + "\n");
    }

    internal static void WriteTemplateInternal(string path, string content, bool force) => WriteTemplate(path, content, force);
}

/// <summary>
/// Python 脚手架：<c>initpy</c> 命令生成 Python 脚本入口（main.py）、示例插件（plugins/hello_ezcon/）
/// 与类型存根（typings/easycon/*.pyi）。可单独在任意目录（含已 <c>init</c> 过的目录）运行。
/// 预检发现模板文件已存在（force=false）时不做任何写入；force 仅覆盖文件，不删除目录。
/// </summary>
public static class PythonScaffold
{
    public const string MainPyTemplate =
        """
        # main.py — 伊机控 Python 脚本入口
        # 类型提示：typings/easycon/*.pyi 已由 initpy 生成（VS Code 安装 Pylance 后自动提示）。
        # 运行：
        #   ezcon py main.py --port mock          # 虚拟手柄试运行
        #   ezcon py main.py --port COM22         # 指定串口真实手柄
        # 插件：默认不自动加载，需命令行 --plugin / --enable-plugins 显式开启。
        # 显式加载项目内示例插件（plugins/hello_ezcon/ezcon_plugin.toml）：
        #   ezcon py main.py --plugin plugins/hello_ezcon

        import easycon


        def main():
            print("欢迎使用伊机控 Python 脚本")
            # easycon.pad.click_buttons(easycon.pad.A, 100)  # 连接手柄后取消注释即可按键
            # 多按键用 + 相加，例如同时按 A+B：easycon.pad.click_buttons(easycon.pad.A + easycon.pad.B, 50)
            timer_id = easycon.timers.register(lambda: print("定时器触发一次"), 0.2, repeat=False)
            _ = timer_id


        main()
        """;

    public const string PluginManifestTemplate =
        """
        # ezcon_plugin.toml — EasyCon Python 插件清单
        # permissions 目前是用户知情/同意声明，不是操作系统沙箱。
        id = "hello_ezcon"
        version = "1.0.0"
        api_version = "1.0"
        entry = "__init__.py"
        permissions = ["console", "timers"]
        """;

    public const string PluginInitTemplate =
        """
        # __init__.py — EasyCon Python 示例插件
        # 加载方式（默认不会自动执行）：ezcon py script.py --plugin plugins/hello_ezcon
        # 卸载由宿主会话结束时统一执行（unregister()）。

        import easycon

        _timer_id = None


        def _on_tick(greeting):
            print(f"[hello_ezcon] {greeting}")
            return False  # 返回 False 只执行一次后自动注销


        def register():
            global _timer_id
            print("[hello_ezcon] register: 插件已注册")
            # 定时器由 C# 主脚本线程泵送；interval 单位秒
            _timer_id = easycon.timers.register(_on_tick, 0.5, "定时器回调就绪", repeat=False)


        def unregister():
            global _timer_id
            if _timer_id is not None:
                easycon.timers.unregister(_timer_id)
                _timer_id = None
            print("[hello_ezcon] unregister: 插件已卸载")
        """;

    /// <summary>
    /// 生成 Python 脚手架（main.py + plugins/hello_ezcon/ + typings/easycon/*.pyi）。
    /// rootPath 不存在时自动创建；已存在时只补缺失项。
    /// 预检发现模板文件已存在（force=false）时不做任何写入。
    /// force 仅覆盖模板文件，不删除/清空任何目录。
    /// </summary>
    public static ScaffoldResult Create(string rootPath, bool force = false)
    {
        string root = Path.GetFullPath(rootPath);

        if (File.Exists(root))
            return new ScaffoldResult { RootPath = root, Error = $"目标路径是文件而非目录: {root}" };

        string[] dirs = [PythonScaffoldLayout.PluginsDir, PythonScaffoldLayout.HelloPluginDir];
        string pluginManifestFile = PythonScaffoldLayout.PluginManifestFile;
        string pluginInitFile = PythonScaffoldLayout.PluginInitFile;
        var stubFiles = new (string RelativePath, string Content)[]
        {
            (Path.Combine(PythonScaffoldLayout.TypingsPackageDir, "__init__.pyi"), PythonStubGenerator.GenerateMainStub().TrimEnd('\n')),
            (Path.Combine(PythonScaffoldLayout.TypingsPackageDir, "timers.pyi"), PythonStubGenerator.GenerateTimersStub().TrimEnd('\n')),
            (Path.Combine(PythonScaffoldLayout.TypingsPackageDir, "errors.pyi"), PythonStubGenerator.GenerateErrorsStub().TrimEnd('\n')),
        };
        string[] files = [PythonScaffoldLayout.MainPyFile, pluginManifestFile, pluginInitFile];
        string[] allFileKeys = files.Concat(stubFiles.Select(s => s.RelativePath)).ToArray();

        var result = new ScaffoldResult { RootPath = root };

        foreach (string dir in dirs)
        {
            string full = Path.Combine(root, dir);
            if (File.Exists(full))
                return new ScaffoldResult { RootPath = root, Error = $"目录位置被文件占据: {full}" };
        }

        foreach (string file in allFileKeys)
        {
            string full = Path.Combine(root, file);
            if (Directory.Exists(full))
                return new ScaffoldResult { RootPath = root, Error = $"文件位置被目录占据: {full}" };
            if (!force && File.Exists(full))
                result.Conflicts.Add(file);
        }
        if (result.Conflicts.Count > 0)
            return result;

        try
        {
            Directory.CreateDirectory(root);
            foreach (string dir in dirs)
            {
                string full = Path.Combine(root, dir);
                if (Directory.Exists(full))
                    result.ExistingDirectories.Add(dir);
                else
                {
                    Directory.CreateDirectory(full);
                    result.CreatedDirectories.Add(dir);
                }
            }
            ProjectScaffold.WriteTemplateInternal(Path.Combine(root, PythonScaffoldLayout.MainPyFile), MainPyTemplate, force);
            result.CreatedFiles.Add(PythonScaffoldLayout.MainPyFile);
            ProjectScaffold.WriteTemplateInternal(Path.Combine(root, pluginManifestFile), PluginManifestTemplate, force);
            result.CreatedFiles.Add(pluginManifestFile);
            ProjectScaffold.WriteTemplateInternal(Path.Combine(root, pluginInitFile), PluginInitTemplate, force);
            result.CreatedFiles.Add(pluginInitFile);
            foreach ((string rel, string content) in stubFiles)
            {
                string full = Path.Combine(root, rel);
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                ProjectScaffold.WriteTemplateInternal(full, content, force);
                result.CreatedFiles.Add(rel);
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Error = ex.Message;
            return result;
        }
    }
}