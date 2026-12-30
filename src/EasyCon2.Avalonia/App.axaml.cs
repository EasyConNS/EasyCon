using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using EasyCon.Capture.Audio;
using EasyCon.Client;
using EasyCon.Core.Config;
using EasyCon2.Avalonia.AlertConfig;
using EasyCon2.Avalonia.AudioLabels;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.DrawingBoard;
using EasyCon2.Avalonia.KeyMapping;
using EasyCon2.Avalonia.Mcp;
using EasyCon2.Avalonia.ModelsConfig;
using EasyCon2.Avalonia.Monitoring;
using EasyCon2.Avalonia.Scripting;
using EasyCon2.Avalonia.Services;
using EasyCon2.Avalonia.Shell;
using EasyCon2.Avalonia.VPad;
using ControllerService = EasyCon2.Avalonia.Services.ControllerService;
using CoreLogService = EasyCon2.Avalonia.Services.LogService;
using FrameLease = EasyCon.Client.FrameLease;

namespace EasyCon2.Avalonia;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var uiDispatcher = AvaloniaUiDispatcher.Instance;
            var logService = new CoreLogService(uiDispatcher);
            WireDiagnosticSinks(logService);

            // 语言字典必须在任何 ViewModel 构造之前合并（晚于合并会对 L10n.T 快照到 key 原文，且进程内不再更新）。
            SetLocale("zh_CN");

            // Core 层 VM 的本地化桥接到 App 的 L10n（保持单一译文来源）
            EasyCon2.Avalonia.Localization.L10nBridge.Resolver = EasyCon2.Avalonia.Markup.L10n.T;

            // 后台 server 是设备、采集与脚本运行的唯一所有者；UI 经 EasyCon.Client 连接，
            // 找不到健康 server 时自动拉起同级 ezcon serve。
            var server = new ConnectedServer(new ServerConnectionOptions());
            CancellationTokenSource appLifetime = new();
            var serverStatus = new ServerStatusViewModel(server, uiDispatcher, logService);
            server.LogReceived += line => logService.AddFormattedLog(line.Text, line.Color);
            var deviceService = new RemoteDeviceService(server, logService);
            var captureService = new RemoteCaptureService(server, logService);
            var recognitionService = new RemoteRecognitionService(server);
            _ = Task.Run(() => RunAlertStreamAsync(server, logService, appLifetime.Token));
            RemoteAudioCaptureSource audioSource = new(server);
            AudioHistoryBuffer audioHistory = new(audioSource);
            PadConnection drawingPad = new(server, "drawing");
            var scriptService = new RemoteScriptService(server, logService);
            server.Start();
            // Linux 平台暂无底层控制实现，先用 Mock 占位；VPadService（虚拟手柄）改为组合根构造后
            // 注入 ControllerService（其 ControllerAdapter 依赖 IScriptService，装配留在 App 侧），
            // 使 Services 层零 VPad 反向引用。
            var gamepad = deviceService.GetDevice();
            IControllerService controllerService = OperatingSystem.IsLinux()
                ? new MockControllerService()
                : new ControllerService(gamepad, new VPadService(gamepad, new VPadControllerAdapter(scriptService)));
            IDialogService dialogService = new DialogService();
            var windowService = new WindowService(logService);

            RegisterWindows(windowService, deviceService, logService, dialogService, server.Alerts);

            var mainWindowViewModel = new MainWindowViewModel(logService, deviceService, captureService, scriptService, controllerService, dialogService, windowService, uiDispatcher, new SkiaImageProcessor(), updateService: new GiteeUpdateService(), audioSource: audioSource, serverStatus: serverStatus, recognition: recognitionService, server: server);
            windowService.Register(WindowKeys.AudioLabels, () =>
            {
                AudioLabelEditorViewModel editor = new(audioHistory, new AudioPreview(), dialogService, uiDispatcher,
                    () => mainWindowViewModel.CurrentScriptPath);
                AudioLabelEditorWindow window = new() { DataContext = editor };
                window.Closed += (_, _) => editor.Dispose();
                window.Activated += (_, _) => editor.RefreshLocalizedTexts();
                editor.CaptureRecentCommand.Execute(null);
                return window;
            });
            windowService.Register(WindowKeys.AudioMatchTest, () =>
            {
                AudioMatchTestViewModel matcher = new(audioSource, dialogService, uiDispatcher,
                    () => mainWindowViewModel.CurrentScriptPath);
                AudioMatchTestWindow window = new() { DataContext = matcher };
                window.Closed += (_, _) => matcher.Dispose();
                window.Activated += (_, _) => matcher.RefreshLocalizedTexts();
                return window;
            });
            windowService.Register(WindowKeys.DrawingBoard, () => DrawingBoardWindow.Create(
                new RemoteDrawingRunner(drawingPad, () => deviceService.IsConnected), new SkiaImageProcessor(), uiDispatcher, logService));
            var mainWindow = new MainWindow { DataContext = mainWindowViewModel };
            desktop.MainWindow = mainWindow;
            // 显式关停，不用 OnMainWindowClose：其 TryShutdown 会被关停瞬间仍在窗口列表里的
            // 窗口（未保存确认弹窗、键盘映射等子窗口、VPadOverlay）一次性取消
            // （DoShutdown 见 Windows.Count>0 即 e.Cancel 且后续窗口关闭不再重试），
            // 进程就此驻留后台主循环。主窗口 Closed 后强制 Shutdown 可绕过该计数。
            desktop.ShutdownMode = global::Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            mainWindow.Closed += (_, _) => Dispatcher.UIThread.Post(() => desktop.Shutdown());

            // 注入主窗口 Owner，子窗口/弹窗/VPadOverlay 以主窗口为 Owner
            windowService.Owner = mainWindow;
            ((DialogService)dialogService).Owner = mainWindow;
            controllerService.SetOwnerWindow(mainWindow);

            // 预热按键映射窗口所需的资源（Icons.json / 控制器 SVG），避免首次打开时延迟闪现
            UiPreloader.Warmup();

            WireExitCleanup(desktop, controllerService, captureService, deviceService, scriptService, audioSource, audioHistory, drawingPad, appLifetime, server, logService);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 诊断 Sink 接线：全局异常兜底、配置错误与库层诊断输出统一路由到日志文件（只拆组，不改编译期语义）。
    /// AI Agent 的 diagLog 经 MainWindowViewModel 构造参数注入（原为 AiAgentViewModel.DiagLog 静态汇点）。
    /// </summary>
    private static void WireDiagnosticSinks(CoreLogService logService)
    {
        // 全局异常兜底：写入日志文件，避免崩溃/异常静默无迹可查
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            logService.AddLog($"[未处理异常] {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logService.AddLog($"[未观察任务异常] {e.Exception.Message}");
            e.SetObserved();
        };
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            logService.AddLog($"[UI线程异常] {e.Exception.Message}\n{e.Exception.StackTrace}");
            // 不标记 Handled 的话异常仍会沿 Avalonia 默认流程终止进程，上面的日志只起到“临终遗言”作用
            e.Handled = true;
        };

        // 配置文件损坏时（已备份并改用默认值）向用户暴露
        ConfigManager.ConfigErrorReported += (path, message) =>
            logService.AddLog($"[配置] {path}: {message}");

        // LSP 客户端诊断路由到日志文件（Release 下此前完全无输出）
        EasyCon2.Avalonia.Editor.Lsp.LspClientService.LogSink = message => logService.AddLog(message);

        // 全局命令诊断路由到日志文件
        LogSink = message => logService.AddLog(message);

        // SDL 事件循环在后台线程执行处理器，未捕获异常会终止整个进程，接到日志兜底
        EasyCon.SDLInput.SdlEventLoop.HandlerException = ex =>
            logService.AddLog($"[SDL事件] 处理器异常: {ex.Message}");
        EasyCon.SDLInput.SdlEventLoop.HandlerMessage = message =>
            logService.AddLog($"[SDL事件] {message}");

        // 库层（Capture/Script 等）诊断转发到日志文件
        EasyCon.Core.Logging.CoreLog.Sink = message => logService.AddLog(message);
    }

    /// <summary>
    /// 注册全部子窗口工厂（DataContext 装配自 WindowService 迁来，捕获 App 作用域依赖）；
    /// 必须先于 MainWindow 构造，保证任何窗口展示路径都有工厂可用。
    /// </summary>
    private static void RegisterWindows(WindowService windowService, IDeviceService deviceService, CoreLogService logService, IDialogService dialogService, IAlertClient alerts)
    {
        windowService.Register(WindowKeys.EspConfig, () => new ESPConfigWindow
        {
            DataContext = new ESPConfigViewModel(deviceService, logService, dialogService)
        });
        windowService.Register(WindowKeys.AlertConfig, () => new AlertConfigWindow(alerts));
        windowService.Register(WindowKeys.ModelsConfig, () => new ModelsConfigWindow());
        windowService.Register(WindowKeys.McpConfig, () => new McpConfigWindow());
        windowService.Register(WindowKeys.KeyMapping, () => new KeyMappingWindow { DataContext = new KeyMappingViewModel() });
        windowService.Register(WindowKeys.ScriptSyntax, WindowService.BuildScriptSyntaxWindow);
    }

    private static async Task RunAlertStreamAsync(ConnectedServer server, CoreLogService logService, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using FundClient client = new(server);
                await foreach (EasyCon.Protocol.ServerEventEnvelope envelope in client.StreamAsync(token).WithCancellation(token).ConfigureAwait(false))
                {
                    if (envelope.Kind == "alert" || !string.IsNullOrWhiteSpace(envelope.Message))
                        logService.AddFormattedLog(FormatAlert(envelope), envelope.Ok == false ? "OrangeRed" : null);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>告警 WS 事件仅用于 UI 日志展示；分发与持久化由 server 完成。</summary>
    private static string FormatAlert(EasyCon.Protocol.ServerEventEnvelope alert)
    {
        string name = string.IsNullOrWhiteSpace(alert.Name) ? alert.Channel ?? alert.Provider ?? "告警" : alert.Name;
        string detail = string.IsNullOrWhiteSpace(alert.Detail) ? "" : $"：{alert.Detail}";
        string mark = alert.Ok == false ? "失败" : "已送达";
        return $"[告警] {name} {mark} {alert.Message}{detail}";
    }

    /// <summary>关窗清理：desktop.Exit 单一清理入口，服务释放统一在此（带防御）。</summary>
    private static void WireExitCleanup(IClassicDesktopStyleApplicationLifetime desktop, IControllerService controllerService, ICaptureService captureService, IDeviceService deviceService, IScriptService scriptService, IAudioCaptureSource audioSource, AudioHistoryBuffer audioHistory, PadConnection drawingPad, CancellationTokenSource appLifetime, ConnectedServer server, CoreLogService logService)
    {
        desktop.Exit += (_, _) =>
        {
            try { appLifetime.Cancel(); } catch { }
            try { if (controllerService is IDisposable cd) cd.Dispose(); } catch { }
            try { if (captureService is IDisposable cd) cd.Dispose(); } catch { }
            try { audioHistory.Dispose(); } catch { }
            try { audioSource.Dispose(); } catch { }
            try { if (deviceService is IDisposable dd) dd.Dispose(); } catch { }
            try { if (scriptService is IDisposable sd) sd.Dispose(); } catch { }
            try { drawingPad.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
#pragma warning disable VSTHRD002 // Exit 事件为同步签名：只能限时同步等待异步服务收尾
            try { server.ShutdownAsync().Wait(TimeSpan.FromSeconds(6)); } catch { }
#pragma warning restore VSTHRD002
            try { appLifetime.Dispose(); } catch { }
            logService.Dispose();
            EasyCon.Core.Logging.CoreLog.Sink = null;
        };
    }

    /// <summary>
    /// 虚拟手柄适配器：把"脚本是否运行中"桥接给 VPad 覆盖层。原为 ControllerService
    /// 私有嵌套类，随 VPadService 改为组合根注入而上移到 App，保持 Services 层零 VPad 引用。
    /// </summary>
    private sealed class VPadControllerAdapter(IScriptService scriptService) : IControllerAdapter
    {
        public bool IsRunning() => scriptService.IsRunning;
        public Color CurrentLight => Colors.White;
    }
}