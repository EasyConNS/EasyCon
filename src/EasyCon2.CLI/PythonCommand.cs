#nullable enable

using EasyCon.Capture;
using EasyCon.Core;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Core.Hosting;
using EasyCon.Core.Maa;
using EasyCon.Core.Notifications;
using EasyCon.Core.Scripting;
using EasyCon.Python;
using EasyCon.Script;
using EasyScript;
using OpenCvSharp;
using System.CommandLine;

namespace EasyCon2.CLI;

/// <summary>ezcon py：运行 Python 脚本（对应 blender -b --python）；ezcon pyi：生成 easycon 模块 .pyi 存根与参考文档；ezcon initpy：生成 Python 脚手架（main.py / plugins/ / typings/）。</summary>
public static class PythonCommand
{
    public static Command Create(MaaHostSession maaHost)
    {
        var command = new Command("py", "运行 Python 脚本（嵌入式 CPython，支持 easycon 能力模块与插件）");
        var fileArgument = new Argument<string?>("file")
        {
            Description = "要执行的 .py 文件（可用 --expr 替代）",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => null,
        };
        var exprOption = new Option<string?>("--expr", "-e") { Description = "直接执行 Python 代码片段（不指定脚本文件）" };
        var pythonDllOption = new Option<string?>("--python-dll") { Description = "CPython 共享库路径（也可用 EZCON_PYTHON_DLL 环境变量）" };
        var pluginOption = new Option<string[]>("--plugin") { Description = "显式加载的插件目录或 ezcon_plugin.toml 路径（可多次指定）", AllowMultipleArgumentsPerToken = true };
        var enablePluginsOption = new Option<bool>("--enable-plugins") { Description = "启用项目 plugins/ 目录自动加载（autoexec，默认关闭）", DefaultValueFactory = _ => false };
        var drainTimersOption = new Option<bool>("--drain-timers") { Description = "脚本主体结束后继续泵送非持久定时器直至完成或 easycon.quit()", DefaultValueFactory = _ => true };
        var noStubsOption = new Option<bool>("--no-typings") { Description = "不在脚本目录 typings/ 下刷新 easycon .pyi 存根", DefaultValueFactory = _ => false };

        var portOption = new Option<string>("--port", "-p")
        {
            Description = "联机设备端口；传 mock 使用虚拟单片机（无硬件试跑）",
            DefaultValueFactory = _ => "COM22",
        };
        var deviceIdOption = new Option<int>("--device", "-d") { Description = "视频采集卡序号", DefaultValueFactory = _ => 0 };
        var deviceTypeOption = new Option<VideoCaptureAPIs>("--videotype", "-vt") { Description = "采集卡类型", DefaultValueFactory = _ => VideoCaptureAPIs.ANY };
        var argsOption = new Option<string[]>("--args") { Description = "传给脚本的 sys.argv 参数列表", AllowMultipleArgumentsPerToken = true };

        command.Arguments.Add(fileArgument);
        command.Options.Add(exprOption);
        command.Options.Add(pythonDllOption);
        command.Options.Add(pluginOption);
        command.Options.Add(enablePluginsOption);
        command.Options.Add(drainTimersOption);
        command.Options.Add(noStubsOption);
        command.Options.Add(portOption);
        command.Options.Add(deviceIdOption);
        command.Options.Add(deviceTypeOption);
        command.Options.Add(argsOption);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            string? file = parseResult.GetValue(fileArgument);
            string? expr = parseResult.GetValue(exprOption);
            if (string.IsNullOrWhiteSpace(file) && string.IsNullOrWhiteSpace(expr))
            {
                Console.Error.WriteLine("错误: 请提供 .py 脚本路径，或使用 --expr/-e 传入 Python 代码");
                return 1;
            }
            if (!string.IsNullOrWhiteSpace(file))
            {
                file = Path.GetFullPath(file);
                if (!File.Exists(file))
                {
                    Console.Error.WriteLine($"错误: 脚本文件不存在: {file}");
                    return 1;
                }
            }

            string code = !string.IsNullOrWhiteSpace(file) ? File.ReadAllText(file) : expr!;
            string? scriptDir = file != null ? Path.GetDirectoryName(file) : Directory.GetCurrentDirectory();
            var outdap = new ConsoleOutAdapter();
            string COM = parseResult.GetValue(portOption) ?? "COM22";
            bool isMock = COM.Equals("mock", StringComparison.OrdinalIgnoreCase);

            using AlertService alertService = new(
                resultLogger: message => outdap.Print(message),
                imageProvider: () =>
                {
                    using FrameLease? lease = maaHost.Frames.AcquireLatest();
                    return NotificationImage.FromFrame(lease?.Mat);
                });
            outdap.AlertService = alertService;

            var sessionOptions = new PythonSessionOptions
            {
                PythonDllPath = parseResult.GetValue(pythonDllOption),
                ProjectDirectory = scriptDir,
                DrainTimers = parseResult.GetValue(drainTimersOption),
                EnablePlugins = parseResult.GetValue(enablePluginsOption),
                PreloadPlugins = parseResult.GetValue(pluginOption) ?? Array.Empty<string>(),
                Arguments = parseResult.GetValue(argsOption) ?? Array.Empty<string>(),
                Log = msg => outdap.Print(msg),
            };

            string runLabel = file ?? "<expr>";
            outdap.Info($"==>开始执行 Python 脚本：{runLabel}（Python DLL：{sessionOptions.PythonDllPath ?? "自动探测"}）");

            try
            {
                HostRunResult result = maaHost.Runs.Run("python", Path.GetFullPath(runLabel == "<expr>" ? Path.Combine(scriptDir ?? ".", "<expr>.py") : runLabel), false, cancellationToken, scope =>
                {
                    FrameDelegate? frameDelegate = maaHost.Frames.CaptureConnected
                        ? FrameDelegateFactory.CreateFrame(() => scope.AcquireFrame(maaHost.Frames.AcquireLatest))
                        : null;

                    using CapabilityLease capabilityLease = ScriptHostAssembler.Assemble(new ScriptHostContext
                    {
                        PadInput = isMock
                            ? new PadInputAdapter(new MockGamePad())
                            : maaHost.Controller.InputConnected
                                ? scope.CreatePad()
                                : null,
                        Console = new EasyCon.Core.Capabilities.ConsoleIoAdapter(outdap),
                        Frame = frameDelegate,
                        Roi = MatExtensions.CropBase64,
                        MaaOcrProfilePath = null,
                        CancellationToken = scope.Token,
                        Args = sessionOptions.Arguments.ToArray(),
                        AppDir = AppDomain.CurrentDomain.BaseDirectory,
                        ScriptDirectory = scriptDir,
                    });

                    if (!parseResult.GetValue(noStubsOption) && scriptDir != null)
                    {
                        try
                        {
                            PythonScriptRunner.WriteTypings(Path.Combine(scriptDir, "typings"));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            outdap.Warn($"typings 存根写入跳过: {ex.Message}");
                        }
                    }

                    try
                    {
                        PythonScriptRunner.Run(code, file ?? "<expr>", sessionOptions, capabilityLease.Capabilities, message => outdap.Print(message), scope.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (PythonScriptException pyEx)
                    {
                        outdap.Error(string.IsNullOrWhiteSpace(pyEx.PythonTraceback) ? pyEx.Message : pyEx.PythonTraceback.Trim());
                        throw new ControllerOperationException("python-script-error", pyEx.Message);
                    }
                    catch (Exception ex)
                    {
                        outdap.Error($"Python 运行异常: {ex.Message}");
                        throw new ControllerOperationException("python-runtime-error", ex.Message);
                    }
                }, requiresCapture: false, compatibilityProfile: LegacyCompatibilityProfile.LegacyCli.ToString());

                outdap.Info($"Python 运行结束：{result.BusinessStatus}");
                return result.BusinessStatus == "Succeeded" ? 0 : 1;
            }
            catch (OperationCanceledException)
            {
                outdap.Warn("Python 脚本已取消");
                return 130;
            }
            catch (ControllerOperationException ex)
            {
                outdap.Error($"运行失败: {ex.Message}");
                return 1;
            }
            catch (Exception ex)
            {
                outdap.Error($"运行失败: {ex.Message}");
                return 1;
            }
        });
        return command;
    }

    public static Command CreateStubs()
    {
        var command = new Command("pyi", "生成 easycon Python 模块的 .pyi 存根与 Markdown API 参考文档（无需启动 CPython）");
        var outOption = new Option<string>("--output", "-o")
        {
            Description = "输出根目录（其下生成 easycon/*.pyi 与 python-api.md）",
            DefaultValueFactory = _ => Path.Combine(Directory.GetCurrentDirectory(), "typings"),
        };
        command.Options.Add(outOption);
        command.SetAction(parseResult =>
        {
            string output = Path.GetFullPath(parseResult.GetValue(outOption)!);
            IReadOnlyList<string> files = PythonStubGenerator.WriteStubsTo(output);
            foreach (string f in files)
                Console.WriteLine(f.EndsWith(".pyi", StringComparison.Ordinal) ? $"已生成存根: {f}" : $"已生成文档: {f}");
            return 0;
        });
        return command;
    }

    /// <summary>initpy：生成 Python 脚手架（main.py / plugins/hello_ezcon/ / typings/easycon/*.pyi）。独立于 init，可单独在任意目录运行。</summary>
    public static Command CreateInitPy()
    {
        var command = new Command("initpy", "生成 Python 脚手架（main.py / plugins/ / typings/easycon/*.pyi；独立于 init）");
        var pathArgument = new Argument<string>("path")
        {
            Description = "项目目录；缺省为当前目录",
            DefaultValueFactory = _ => ".",
        };
        var forceOption = new Option<bool>("--force", "-f")
        {
            Description = "覆盖已存在的 Python 脚手架文件（main.py / plugins/ / typings/；不删除任何目录）",
            DefaultValueFactory = _ => false,
        };
        command.Arguments.Add(pathArgument);
        command.Options.Add(forceOption);
        command.SetAction(parseResult =>
        {
            string path = parseResult.GetValue(pathArgument)!;
            bool force = parseResult.GetValue(forceOption);
            EasyCon.Core.Projects.ScaffoldResult result;
            try
            {
                result = EasyCon.Core.Projects.PythonScaffold.Create(path, force);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                Console.Error.WriteLine($"错误: 无效项目路径: {ex.Message}");
                return 1;
            }

            if (!result.Success)
            {
                if (result.Error != null)
                {
                    Console.Error.WriteLine($"错误: {result.Error}");
                    foreach (string dir in result.CreatedDirectories)
                        Console.Error.WriteLine($"  已创建目录  {Display(result.RootPath, dir)}/");
                    foreach (string file in result.CreatedFiles)
                        Console.Error.WriteLine($"  已写入文件  {Display(result.RootPath, file)}");
                }
                else
                {
                    Console.Error.WriteLine("错误: 目标已存在以下文件，未做任何修改：");
                    foreach (string conflict in result.Conflicts)
                        Console.Error.WriteLine($"  {Display(result.RootPath, conflict)}");
                    Console.Error.WriteLine("使用 --force 覆盖，或换一个空目录。");
                }
                return 1;
            }

            Console.WriteLine($"已初始化 Python 脚手架: {result.RootPath}");
            foreach (string dir in result.CreatedDirectories)
                Console.WriteLine($"  创建目录  {Display(result.RootPath, dir)}/");
            foreach (string dir in result.ExistingDirectories)
                Console.WriteLine($"  已存在    {Display(result.RootPath, dir)}/（保留）");
            foreach (string file in result.CreatedFiles)
                Console.WriteLine($"  写入文件  {Display(result.RootPath, file)}");
            Console.WriteLine();
            Console.WriteLine("下一步:");
            Console.WriteLine($"  cd {result.RootPath}");
            Console.WriteLine("  ezcon py main.py --port mock");
            return 0;
        });
        return command;
    }

    static string Display(string root, string relative) => relative.Replace('\\', '/');
}