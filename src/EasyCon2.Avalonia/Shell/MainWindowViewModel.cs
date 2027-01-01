using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Capture;
using EasyCon.Capture.Audio;
using EasyCon.Client;
using EasyCon.Core;
using EasyCon.Core.Config;
using EasyCon.Core.LLM.Agent;
using EasyCon.Core.LLM.Agent.Tools;
using EasyCon.Protocol;
using EasyCon2.Avalonia.AiAgent;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.FileTree;
using EasyCon2.Avalonia.Markup;
using EasyCon2.Avalonia.Mcp;
using EasyCon2.Avalonia.Models;
using EasyCon2.Avalonia.Monitoring;
using EasyCon2.Avalonia.Services;
using EasyCon2.Avalonia.TagEditor;
using EasyCon2.Avalonia.Terminal;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using ILogService = EasyCon.Core.Services.ILogService;

namespace EasyCon2.Avalonia.Shell;

public partial class MainWindowViewModel : ViewModelBase
{
    // 脚本文档四件套（路径/文本/脏标记/保存闸门）的状态机，语义见 IScriptDocumentService
    private readonly IScriptDocumentService _doc;

    private readonly ILogService _logService;
    private readonly IDeviceService _deviceService;
    private readonly ICaptureService _captureService;
    private readonly IScriptService _scriptService;
    private readonly IControllerService _controllerService;
    private readonly IDialogService _dialogService;
    private readonly IWindowService _windowService;
    private readonly IUpdateService _updateService;
    private readonly IUserSettingsService _settings;
    private readonly IFileStorage _fileStorage;
    private readonly IFileSystem _fileSystem;
    private readonly ToolCallService _toolCallService;
    private readonly EasyCon2.Avalonia.Services.IRemoteRecognitionService? _recognition;
    private readonly IImageProcessor? _imageProcessor;
    private readonly IAudioCaptureSource _audioCaptureSource;
    private readonly IUiDispatcher _ui;
    private readonly IMcpManager _mcpManager;
    private readonly AnsiParser _ansiParser = new();
    private MonitorViewModel? _monitorViewModel;
    private readonly FileTreeViewModel _fileTreeViewModel;
    private string? _projectDirectoryPath;
    private string? _openedProjectDirectoryPath;
    private int _sourceSummaryStarted;

    /// <summary>日志环形缓冲，供 AI 工具读取近期运行日志。</summary>
    private const int LogBufferSize = 200;
    private readonly ConcurrentQueue<string> _logBuffer = new();

    /// <summary>UI 日志显示行数上限，超过后丢弃最旧的行，避免内存无限增长。</summary>
    private const int MaxLogLines = 10000;

    // 连接编排子 ViewModel（属性名保持与原绑定一致，见各子类）
    public SwitchConnectionViewModel Switch { get; }
    public CaptureConnectionViewModel Capture { get; }

    /// <summary>后台 server 连接状态（ezcon serve），用户配置页的服务模块显示。</summary>
    public ServerStatusViewModel ServerStatus { get; }
    public AudioConnectionViewModel Audio { get; }
    public ControllerConnectionViewModel Controller { get; }
    public FlashFirmwareViewModel Firmware { get; }
    public WelcomeConsoleViewModel Welcome { get; }

    // 窗口标题（含版本号）
    [ObservableProperty]
    private string _windowTitle;

    public string BrandTitle { get; }

    public string VersionBadgeText { get; }

    // 当前版本号（用户配置页显示）
    [ObservableProperty]
    private string _currentVersion = "";

    // 是否正在检查更新
    [ObservableProperty]
    private bool _isCheckingUpdate;

    // 最近一次检查更新结果（null = 尚未检查过），供语言切换后按当前状态重算按钮文本
    private UpdateCheckResult? _lastUpdateCheckResult;

    // 完整版本号（供语言切换后重算 CurrentVersion 文本）
    private string _fullVersion = "";

    // 检查更新按钮文本
    [ObservableProperty]
    private string _checkUpdateButtonText = L10n.T("Text.Config.CheckUpdate");

    // 当前脚本路径（状态由 _doc 持有，代理属性保持 XAML/测试兼容；通知经 OnDocumentPropertyChanged 转发）
    public string CurrentScriptPath { get => _doc.CurrentPath; set => _doc.CurrentPath = value; }

    // 日志输出行集合（TerminalControl 绑定）
    public ObservableCollection<TerminalLine> LogLines { get; } = new();

    [ObservableProperty]
    private bool _isRecording = false;

    public bool IsStartRecordEnabled => !IsRecording;
    public bool IsStopRecordEnabled => IsRecording;
    // 运行脚本相关属性
    [ObservableProperty]
    private bool _isRunning = false;

    [ObservableProperty]
    private string _runButtonText = L10n.T("Text.Btn.Run");

    [ObservableProperty]
    private string _runTimeDisplay = "00:00:00";

    private System.Timers.Timer _runTimer = new System.Timers.Timer(500);
    private DateTime _runStartTime;

    // 监视器可见性
    [ObservableProperty]
    private bool _isMonitorVisible = true;

    // 监视器暂停状态
    [ObservableProperty]
    private bool _isMonitorPaused = false;

    // 监视器全屏遮罩：双击小窗铺满整个主窗口（1080p），再双击恢复停靠小窗（720p）
    [ObservableProperty]
    private bool _isMonitorFullScreen;

    // 监视器暂停按钮文本
    public string MonitorPauseButtonText => IsMonitorPaused ? L10n.T("Text.Btn.Resume") : L10n.T("Text.Btn.Pause");
    public string MonitorVisibilityButtonText => IsMonitorVisible ? L10n.T("Text.Btn.MonitorHide") : L10n.T("Text.Btn.MonitorShow");

    // 监视器 ViewModel（View 在 XAML 中声明）
    public MonitorViewModel? MonitorVM => _monitorViewModel;

    // 文件树 ViewModel（View 在 XAML 中声明）
    public FileTreeViewModel FileTreeVM => _fileTreeViewModel;

    // 编辑器标签页索引（0=文本编辑, 1=标签编辑）；配置与功能中心改为模态框展示
    [ObservableProperty]
    private int _selectedEditorTab = 0;

    public bool IsTextEditorTabSelected => SelectedEditorTab == 0;
    public bool IsTagEditorTabSelected => SelectedEditorTab == 1;
    public bool IsCardEditorHeaderVisible => IsTextEditorTabSelected && !AiAgent.IsOpen;

    // 配置模态框（左侧菜单切换用户配置 / 功能中心）
    [ObservableProperty]
    private bool _isConfigModalOpen;

    // 配置模态框左侧当前选中项（0=用户配置, 1=功能中心, 2=关于）
    [ObservableProperty]
    private int _selectedConfigSection;

    public bool IsUserConfigSectionSelected => SelectedConfigSection == 0;
    public bool IsFeatureCenterSectionSelected => SelectedConfigSection == 1;
    public bool IsAboutSectionSelected => SelectedConfigSection == 2;

    // 功能中心页面左下角状态文本（显示远程运行/编译烧录/固件生成的操作结果）
    [ObservableProperty]
    private string _featureStatusText = string.Empty;

    // 标签编辑器协调器：持有唯一的 TagEditorViewModel 实例，负责截图/标注测试/图片打开流程
    private TagEditorCoordinator? _tagCoordinator;

    // 标签编辑器 ViewModel（转发协调器持有的实例；构造完成后恒非空，实例终生不变）
    public TagEditorViewModel? TagEditorViewModel => _tagCoordinator?.ViewModel;

    public AiAgentViewModel AiAgent { get; }

    /// <summary>命令面板（Ctrl+K）：由 MainWindow 的浮层视图绑定。</summary>
    public CommandPaletteViewModel Palette { get; } = new();

    private readonly List<string> _recentCommandKeys = [];
    private const int MaxRecentCommands = 8;

    // 脚本路径显示文本（超30字符中间省略）
    public string ScriptDisplayPath
    {
        get
        {
            if (string.IsNullOrEmpty(CurrentScriptPath) || CurrentScriptPath == ScriptPathSentinels.NoScriptPath)
                return ScriptPathSentinels.UntitledScript;
            if (CurrentScriptPath.Length <= 30)
                return CurrentScriptPath;
            var fileName = Path.GetFileName(CurrentScriptPath);
            var dir = Path.GetDirectoryName(CurrentScriptPath) ?? "";
            // 计算可容纳的前缀长度：30 - "...\" - fileName
            var available = 30 - fileName.Length - 4; // 4 = "...\"
            if (available > 3 && dir.Length > available)
                return dir[..available] + "..." + Path.DirectorySeparatorChar + fileName;
            return "..." + Path.DirectorySeparatorChar + fileName;
        }
    }

    public ICommand OpenScriptCommand { get; }

    [ObservableProperty]
    private bool _isAutoCompletionEnabled = false;

    [ObservableProperty]
    private bool _autoSwitchLayoutEnabled = false;

    [ObservableProperty]
    private bool _autoSwitchColorSchemeEnabled = false;

    /// <summary>上次关闭时的窗口宽度（0 表示未记录）。由 MainWindow 在关闭时回写。</summary>
    [ObservableProperty]
    private double _windowWidth;

    [ObservableProperty]
    private double _windowHeight;

    [ObservableProperty]
    private bool _windowMaximized;

    [ObservableProperty]
    private double _fileTreePaneWidth;

    [ObservableProperty]
    private double _bottomPanelHeight;

    [ObservableProperty]
    private double _monitorPaneWidth;

    [ObservableProperty]
    private double _monitorPaneHeight;

    [ObservableProperty]
    private bool _isBottomPanelVisible = true;

    /// <summary>监视器 + 输出面板停靠方向：bottom / right / left / top。</summary>
    [ObservableProperty]
    private string _panelDock = "bottom";

    public bool IsPanelDockBottom => PanelDock == "bottom";
    public bool IsPanelDockRight => PanelDock == "right";
    public bool IsPanelDockLeft => PanelDock == "left";
    public bool IsPanelDockTop => PanelDock == "top";

    partial void OnPanelDockChanged(string value)
    {
        OnPropertyChanged(nameof(IsPanelDockBottom));
        OnPropertyChanged(nameof(IsPanelDockRight));
        OnPropertyChanged(nameof(IsPanelDockLeft));
        OnPropertyChanged(nameof(IsPanelDockTop));
        _settings.ScheduleSave(CollectUserSettings);
    }

    public static string NormalizePanelDock(string? dock)
    {
        return dock?.Trim().ToLowerInvariant() switch
        {
            "top" or "up" => "top",
            "left" => "left",
            "right" => "right",
            "down" or "bottom" => "bottom",
            _ => "bottom",
        };
    }

    /// <summary>底部设备连接抽屉是否展开（状态栏设备胶囊 / Ctrl+Shift+D 切换）。</summary>
    [ObservableProperty]
    private bool _isDevicePanelOpen;

    private bool? _systemPrefersDarkColorScheme;

    public bool IsManualColorSchemeEnabled => !AutoSwitchColorSchemeEnabled;

    // 显示代码折叠
    [ObservableProperty]
    private bool _showFolding = true;

    [ObservableProperty]
    private string _welcomeText = ConfigState.DefaultWelcomeText;

    /// <summary>界面语言（与 Resources/Locales 下的字典键一致）。</summary>
    public string[] LanguageOptions { get; } = { "zh_CN", "en_US" };

    [ObservableProperty]
    private string _selectedLanguageCode = "zh_CN";

    partial void OnSelectedLanguageCodeChanged(string value)
    {
        App.SetLocale(value);
        RefreshLocalizedTexts();
        _settings.ScheduleSave(CollectUserSettings);
    }

    /// <summary>
    /// 语言切换后重算全部快照文本（L10n.T 在赋值时快照，不会随字典切换自动刷新）。
    /// 只换语言、不改变状态：按钮文案按当前状态（运行中/检查中/连接状态等）取对应译法。
    /// </summary>
    private void RefreshLocalizedTexts()
    {
        RunButtonText = IsRunning ? L10n.T("Text.Btn.Stop") : L10n.T("Text.Btn.Run");
        CheckUpdateButtonText = IsCheckingUpdate
            ? L10n.T("Text.Status.CheckingUpdate")
            : FormatUpdateCheckButtonText(_lastUpdateCheckResult);
        CurrentVersion = string.Format(L10n.T("Text.Config.CurrentVersion"), _fullVersion);
        OnPropertyChanged(nameof(MonitorPauseButtonText));
        OnPropertyChanged(nameof(MonitorVisibilityButtonText));
        Switch.RefreshLocalizedTexts();
        Capture.RefreshLocalizedTexts();
        Audio.RefreshLocalizedTexts();
        Controller.RefreshLocalizedTexts();
        ServerStatus.RefreshLocalizedTexts();
        foreach (ShortcutSettingViewModel shortcut in ShortcutSettings)
            shortcut.RefreshLocalizedTexts();
    }

    /// <summary>按检查结果取按钮文案；null = 尚未检查过，显示初始文案。</summary>
    private string FormatUpdateCheckButtonText(UpdateCheckResult? r) => r == null
        ? L10n.T("Text.Config.CheckUpdate")
        : r.Status switch
        {
            UpdateStatus.UpdateAvailable => string.Format(L10n.T("Text.Status.UpdateAvailable"), r.LatestVersion),
            UpdateStatus.UpToDate => L10n.T("Text.Status.UpToDate"),
            _ => L10n.T("Text.Status.UpdateCheckFailed"),
        };

    [ObservableProperty]
    private bool _isIdleThreeColumnLayoutSelected = true;

    [ObservableProperty]
    private bool _isIdleTwoColumnLayoutSelected = false;

    [ObservableProperty]
    private bool _isRunningThreeColumnLayoutSelected = false;

    [ObservableProperty]
    private bool _isRunningTwoColumnLayoutSelected = true;

    [ObservableProperty]
    private bool _isRunningOneColumnLayoutSelected = false;

    // 远程控制模块属性（命令保留，UI已隐藏）
    public IAsyncRelayCommand SaveScriptCommand { get; }
    public IAsyncRelayCommand SaveScriptAsCommand { get; }
    public ICommand CloseScriptCommand { get; }
    public ICommand FormatScriptCommand { get; }
    public ICommand OpenEditorCommand { get; }
    public ICommand RunScriptCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand DropFileCommand { get; }
    public ICommand StartRecordCommand { get; }
    public ICommand StopRecordCommand { get; }
    public ICommand ShowMonitorCommand { get; }
    public ICommand OpenTagEditorCommand { get; }
    public ICommand OpenAudioLabelsCommand { get; }
    public ICommand OpenAudioMatchTestCommand { get; }
    public ICommand OpenESPConfigCommand { get; }
    public ICommand OpenDrawingBoardCommand { get; }
    public ICommand OpenAlertConfigCommand { get; }
    public ICommand OpenModelsConfigCommand { get; }
    public ICommand OpenMcpConfigCommand { get; }
    public ICommand ToggleMonitorPauseCommand { get; }

    public ICommand ShowScriptSyntaxCommand { get; }
    public ICommand OpenAiAgentCommand { get; }

    public ICommand ToggleMonitorVisibilityCommand { get; }
    public ICommand SelectEditorTabCommand { get; }
    public ICommand OpenConfigCommand { get; }
    public ICommand SelectConfigSectionCommand { get; }
    public ICommand CloseConfigModalCommand { get; }
    public ICommand SelectThemeStyleCommand { get; }
    public ICommand SelectColorSchemeCommand { get; }
    public ICommand RestoreDefaultLayoutCommand { get; }
    public ICommand ResetWelcomeTextCommand { get; }
    public IAsyncRelayCommand CheckUpdateCommand { get; }
    public IRelayCommand OpenGitHubCommand { get; }
    public ICommand OpenCommandPaletteCommand { get; }
    public ICommand ToggleDevicePanelCommand { get; }
    public ICommand ToggleBottomPanelCommand { get; }
    public ICommand OpenToolCommand { get; }
    public ICommand CopyDiagnosticStatusCommand { get; }
    public ICommand SelectPanelDockCommand { get; }
    public ICommand ResetShortcutsCommand { get; }
    public ICommand ConfirmCloseCommand { get; }
    public ICommand CancelCloseConfirmCommand { get; }

    /// <summary>用户可自定义的快捷键条目（按设置页顺序）。</summary>
    public ObservableCollection<ShortcutSettingViewModel> ShortcutSettings { get; } = [];

    /// <summary>当前生效的窗口级快捷键；由 MainWindow 在加载与变化时重建 KeyBindings。</summary>
    public IReadOnlyList<ShortcutBinding> ShortcutBindings { get; private set; } = [];

    public event Action? ShortcutBindingsChanged;

    /// <summary>请求宿主把诊断文本写入系统剪贴板（ViewModel 不接触 Avalonia 剪贴板类型）。</summary>
    public event Action<string>? DiagnosticStatusCopyRequested;

    /// <summary>用户在关闭确认浮层中确认放弃未保存修改后触发，由宿主窗口执行真正关闭。</summary>
    public event Action? CloseConfirmed;

    /// <summary>未保存修改关闭确认浮层是否展开。</summary>
    [ObservableProperty]
    private bool _isCloseConfirmOpen;

    private List<ShortcutDefinition> _shortcutDefinitions = [];
    private bool _resettingShortcuts;

    private sealed record ShortcutDefinition(string ActionKey, string LabelKey, string DefaultGesture, ICommand Command, object? Parameter = null);

    public MainWindowViewModel(ILogService logService, IDeviceService deviceService, ICaptureService captureService, IScriptService scriptService, IControllerService controllerService, IDialogService dialogService, IWindowService windowService, EasyCon2.Avalonia.Services.IUiDispatcher uiDispatcher, IImageProcessor? imageProcessor = null, EasyCon2.Avalonia.Services.IUpdateService? updateService = null, EasyCon2.Avalonia.Services.IUserSettingsService? userSettings = null, IFileStorage? fileStorage = null, IFileSystem? fileSystem = null, IAudioCaptureSource? audioSource = null, ServerStatusViewModel? serverStatus = null, EasyCon2.Avalonia.Services.IRemoteRecognitionService? recognition = null, IServerClient? server = null)
    {
        _recognition = recognition;
        _settings = userSettings ?? new UserSettingsService();
        // 脚本文档状态机（必须在任何读代理属性之前就位）；状态变化的对外通知统一经订阅块同步转发，
        // 复刻原 ObservableProperty 生成 setter + On*Changed partial 的全部通知语义（无 Dispatcher 转发）。
        _doc = new ScriptDocumentService(logService);
        _doc.PropertyChanged += OnDocumentPropertyChanged;
        // 初始化 AI Agent，注入编辑区服务
        _toolCallService = new ToolCallService(
            scriptService, captureService, deviceService, _logBuffer,
            () => _projectDirectoryPath,
            () => EditorText ?? string.Empty,
            v => EditorText = v,
            () => HasSelectedScriptPath() ? CurrentScriptPath : null,
            () => HasSelectedScriptPath(),
            () => new DeviceStatusInfo(
                Switch.IsNintendoSwitchConnected,
                Capture.IsCaptureSourceConnected,
                Controller.IsControllerConnected,
                scriptService.IsRunning),
            remoteOcr: recognition
        );
        _mcpManager = new McpManager(logService);
        // AI Agent 诊断路由到日志文件（替代丢失的 Console 输出；原为 AiAgentViewModel.DiagLog 静态汇点）
        EcsFragmentExecutor evalExecutor = server is not null
            ? async (code, _, _, ct) =>
            {
                try
                {
                    EvalResultDto result = await server.Scripts.EvalAsync(new EvalRequestDto(code), ct).ConfigureAwait(false);
                    return result.Ok ? ToolResult.Ok(result.Text) : ToolResult.Error(result.Text);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"[错误] eval 服务不可用: {ex.Message}");
                }
            }
        : null!;
        AiAgent = new AiAgentViewModel(_toolCallService, _mcpManager, uiDispatcher,
            diagLog: message => logService.AddLog(message),
            evalExecutor: evalExecutor,
            encodeForModel: EasyCon2.Avalonia.Services.ModelFrameEncoding.EncodeForModel);
        _imageProcessor = imageProcessor;
        AiAgent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AiAgent.IsOpen))
                OnPropertyChanged(nameof(IsCardEditorHeaderVisible));
        };

        // 窗口标题
        var fullVer = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var ver = fullVer;
        var plusIdx = ver.IndexOf('+');
        if (plusIdx > 0) ver = ver[..plusIdx];
        BrandTitle = "伊机控 EasyCon";
        VersionBadgeText = $"v{ver}";
        WindowTitle = $"{BrandTitle} {VersionBadgeText}";
        _fullVersion = fullVer;
        CurrentVersion = string.Format(L10n.T("Text.Config.CurrentVersion"), fullVer);

        _ui = uiDispatcher;
        _logService = logService;
        _deviceService = deviceService;
        _captureService = captureService;
        _scriptService = scriptService;
        _controllerService = controllerService;
        _dialogService = dialogService;
        _windowService = windowService;
        _updateService = updateService ?? new GiteeUpdateService();
        _fileStorage = fileStorage ?? new LocalFileStorage();
        _fileSystem = fileSystem ?? LocalFileSystem.Instance;
        _audioCaptureSource = audioSource ?? new UnavailableAudioCaptureSource();
        ServerStatus = serverStatus ?? new ServerStatusViewModel(null, uiDispatcher);

        // 连接编排子 ViewModel（Switch 必须先于 Controller：后者依赖前者的连接状态）
        Switch = new SwitchConnectionViewModel(deviceService, logService, uiDispatcher);
        Capture = new CaptureConnectionViewModel(captureService, logService, uiDispatcher);
        Audio = new AudioConnectionViewModel(_audioCaptureSource, logService, uiDispatcher);
        Controller = new ControllerConnectionViewModel(controllerService, windowService, logService, () => Switch.IsNintendoSwitchConnected, uiDispatcher);
        Firmware = new FlashFirmwareViewModel(deviceService, scriptService, logService,
            () => EditorText,
            () => HasSelectedScriptPath() ? CurrentScriptPath : null,
            () => _openedProjectDirectoryPath,
            uiDispatcher);
        Welcome = new WelcomeConsoleViewModel(scriptService, ConfigState.DefaultWelcomeText, uiDispatcher);

        // 子 VM 与主 VM 的联动
        Switch.DeviceLost += () => IsRecording = false;
        Switch.StatusReported += message => FeatureStatusText = message;
        Firmware.StatusReported += message => FeatureStatusText = message;
        Capture.CaptureConnected += ShowMonitor;
        Capture.CaptureTypeChanged += () => _settings.ScheduleSave(CollectUserSettings);
        Switch.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SwitchConnectionViewModel.SelectedSerialPort)) _settings.ScheduleSave(CollectUserSettings);
        };
        Capture.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CaptureConnectionViewModel.SelectedCaptureSource)) _settings.ScheduleSave(CollectUserSettings);
            if (e.PropertyName == nameof(CaptureConnectionViewModel.IsCaptureSourceConnected) && TagEditorViewModel != null)
                TagEditorViewModel.IsCaptureConnected = Capture.IsCaptureSourceConnected;
        };

        // 初始化文件树
        _fileTreeViewModel = new FileTreeViewModel();
        _fileTreeViewModel.FileActivated += OnFileTreeFileActivated;
        _fileTreeViewModel.SortModeChanged += OnFileTreeSortModeChanged;
        _fileTreeViewModel.OpenProjectRequested += OnOpenProjectRequested;
        _fileTreeViewModel.NewScriptRequested += NewScript;
        _fileTreeViewModel.OpenScriptRequested += OnOpenScriptRequested;
        _fileTreeViewModel.OpenProjectFolderRequested += OnOpenProjectFolderRequested;
        _fileTreeViewModel.SaveScriptRequested += OnSaveScriptRequested;
        _fileTreeViewModel.SaveScriptAsRequested += OnSaveScriptAsRequested;
        _fileTreeViewModel.CloseProjectRequested += CloseProject;
        _fileTreeViewModel.FileOperationMessage += message => _logService.AddLog(message);

        // 初始化监视器 ViewModel
        InitializeMonitorViewModel();

        // 初始化标签编辑器（默认空实例，始终可用）
        InitializeTagEditor();

        // 订阅日志事件（LogService 已批量合并，此处每 100ms 最多触发一次）
        _logService.LogAppended += (text, color) =>
        {
            if (text == null)
            {
                LogLines.Clear();
                _logBuffer.Clear();
            }
            else
            {
                // 按换行拆分，每行生成一个 TerminalLine
                var rawLines = text.Split('\n');
                foreach (var rawLine in rawLines)
                {
                    if (string.IsNullOrEmpty(rawLine)) continue;
                    LogLines.Add(ParseLogLine(rawLine, color));

                    // 同步入环形缓冲，供 AI 工具读取
                    _logBuffer.Enqueue(rawLine);
                    while (_logBuffer.Count > LogBufferSize)
                        _logBuffer.TryDequeue(out _);
                }

                // 有界显示：丢弃最旧的日志行，防止内存无限增长
                if (LogLines.Count > MaxLogLines)
                {
                    int excess = LogLines.Count - MaxLogLines;
                    for (int i = 0; i < excess; i++)
                        LogLines.RemoveAt(0);
                }
            }
        };

        // 订阅脚本运行状态变化
        _scriptService.IsRunningChanged += running =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsRunning = running;
                RunButtonText = running ? L10n.T("Text.Btn.Stop") : L10n.T("Text.Btn.Run");
                Welcome.Refresh();

                if (running)
                {
                    _runStartTime = DateTime.Now;
                    _runTimer.Start();
                }
                else
                {
                    _runTimer.Stop();
                    RunTimeDisplay = "00:00:00";
                }
            });
        };

        // 初始化命令
        OpenScriptCommand = new AsyncRelayCommand(OpenScriptAsync);
        SaveScriptCommand = new AsyncRelayCommand(SaveScriptAsync, CanSaveScript);
        SaveScriptAsCommand = new AsyncRelayCommand(SaveScriptAsAsync, CanSaveScript);
        CloseScriptCommand = new RelayCommand(CloseScript);
        FormatScriptCommand = new AsyncRelayCommand(FormatScriptAsync);
        OpenEditorCommand = new RelayCommand(OpenEditor, CanOpenEditor);
        RunScriptCommand = new AsyncRelayCommand(RunScriptAsync);
        ClearLogCommand = new RelayCommand(ClearLog);
        DropFileCommand = new RelayCommand<string>(DropFile);
        StartRecordCommand = new AsyncRelayCommand(StartRecordAsync);
        StopRecordCommand = new AsyncRelayCommand(StopRecordAsync);
        ShowMonitorCommand = new RelayCommand(ShowMonitor);
        OpenTagEditorCommand = new RelayCommand(OpenTagEditor);
        OpenAudioLabelsCommand = new RelayCommand(() => _windowService.Show(WindowKeys.AudioLabels));
        OpenAudioMatchTestCommand = new RelayCommand(() => _windowService.Show(WindowKeys.AudioMatchTest));
        OpenESPConfigCommand = new RelayCommand(OpenESPConfig);
        OpenDrawingBoardCommand = new RelayCommand(() => _windowService.Show(WindowKeys.DrawingBoard));
        OpenAlertConfigCommand = new RelayCommand(OpenAlertConfig);
        OpenModelsConfigCommand = new RelayCommand(OpenModelsConfig);
        OpenMcpConfigCommand = new RelayCommand(OpenMcpConfig);
        ToggleMonitorPauseCommand = new RelayCommand(ToggleMonitorPause);
        ShowScriptSyntaxCommand = new RelayCommand(ShowScriptSyntax);
        OpenAiAgentCommand = new RelayCommand(OpenAiAgent);
        ToggleMonitorVisibilityCommand = new RelayCommand(ToggleMonitorVisibility);
        SelectEditorTabCommand = new RelayCommand<string>(SelectEditorTab);
        OpenConfigCommand = new RelayCommand<string>(OpenConfig);
        SelectConfigSectionCommand = new RelayCommand<string>(SelectConfigSection);
        CloseConfigModalCommand = new RelayCommand(CloseConfigModal);
        SelectThemeStyleCommand = new RelayCommand<string>(SelectThemeStyle);
        SelectColorSchemeCommand = new RelayCommand<string>(SelectColorScheme);
        RestoreDefaultLayoutCommand = new RelayCommand(RestoreDefaultLayout);
        ResetWelcomeTextCommand = new RelayCommand(ResetWelcomeText);
        CheckUpdateCommand = new AsyncRelayCommand(CheckUpdateAsync);
        OpenGitHubCommand = new RelayCommand(OpenGitHub);
        OpenCommandPaletteCommand = new RelayCommand(OpenCommandPalette);
        ToggleDevicePanelCommand = new RelayCommand(() => IsDevicePanelOpen = !IsDevicePanelOpen);
        ToggleBottomPanelCommand = new RelayCommand(() => IsBottomPanelVisible = !IsBottomPanelVisible);
        OpenToolCommand = new RelayCommand<string>(OpenTool);
        CopyDiagnosticStatusCommand = new RelayCommand(CopyDiagnosticStatus);
        SelectPanelDockCommand = new RelayCommand<string>(SelectPanelDock);
        ResetShortcutsCommand = new RelayCommand(ResetShortcuts);
        ConfirmCloseCommand = new RelayCommand(ConfirmClose);
        CancelCloseConfirmCommand = new RelayCommand(CancelCloseConfirm);
        InitializeShortcutDefinitions();

        _settings.Load(ApplyUserSettings);
        InitializeSampleData(server);

        _runTimer.Elapsed += (s, e) =>
        {
            var elapsed = DateTime.Now - _runStartTime;
            Dispatcher.UIThread.Post(() =>
            {
                RunTimeDisplay = elapsed.ToString(@"hh\:mm\:ss");
            });
        };

    }
    private TerminalLine ParseLogLine(string rawLine, string? color)
    {
        // 仅含 ANSI 转义序列的行才需要解析器；纯文本行直接构造单段，避免 StringBuilder + 拷贝开销。
        if (rawLine.Contains('\x1b'))
            return _ansiParser.ParseLine(rawLine);

        var foreground = TryParseLogColor(color);
        var line = new TerminalLine();
        line.Segments.Add(new TextSegment(rawLine, foreground));
        return line;
    }

    private static RgbColor? TryParseLogColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return null;

        return color.Trim() switch
        {
            "Lime" => new RgbColor(0x32, 0xD7, 0x4B),
            "Orange" => new RgbColor(0xF5, 0x9E, 0x0B),
            "OrangeRed" => new RgbColor(0xFF, 0x5A, 0x3D),
            "Red" => new RgbColor(0xEF, 0x44, 0x44),
            "Yellow" => new RgbColor(0xF4, 0xD0, 0x3F),
            "Green" => new RgbColor(0x22, 0xC5, 0x5E),
            "Cyan" => new RgbColor(0x22, 0xD3, 0xEE),
            "Blue" => new RgbColor(0x60, 0xA5, 0xFA),
            "Magenta" => new RgbColor(0xE8, 0x79, 0xF9),
            _ => TryParseHexColor(color)
        };
    }

    /// <summary>解析 #RGB / #RRGGBB / #AARRGGBB 十六进制颜色，其余格式返回 null。</summary>
    private static RgbColor? TryParseHexColor(string color)
    {
        var s = color.Trim();
        if (s.Length == 0 || s[0] != '#') return null;

        try
        {
            byte Hex(int i) => Convert.ToByte(s.Substring(i, 2), 16);
            return s.Length switch
            {
                9 => new RgbColor(Hex(3), Hex(5), Hex(7)), // #AARRGGBB，忽略 alpha
                7 => new RgbColor(Hex(1), Hex(3), Hex(5)),
                4 => new RgbColor(
                    Convert.ToByte(new string(s[1], 2), 16),
                    Convert.ToByte(new string(s[2], 2), 16),
                    Convert.ToByte(new string(s[3], 2), 16)),
                _ => null
            };
        }
        catch (FormatException)
        {
            return null;
        }
    }
    /// <summary>启动时应用用户配置到 VM 属性（apply 方向），由 _settings.Load 调用（IsLoading 保护期内）。</summary>
    private void ApplyUserSettings(ConfigState cfg)
    {
        _fileTreeViewModel.SelectSortModeCommand.Execute(
            FileTreeSortModeSettings.FromSettingValue(cfg.FileTreeSortMode));

        Capture.SelectedCaptureType = UserSettingsService.NormalizeCaptureType(cfg.CaptureProfile?.Backend ?? cfg.CaptureType);
        _captureService.Normalization = cfg.CaptureProfile?.Normalization;
        // 下拉框不回填历史选择：无服务/无设备时保持为空，有枚举结果时由子 VM 默认选中第一路。
        // 仅显式配置的 TCP 桥接地址需要恢复，它不来自物理串口枚举。
        string? endpoint = cfg.ControllerProfile?.Endpoint;
        Switch.SelectedSerialPort = SwitchConnectionViewModel.IsBridgeEndpoint(endpoint) ? endpoint : null;
        Capture.SelectedCaptureSource = null;
        IsAutoCompletionEnabled = cfg.EnableAutoCompletion;
        ShowFolding = cfg.ShowFolding;
        ShowDebugInfo = cfg.ShowDebugInfo;
        var language = !string.IsNullOrEmpty(cfg.LanguageCode) && LanguageOptions.Contains(cfg.LanguageCode)
            ? cfg.LanguageCode
            : "zh_CN";
        SelectedLanguageCode = language;
        App.SetLocale(language);
        RefreshLocalizedTexts();
        WelcomeText = cfg.WelcomeText ?? ConfigState.DefaultWelcomeText;
        AutoSwitchLayoutEnabled = cfg.AutoSwitchLayoutEnabled;
        AutoSwitchColorSchemeEnabled = cfg.AutoSwitchColorSchemeEnabled;
        var idleTwoColumn = cfg.IsIdleTwoColumnLayoutSelected;
        IsIdleThreeColumnLayoutSelected = !idleTwoColumn;
        IsIdleTwoColumnLayoutSelected = idleTwoColumn;

        var runningOneColumn = cfg.IsRunningOneColumnLayoutSelected;
        var runningThreeColumn = cfg.IsRunningThreeColumnLayoutSelected && !runningOneColumn;
        IsRunningThreeColumnLayoutSelected = runningThreeColumn;
        IsRunningTwoColumnLayoutSelected = !runningThreeColumn && !runningOneColumn;
        IsRunningOneColumnLayoutSelected = runningOneColumn;

        var colorSchemeName = UserSettingsService.NormalizeColorSchemeName(ThemeKeys.Restore(cfg.ColorSchemeName), cfg.DarkMode);
        var themeStyleName = UserSettingsService.NormalizeThemeStyleName(ThemeKeys.Restore(cfg.ThemeStyleName), colorSchemeName);
        ThemeManager.Instance.ApplyColorScheme(colorSchemeName);
        ThemeManager.Instance.ApplyThemeStyle(themeStyleName);

        SelectedEditorTab = cfg.SelectedEditorTab == 1 ? 1 : 0;
        WindowWidth = cfg.WindowWidth;
        WindowHeight = cfg.WindowHeight;
        WindowMaximized = cfg.WindowMaximized;
        FileTreePaneWidth = cfg.FileTreePaneWidth;
        BottomPanelHeight = cfg.BottomPanelHeight;
        IsBottomPanelVisible = cfg.BottomPanelVisible;
        MonitorPaneWidth = cfg.MonitorPaneWidth > 0 ? cfg.MonitorPaneWidth : cfg.RightPaneWidth;
        MonitorPaneHeight = cfg.MonitorPaneHeight > 0 ? cfg.MonitorPaneHeight : 320;
        PanelDock = NormalizePanelDock(cfg.PanelDock);
        _recentCommandKeys.Clear();
        if (cfg.RecentCommandKeys != null)
            _recentCommandKeys.AddRange(cfg.RecentCommandKeys.Where(key => !string.IsNullOrWhiteSpace(key)));
        LoadShortcutSettings(cfg.ShortcutOverrides);
    }

    private void InitializeShortcutDefinitions()
    {
        _shortcutDefinitions =
        [
            new("save", "Text.Shortcut.Save", "Ctrl+S", SaveScriptCommand),
            new("save-as", "Text.Shortcut.SaveAs", "Ctrl+Shift+S", SaveScriptAsCommand),
            new("palette", "Text.Shortcut.Palette", "Ctrl+K", OpenCommandPaletteCommand),
            new("run", "Text.Shortcut.Run", "F5", RunScriptCommand),
            new("format", "Text.Shortcut.Format", "Ctrl+Shift+F", FormatScriptCommand),
            new("ai-agent", "Text.Shortcut.AiAgent", "Ctrl+Shift+A", OpenAiAgentCommand),
            new("bottom-panel", "Text.Shortcut.BottomPanel", "Ctrl+J", ToggleBottomPanelCommand),
            new("monitor", "Text.Shortcut.Monitor", "Ctrl+Shift+M", ToggleMonitorVisibilityCommand),
            new("device", "Text.Shortcut.Device", "Ctrl+Shift+D", ToggleDevicePanelCommand),
            new("tab-editor", "Text.Shortcut.TabEditor", "Ctrl+1", SelectEditorTabCommand, "0"),
            new("tab-tag", "Text.Shortcut.TabTag", "Ctrl+2", SelectEditorTabCommand, "1"),
            new("tab-config", "Text.Shortcut.TabConfig", "Ctrl+3", OpenConfigCommand, "user"),
            new("tab-feature", "Text.Shortcut.TabFeature", "Ctrl+4", OpenConfigCommand, "feature"),
            new("open-config", "Text.Shortcut.Config", "Ctrl+,", OpenConfigCommand, "user"),
        ];
    }

    private void LoadShortcutSettings(IReadOnlyDictionary<string, string>? overrides)
    {
        ShortcutSettings.Clear();
        foreach (ShortcutDefinition definition in _shortcutDefinitions)
        {
            string? configured = null;
            if (overrides != null && overrides.TryGetValue(definition.ActionKey, out string? overrideGesture))
                configured = overrideGesture;
            ShortcutSettings.Add(new ShortcutSettingViewModel(
                definition.ActionKey,
                definition.LabelKey,
                L10n.T(definition.LabelKey),
                definition.DefaultGesture,
                configured,
                OnShortcutSettingChanged));
        }
        RebuildShortcutBindings(raiseEvent: false);
    }

    private void OnShortcutSettingChanged(ShortcutSettingViewModel setting)
    {
        if (_resettingShortcuts)
            return;
        RebuildShortcutBindings(raiseEvent: true);
        _settings.ScheduleSave(CollectUserSettings);
    }

    private void RebuildShortcutBindings(bool raiseEvent)
    {
        List<ShortcutBinding> bindings = [];
        HashSet<string> usedGestures = new(StringComparer.OrdinalIgnoreCase);
        foreach (ShortcutSettingViewModel setting in ShortcutSettings)
        {
            if (!setting.IsValid || string.IsNullOrWhiteSpace(setting.NormalizedGesture))
                continue;
            if (!usedGestures.Add(setting.NormalizedGesture))
                continue;
            ShortcutDefinition? definition = _shortcutDefinitions.FirstOrDefault(d => d.ActionKey == setting.ActionKey);
            if (definition == null)
                continue;
            bindings.Add(new ShortcutBinding(setting.NormalizedGesture, definition.Command, definition.Parameter));
        }
        ShortcutBindings = bindings;
        if (raiseEvent)
            ShortcutBindingsChanged?.Invoke();
    }

    private string GetShortcutDisplay(string actionKey, string fallback)
    {
        ShortcutSettingViewModel? setting = ShortcutSettings.FirstOrDefault(s => s.ActionKey == actionKey);
        return setting == null ? fallback : setting.NormalizedGesture;
    }

    private void ResetShortcuts()
    {
        _resettingShortcuts = true;
        try
        {
            foreach (ShortcutSettingViewModel setting in ShortcutSettings)
                setting.Gesture = setting.DefaultGesture;
        }
        finally
        {
            _resettingShortcuts = false;
        }
        RebuildShortcutBindings(raiseEvent: true);
        _settings.ScheduleSave(CollectUserSettings);
    }

    /// <summary>把 VM 属性收集回 ConfigState（collect 方向），写盘由 _settings 负责。</summary>
    private void CollectUserSettings(ConfigState cfg)
    {
        cfg.CaptureType = Capture.SelectedCaptureType ?? "ANY";
        cfg.ControllerProfile = ControllerProfile.FromEndpoint(Switch.SelectedSerialPort);
        CaptureSourceDescriptor? source = _captureService.DescribeSelection(Capture.SelectedCaptureSource);
        if (source != null || cfg.CaptureProfile?.DisplayKey != Capture.SelectedCaptureSource || cfg.CaptureProfile?.Backend != cfg.CaptureType)
            cfg.CaptureProfile = new CaptureProfile(source, source?.Index, cfg.CaptureType, _captureService.Normalization, Capture.SelectedCaptureSource);
        cfg.EnableAutoCompletion = IsAutoCompletionEnabled;
        cfg.ShowFolding = ShowFolding;
        cfg.ShowDebugInfo = ShowDebugInfo;
        cfg.WelcomeText = WelcomeText ?? string.Empty;
        cfg.LanguageCode = SelectedLanguageCode;
        cfg.FileTreeSortMode = FileTreeSortModeSettings.ToSettingValue(_fileTreeViewModel.SortMode);
        cfg.AutoSwitchLayoutEnabled = AutoSwitchLayoutEnabled;
        cfg.AutoSwitchColorSchemeEnabled = AutoSwitchColorSchemeEnabled;
        cfg.IsIdleThreeColumnLayoutSelected = IsIdleThreeColumnLayoutSelected;
        cfg.IsIdleTwoColumnLayoutSelected = IsIdleTwoColumnLayoutSelected;
        cfg.IsRunningThreeColumnLayoutSelected = IsRunningThreeColumnLayoutSelected;
        cfg.IsRunningTwoColumnLayoutSelected = IsRunningTwoColumnLayoutSelected;
        cfg.IsRunningOneColumnLayoutSelected = IsRunningOneColumnLayoutSelected;
        cfg.ColorSchemeName = ThemeKeys.Persist(ThemeManager.Instance.SelectedColorSchemeName);
        cfg.ThemeStyleName = ThemeKeys.Persist(ThemeManager.Instance.SelectedThemeStyleName);
        cfg.DarkMode = ThemeManager.Instance.IsDarkMode;
        cfg.SelectedEditorTab = SelectedEditorTab;
        cfg.WindowWidth = WindowWidth;
        cfg.WindowHeight = WindowHeight;
        cfg.WindowMaximized = WindowMaximized;
        cfg.FileTreePaneWidth = FileTreePaneWidth;
        cfg.BottomPanelHeight = BottomPanelHeight;
        cfg.BottomPanelVisible = IsBottomPanelVisible;
        cfg.PanelDock = PanelDock;
        cfg.MonitorPaneWidth = MonitorPaneWidth;
        cfg.MonitorPaneHeight = MonitorPaneHeight;
        cfg.RightPaneWidth = MonitorPaneWidth;
        cfg.RecentCommandKeys = [.. _recentCommandKeys];
        Dictionary<string, string> shortcutOverrides = [];
        foreach (ShortcutSettingViewModel shortcut in ShortcutSettings)
        {
            if (!string.Equals(shortcut.NormalizedGesture, shortcut.DefaultGesture, StringComparison.OrdinalIgnoreCase))
                shortcutOverrides[shortcut.ActionKey] = shortcut.NormalizedGesture;
        }
        cfg.ShortcutOverrides = shortcutOverrides;
    }

    /// <summary>MainWindow 在关闭时回写实际窗口尺寸、底部面板与分栏宽度；随后由 OnMainWindowClosing 统一写盘。</summary>
    public void SaveWindowBounds(double width, double height, bool maximized, double fileTreeWidth = 0, double bottomPanelHeight = 0, double monitorPaneWidth = 0, double monitorPaneHeight = 0)
    {
        if (double.IsFinite(width) && width > 0)
            WindowWidth = width;
        if (double.IsFinite(height) && height > 0)
            WindowHeight = height;
        if (double.IsFinite(fileTreeWidth) && fileTreeWidth > 0)
            FileTreePaneWidth = fileTreeWidth;
        if (double.IsFinite(bottomPanelHeight) && bottomPanelHeight > 0)
            BottomPanelHeight = bottomPanelHeight;
        if (double.IsFinite(monitorPaneWidth) && monitorPaneWidth > 0)
            MonitorPaneWidth = monitorPaneWidth;
        if (double.IsFinite(monitorPaneHeight) && monitorPaneHeight > 0)
            MonitorPaneHeight = monitorPaneHeight;
        WindowMaximized = maximized;
    }

    private void OnOpenProjectRequested()
    {
        _ = OpenProjectFolderAsync();
    }

    private void SelectColorScheme(string? colorSchemeName)
    {
        if (AutoSwitchColorSchemeEnabled || string.IsNullOrWhiteSpace(colorSchemeName))
            return;

        ThemeManager.Instance.ApplyColorScheme(colorSchemeName);
        _settings.ScheduleSave(CollectUserSettings);
        _logService.AddLog($"已切换外观: {colorSchemeName}");
    }

    private void SelectThemeStyle(string? themeStyleName)
    {
        if (string.IsNullOrWhiteSpace(themeStyleName))
            return;

        ThemeManager.Instance.ApplyThemeStyle(themeStyleName);
        _settings.ScheduleSave(CollectUserSettings);
        _logService.AddLog($"已切换风格: {themeStyleName}");
    }

    public void UpdateSystemColorScheme(bool prefersDark)
    {
        _systemPrefersDarkColorScheme = prefersDark;

        if (AutoSwitchColorSchemeEnabled)
            ApplySystemColorScheme();
    }

    private void ApplySystemColorScheme()
    {
        if (_systemPrefersDarkColorScheme is not { } prefersDark)
            return;

        var colorSchemeName = prefersDark
            ? ThemeManager.DarkModeSchemeName
            : ThemeManager.whiteGraySchemeName;

        ThemeManager.Instance.ApplyColorScheme(colorSchemeName, followSystemThemeVariant: true);
        _settings.ScheduleSave(CollectUserSettings);
    }

    private void SelectEditorTab(string? tabIndexText)
    {
        if (int.TryParse(tabIndexText, out var tabIndex))
        {
            if (tabIndex == 2)
            {
                OpenConfig("user");
                return;
            }
            if (tabIndex == 3)
            {
                OpenConfig("feature");
                return;
            }
            SelectedEditorTab = Math.Clamp(tabIndex, 0, 1);
            IsConfigModalOpen = false;
            return;
        }

        if (string.Equals(tabIndexText, "config", StringComparison.OrdinalIgnoreCase))
            OpenConfig("user");
        else if (string.Equals(tabIndexText, "feature", StringComparison.OrdinalIgnoreCase))
            OpenConfig("feature");
    }

    private void OpenConfig(string? section)
    {
        SelectedConfigSection = NormalizeConfigSection(section);
        IsConfigModalOpen = true;
    }

    private void SelectConfigSection(string? section)
    {
        SelectedConfigSection = NormalizeConfigSection(section);
    }

    private static int NormalizeConfigSection(string? section)
    {
        return section?.Trim().ToLowerInvariant() switch
        {
            "feature" or "feature-center" or "1" => 1,
            "about" or "2" => 2,
            _ => 0
        };
    }

    private void CloseConfigModal()
    {
        IsConfigModalOpen = false;
    }

    private void ResetWelcomeText()
    {
        WelcomeText = ConfigState.DefaultWelcomeText;
    }

    private async Task CheckUpdateAsync()
    {
        IsCheckingUpdate = true;
        CheckUpdateButtonText = L10n.T("Text.Status.CheckingUpdate");
        try
        {
            var r = await _updateService.CheckAsync();
            _lastUpdateCheckResult = r;
            CheckUpdateButtonText = FormatUpdateCheckButtonText(r);
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    private void OpenGitHub()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/EasyConNS/EasyCon") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logService.AddLog($"打开浏览器失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 由 MainWindow 调用：用户选择了项目目录后加载文件树。
    /// </summary>
    public void OpenProjectFromDirectory(string directoryPath)
    {
        _projectDirectoryPath = directoryPath;
        _openedProjectDirectoryPath = directoryPath;
        _fileTreeViewModel.LoadDirectory(directoryPath);
        _logService.AddLog($"已打开项目: {directoryPath}");
    }

    /// <summary>
    /// 获取当前项目目录路径（供 MainWindow 调用）。
    /// </summary>
    public string? GetCurrentProjectDirectory() => _projectDirectoryPath;

    private void OnFileTreeFileActivated(string filePath)
    {
        // 双击文件时不更新目录，只在右侧标签页打开内容
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        switch (ext)
        {
            case ".txt":
            case ".ecs":
            case ".md":
            case ".py":
                CurrentScriptPath = filePath;
                SelectedEditorTab = 0;
                InitializeEmbeddedEditor(filePath);
                break;
            case ".il":
                SelectedEditorTab = 1;
                _tagCoordinator?.LoadLabelFile(filePath);
                break;
            default:
                _logService.AddLog($"暂不支持打开该文件类型: {ext}");
                break;
        }
    }

    private void InitializeMonitorViewModel()
    {
        try
        {
            _monitorViewModel = new MonitorViewModel(_captureService);
            IsMonitorVisible = true;
            OnPropertyChanged(nameof(MonitorVM));
        }
        catch (Exception ex)
        {
            _logService.AddLog($"初始化监视器失败: {ex.Message}");
        }
    }

    private void InitializeTagEditor()
    {
        _tagCoordinator = new TagEditorCoordinator(_captureService, _dialogService, _logService, _imageProcessor, _recognition);
        _tagCoordinator.Bind(_tagCoordinator.ViewModel);
    }

    private void InitializeSampleData(IServerClient? server)
    {
        // 无后台 server（如测试/本地降级）时直接汇总；有 server 时等待首次健康连接，
        // 重新枚举串口/视频源后再输出，避免启动竞态把数量固定为 0。
        if (server is null)
        {
            LogSourceSummary();
            return;
        }

        void OnServerStateChanged(ServerConnectionState state)
        {
            if (state != ServerConnectionState.Connected) return;
            server.StateChanged -= OnServerStateChanged;
            _ = _ui.InvokeAsync(RefreshSourceSummaryAsync);
        }

        server.StateChanged += OnServerStateChanged;
        if (server.State == ServerConnectionState.Connected)
        {
            server.StateChanged -= OnServerStateChanged;
            _ = RefreshSourceSummaryAsync();
        }
    }

    private async Task RefreshSourceSummaryAsync()
    {
        if (Interlocked.Exchange(ref _sourceSummaryStarted, 1) != 0) return;
        try
        {
            Audio.RefreshAudioSources();
            await Task.WhenAll(Switch.RefreshSerialPortsAsync(), Capture.RefreshCaptureSourcesAsync()).ConfigureAwait(false);
            await _ui.InvokeAsync(LogSourceSummary).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _sourceSummaryStarted, 0);
            _logService.AddLog($"刷新设备来源失败: {ex.Message}");
        }
    }

    private void LogSourceSummary()
    {
        // 串口/视频源/控制源列表由各连接子 ViewModel 刷新
        _logService.AddLog($"已加载 {Switch.SerialPortOptions.Count} 个可用串口, {Capture.CaptureSourceOptions.Count} 个视频源, {Audio.AudioSourceOptions.Count} 个音频源");
    }
    private async Task OpenScriptAsync()
    {
        IReadOnlyList<string> files;
        try
        {
            files = await _dialogService.OpenFilesAsync("打开脚本文件",
            [
                new FileDialogFilter("ECS脚本文件", ["*.ecs"]),
                new FileDialogFilter("Python脚本", ["*.py"]),
                new FileDialogFilter("文本文件", ["*.txt"]),
                new FileDialogFilter("所有文件", ["*"])
            ]);
        }
        catch (Exception ex)
        {
            _logService.AddLog($"打开文件对话框失败: {ex.Message}");
            return;
        }

        if (files.Count > 0)
            OpenScriptFromPath(files[0]);
    }

    private void OnOpenScriptRequested()
    {
        _ = OpenScriptAsync();
    }

    private void OnOpenProjectFolderRequested()
    {
        _ = OpenProjectFolderAsync();
    }

    private void OnSaveScriptRequested()
    {
        ExecuteSaveCommand(SaveScriptCommand);
    }

    private void OnSaveScriptAsRequested()
    {
        ExecuteSaveCommand(SaveScriptAsCommand);
    }

    private static void ExecuteSaveCommand(IAsyncRelayCommand command)
    {
        if (command.CanExecute(null))
            _ = command.ExecuteAsync(null);
    }

    private async Task OpenProjectFolderAsync()
    {
        var startPath = _projectDirectoryPath
            ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        string? folder;
        try
        {
            folder = await _dialogService.OpenFolderAsync("打开项目目录", startPath);
        }
        catch (Exception ex)
        {
            _logService.AddLog($"打开项目目录失败: {ex.Message}");
            return;
        }

        if (folder != null)
            OpenProjectFromDirectory(folder);
    }

    private async Task SaveScriptAsync()
    {
        await SaveScriptCoreAsync(saveAs: false);
    }

    private async Task SaveScriptAsAsync()
    {
        await SaveScriptCoreAsync(saveAs: true);
    }

    private async Task SaveScriptCoreAsync(bool saveAs)
    {
        if (IsSavingScript || !CanSaveScript())
            return;

        if (!_doc.TryBeginSave())
            return;
        try
        {
            bool hadSelectedScriptPath = HasSelectedScriptPath();
            bool needsSaveDialog = saveAs || _doc.NeedsSaveDialog;
            string targetPath;
            if (needsSaveDialog)
            {
                bool isPython = HasSelectedScriptPath() && CurrentScriptPath.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
                string suggestedName = HasSelectedScriptPath()
                    ? Path.GetFileName(CurrentScriptPath)
                    : $"{ScriptPathSentinels.UntitledScript}.ecs";
                string? selectedPath;
                try
                {
                    selectedPath = await _dialogService.SaveFileAsync("另存为", isPython ? "py" : "ecs",
                    [
                        new FileDialogFilter("ECS脚本文件", ["*.ecs"]),
                        new FileDialogFilter("Python脚本", ["*.py"]),
                        new FileDialogFilter("文本文件", ["*.txt"]),
                        new FileDialogFilter("所有文件", ["*"])
                    ], suggestedName);
                }
                catch (Exception ex)
                {
                    _logService.AddLog($"保存对话框失败: {ex.Message}");
                    return;
                }

                if (selectedPath == null)
                    return;

                targetPath = selectedPath;
            }
            else
            {
                targetPath = CurrentScriptPath;
            }

            if (!_doc.WriteToFile(targetPath))
                return;

            CurrentScriptPath = targetPath;
            IsScriptModified = false;
            _logService.AddLog($"已保存脚本: {targetPath}");

            if (!string.IsNullOrWhiteSpace(_projectDirectoryPath))
            {
                if (IsPathInsideDirectory(targetPath, _projectDirectoryPath, _fileSystem))
                    _fileTreeViewModel.NotifyFileSaved(targetPath);
            }
            else if (saveAs || !hadSelectedScriptPath)
            {
                string? directory = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    _projectDirectoryPath = directory;
                    await _fileTreeViewModel.LoadDirectoryAsync(directory);
                }
            }
        }
        finally
        {
            _doc.EndSave();
        }
    }

    private bool CanSaveScript()
    {
        return !IsSavingScript
            && IsTextEditorTabSelected
            && (CurrentScriptPath == ScriptPathSentinels.UntitledScript || HasSelectedScriptPath() || IsScriptModified);
    }

    private void NotifySaveCommandCanExecuteChanged()
    {
        SaveScriptCommand?.NotifyCanExecuteChanged();
        SaveScriptAsCommand?.NotifyCanExecuteChanged();
    }

    private void OnFileTreeSortModeChanged()
    {
        _settings.ScheduleSave(CollectUserSettings);
    }

    private void CloseScript()
    {
        _doc.Close();
        SelectedEditorTab = 0;
    }

    private void NewScript()
    {
        _doc.NewUntitled();
        SelectedEditorTab = 0;
        _logService.AddLog("已新建脚本");
    }

    private void CloseProject()
    {
        _projectDirectoryPath = null;
        _openedProjectDirectoryPath = null;
        _fileTreeViewModel.LoadDirectory(null);
        _logService.AddLog("已关闭项目");
    }

    private bool HasSelectedScriptPath() => _doc.HasSelectedPath;

    /// <summary>
    /// 从路径打开脚本，加载文件树并初始化内嵌编辑器。
    /// </summary>
    public void OpenScriptFromPath(string path)
    {
        // 状态段迁移至文档服务：设路径 + 静默载文本 + 清脏（顺序同原实现）
        var fileText = File.Exists(path) ? _fileStorage.ReadAllText(path) : string.Empty;
        _doc.OpenFromPath(path, fileText);
        SelectedEditorTab = 0;

        // 更新文件树到脚本所在目录
        var dir = Path.GetDirectoryName(path);
        _projectDirectoryPath = dir;
        _openedProjectDirectoryPath = null;
        _fileTreeViewModel.LoadDirectory(dir);

        // 初始化内嵌编辑器（加载文件内容不属于用户修改）。编辑器 Clear/Load 会经 TwoWay
        // 绑定回写文本并瞬时置脏，行尾清脏等价于原实现的 IsScriptModified = false。
        InitializeEmbeddedEditor(path);
        _doc.IsModified = false;
    }

    /// <summary>
    /// 请求主窗口初始化内嵌编辑器。由 MainWindow 调用。
    /// </summary>
    public event Action<string>? EmbeddedEditorInitializeRequested;

    /// <summary>
    /// 当前编辑区文本（TwoWay 绑定到 ScriptEditorControl.EditorText）。状态由 _doc 持有。
    /// </summary>
    public string EditorText { get => _doc.Text; set => _doc.Text = value; }

    /// <summary>
    /// 当前脚本内容是否有未保存的修改。状态由 _doc 持有。
    /// </summary>
    public bool IsScriptModified { get => _doc.IsModified; set => _doc.IsModified = value; }

    /// <summary>保存闸门代理：置 true 走幂等 TryBeginSave，置 false 走 EndSave。</summary>
    public bool IsSavingScript { get => _doc.IsSaving; set { if (value) _doc.TryBeginSave(); else _doc.EndSave(); } }

    /// <summary>
    /// 脚本文档服务状态变化 → VM 对外通知（同步执行，无 Dispatcher 转发）。
    /// 逐条复刻被删除的 partial 回调语义；四个属性原本均无 [NotifyCanExecuteChangedFor] 特性，
    /// 命令通知全部来自 partial（SaveScript/SaveScriptAs 经 NotifySaveCommandCanExecuteChanged，
    /// OpenEditor 仅在 CurrentPath 变化时通知）。
    /// </summary>
    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IScriptDocumentService.Text):
                // 原 OnEditorTextChanged：脏标记已由服务内置；文本变化仍需通知绑定与命令重估
                OnPropertyChanged(nameof(EditorText));
                NotifySaveCommandCanExecuteChanged();
                break;
            case nameof(IScriptDocumentService.IsModified):
                // 原 OnIsScriptModifiedChanged
                OnPropertyChanged(nameof(IsScriptModified));
                OnPropertyChanged(nameof(ScriptDisplayPath));
                NotifySaveCommandCanExecuteChanged();
                break;
            case nameof(IScriptDocumentService.IsSaving):
                // 原 OnIsSavingScriptChanged
                OnPropertyChanged(nameof(IsSavingScript));
                NotifySaveCommandCanExecuteChanged();
                break;
            case nameof(IScriptDocumentService.CurrentPath):
                // 原 OnCurrentScriptPathChanged
                OnPropertyChanged(nameof(CurrentScriptPath));
                (OpenEditorCommand as RelayCommand)?.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(ScriptDisplayPath));
                NotifySaveCommandCanExecuteChanged();
                break;
        }
    }

    /// <summary>
    /// 格式化当前脚本（委托给 ToolCallService，供 FormatScriptCommand 绑定）。
    /// </summary>
    private Task<string> FormatScriptAsync() => _toolCallService.FormatScriptAsync();

    /// <summary>
    /// 请求主窗口弹出打开项目目录对话框。
    /// </summary>

    /// <summary>
    /// 请求主窗口切换代码折叠显示状态。
    /// </summary>
    public event Action<bool>? FoldingVisibilityChanged;

    private void InitializeEmbeddedEditor(string filePath)
    {
        EmbeddedEditorInitializeRequested?.Invoke(filePath);
    }
    private void ShowMonitor()
    {
        try
        {
            if (_monitorViewModel == null)
            {
                _monitorViewModel = new MonitorViewModel(_captureService);
                OnPropertyChanged(nameof(MonitorVM));
            }

            IsMonitorVisible = true;
            _monitorViewModel.StartMonitoring();
        }
        catch (Exception ex)
        {
            _logService.AddLog($"显示监视器失败: {ex.Message}");
        }
    }

    private bool CanOpenEditor()
    {
        return HasSelectedScriptPath();
    }

    private void OpenEditor()
    {
        if (!CanOpenEditor()) return;
        SelectedEditorTab = 0;
        InitializeEmbeddedEditor(CurrentScriptPath);
    }

    private void OpenTagEditor()
    {
        // 切换到标签编辑标签页
        SelectedEditorTab = 1;
    }

    private void ToggleMonitorPause()
    {
        IsMonitorPaused = !IsMonitorPaused;
    }

    private void OpenESPConfig()
    {
        _windowService.Show(WindowKeys.EspConfig);
    }

    private void OpenAlertConfig()
    {
        _windowService.Show(WindowKeys.AlertConfig);
    }

    private void OpenModelsConfig()
    {
        _windowService.Show(WindowKeys.ModelsConfig);
    }

    private void OpenMcpConfig()
    {
        _windowService.Show(WindowKeys.McpConfig);
    }

    private void ToggleMonitorVisibility()
    {
        IsMonitorVisible = !IsMonitorVisible;
        if (_monitorViewModel == null) return;

        if (IsMonitorVisible)
            _monitorViewModel.StartMonitoring();
        else
            _monitorViewModel.StopMonitoring();
    }

    private void RestoreDefaultLayout()
    {
        IsIdleThreeColumnLayoutSelected = true;
        IsIdleTwoColumnLayoutSelected = false;
        IsRunningThreeColumnLayoutSelected = false;
        IsRunningTwoColumnLayoutSelected = true;
        IsRunningOneColumnLayoutSelected = false;
    }

    partial void OnIsIdleThreeColumnLayoutSelectedChanged(bool value)
    {
        if (value)
            IsIdleTwoColumnLayoutSelected = false;
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnIsIdleTwoColumnLayoutSelectedChanged(bool value)
    {
        if (value)
            IsIdleThreeColumnLayoutSelected = false;
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnIsRunningThreeColumnLayoutSelectedChanged(bool value)
    {
        if (value)
        {
            IsRunningTwoColumnLayoutSelected = false;
            IsRunningOneColumnLayoutSelected = false;
        }
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnIsRunningTwoColumnLayoutSelectedChanged(bool value)
    {
        if (value)
        {
            IsRunningThreeColumnLayoutSelected = false;
            IsRunningOneColumnLayoutSelected = false;
        }
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnIsRunningOneColumnLayoutSelectedChanged(bool value)
    {
        if (value)
        {
            IsRunningThreeColumnLayoutSelected = false;
            IsRunningTwoColumnLayoutSelected = false;
        }
        _settings.ScheduleSave(CollectUserSettings);
    }

    private void ShowScriptSyntax()
    {
        _windowService.Show(WindowKeys.ScriptSyntax);
    }

    private void OpenAiAgent()
    {
        AiAgent.IsOpen = true;
    }

    private void OpenCommandPalette()
    {
        Palette.Open(BuildPaletteItems(), _recentCommandKeys, RecordPaletteCommand);
    }

    /// <summary>设置监视器 + 输出面板的停靠方向；上/下为横向分栏，左/右为纵向上下排列。</summary>
    private void SelectPanelDock(string? dock)
    {
        PanelDock = NormalizePanelDock(dock);
        IsBottomPanelVisible = true;
    }

    private void CopyDiagnosticStatus()
    {
        DiagnosticStatusCopyRequested?.Invoke(BuildDiagnosticStatusText());
        _logService.AddLog(L10n.T("Text.Diagnostic.CopiedLog"));
    }

    /// <summary>生成可跨设备粘贴的纯文本诊断摘要：版本/环境 + 四类设备状态与已选端点 + 工作区状态。</summary>
    public string BuildDiagnosticStatusText()
    {
        StringBuilder sb = new();
        sb.AppendLine($"EasyCon {CurrentVersion}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Language: {SelectedLanguageCode}");
        sb.AppendLine($"Theme: {ThemeManager.Instance.SelectedThemeStyleName} / {ThemeManager.Instance.SelectedColorSchemeName}");
        sb.AppendLine($"MCU: {Switch.NintendoSwitchStatus} | {Switch.SelectedSerialPort ?? "-"}");
        sb.AppendLine($"Capture: {Capture.CaptureSourceStatus} | {Capture.SelectedCaptureSource ?? "-"} | backend={Capture.SelectedCaptureType}");
        sb.AppendLine($"Audio: {Audio.AudioSourceStatus} | {Audio.SelectedAudioSource?.Name ?? "-"}");
        sb.AppendLine($"Controller: {Controller.ControlSourceStatus} | {Controller.SelectedControlSource?.DisplayName ?? "-"}");
        sb.AppendLine($"Script: {(IsRunning ? "running" : "idle")} | {CurrentScriptPath}");
        sb.AppendLine($"Workspace: tab={SelectedEditorTab}, bottomPanel={IsBottomPanelVisible}, dock={PanelDock}, monitor={IsMonitorVisible}, deviceDrawer={IsDevicePanelOpen}, debugLog={ShowDebugInfo}");
        return sb.ToString();
    }

    private void OpenTool(string? toolKey)
    {
        switch (toolKey)
        {
            case "ai":
                OpenAiAgentCommand.Execute(null);
                break;
            case "syntax":
                ShowScriptSyntaxCommand.Execute(null);
                break;
            case "audio-labels":
                OpenAudioLabelsCommand.Execute(null);
                break;
            case "audio-match":
                OpenAudioMatchTestCommand.Execute(null);
                break;
            case "esp":
                OpenESPConfigCommand.Execute(null);
                break;
            case "drawing":
                OpenDrawingBoardCommand.Execute(null);
                break;
            case "key-mapping":
                Controller.EditKeyMappingCommand.Execute(null);
                break;
            case "alert":
                OpenAlertConfigCommand.Execute(null);
                break;
            case "models":
                OpenModelsConfigCommand.Execute(null);
                break;
            case "mcp":
                OpenMcpConfigCommand.Execute(null);
                break;
        }
    }

    private static bool ResolveColorSchemeArgument(string argument, out object? parameter)
    {
        parameter = argument.Trim().ToLowerInvariant() switch
        {
            "浅色" or "light" or "white" or "亮色" => "浅色",
            "暖色" or "warm" => "暖色",
            "深色" or "dark" or "暗色" => "深色",
            _ => null
        };
        return parameter != null;
    }

    private static bool ResolveThemeStyleArgument(string argument, out object? parameter)
    {
        parameter = argument.Trim().ToLowerInvariant() switch
        {
            "默认" or "经典" or "classic" or "default" => "默认",
            "卡片" or "card" or "rounded" => "卡片",
            _ => null
        };
        return parameter != null;
    }

    private static bool ResolveToolArgument(string argument, out object? parameter)
    {
        parameter = argument.Trim().ToLowerInvariant() switch
        {
            "ai" or "agent" or "ai agent" or "助手" or "ai助手" => "ai",
            "syntax" or "语法" or "脚本语法" => "syntax",
            "audio-labels" or "audio labels" or "labels" or "音频标签" => "audio-labels",
            "audio-match" or "audio match" or "match" or "音频匹配" or "匹配测试" => "audio-match",
            "esp" or "esp32" or "手柄配置" => "esp",
            "drawing" or "draw" or "drawing board" or "画图" or "画板" or "喷射战士" or "splatoon" => "drawing",
            "key-mapping" or "key mapping" or "key" or "mapping" or "按键映射" or "按键" => "key-mapping",
            "alert" or "push" or "推送" or "推送设置" => "alert",
            "models" or "model" or "模型" or "模型设置" => "models",
            "mcp" or "mcp服务器" or "mcp servers" => "mcp",
            _ => null
        };
        return parameter != null;
    }

    private void RecordPaletteCommand(string key)
    {
        _recentCommandKeys.Remove(key);
        _recentCommandKeys.Insert(0, key);
        if (_recentCommandKeys.Count > MaxRecentCommands)
            _recentCommandKeys.RemoveRange(MaxRecentCommands, _recentCommandKeys.Count - MaxRecentCommands);
        _settings.ScheduleSave(CollectUserSettings);
    }

    /// <summary>
    /// 构造命令面板清单（每次打开时重建：随语言、运行状态与命令可用性刷新）。
    /// 不可执行的命令直接省略，避免面板里出现点了没反应的条目。
    /// </summary>
    private IReadOnlyList<CommandPaletteItem> BuildPaletteItems()
    {
        List<CommandPaletteItem> items = [];
        string runCategory = L10n.T("Text.Command.Category.Run");
        string fileCategory = L10n.T("Text.Command.Category.File");
        string editCategory = L10n.T("Text.Command.Category.Edit");
        string viewCategory = L10n.T("Text.Command.Category.View");
        string toolsCategory = L10n.T("Text.Command.Category.Tools");
        string configCategory = L10n.T("Text.Command.Category.Config");

        void Add(string key, string title, string category, string shortcut, ICommand command, object? parameter = null)
        {
            if (command.CanExecute(parameter))
                items.Add(new CommandPaletteItem(key, title, category, shortcut, command, parameter));
        }

        Add("run-script", IsRunning ? L10n.T("Text.Command.StopScript") : L10n.T("Text.Command.RunScript"), runCategory, GetShortcutDisplay("run", "F5"), RunScriptCommand);
        Add("save-script", L10n.T("Text.WorkTree.SaveScript"), fileCategory, GetShortcutDisplay("save", "Ctrl+S"), SaveScriptCommand);
        Add("save-script-as", L10n.T("Text.WorkTree.SaveScriptAs"), fileCategory, GetShortcutDisplay("save-as", "Ctrl+Shift+S"), SaveScriptAsCommand);
        Add("open-script", L10n.T("Text.Command.OpenScript"), fileCategory, string.Empty, OpenScriptCommand);
        Add("close-script", L10n.T("Text.Command.CloseScript"), fileCategory, string.Empty, CloseScriptCommand);
        Add("format-script", L10n.T("Text.Command.Format"), editCategory, GetShortcutDisplay("format", "Ctrl+Shift+F"), FormatScriptCommand);
        Add("tab-editor", L10n.T("Text.Tab.Editor"), viewCategory, GetShortcutDisplay("tab-editor", "Ctrl+1"), SelectEditorTabCommand, "0");
        Add("tab-tag-editor", L10n.T("Text.Tab.TagEditor"), viewCategory, GetShortcutDisplay("tab-tag", "Ctrl+2"), SelectEditorTabCommand, "1");
        Add("tab-user-config", L10n.T("Text.Tab.UserConfig"), viewCategory, GetShortcutDisplay("tab-config", "Ctrl+3"), OpenConfigCommand, "user");
        Add("tab-feature-center", L10n.T("Text.Tab.FeatureCenter"), viewCategory, GetShortcutDisplay("tab-feature", "Ctrl+4"), OpenConfigCommand, "feature");
        Add("dock-bottom", L10n.T("Text.Command.DockBottom"), viewCategory, string.Empty, SelectPanelDockCommand, "bottom");
        Add("dock-right", L10n.T("Text.Command.DockRight"), viewCategory, string.Empty, SelectPanelDockCommand, "right");
        Add("dock-left", L10n.T("Text.Command.DockLeft"), viewCategory, string.Empty, SelectPanelDockCommand, "left");
        Add("dock-top", L10n.T("Text.Command.DockTop"), viewCategory, string.Empty, SelectPanelDockCommand, "top");
        Add("toggle-monitor", MonitorVisibilityButtonText, viewCategory, GetShortcutDisplay("monitor", "Ctrl+Shift+M"), ToggleMonitorVisibilityCommand);
        Add("toggle-bottom-panel", L10n.T("Text.BottomPanel.Toggle"), viewCategory, GetShortcutDisplay("bottom-panel", "Ctrl+J"), ToggleBottomPanelCommand);
        Add("toggle-device-panel", L10n.T("Text.Device.Title"), viewCategory, GetShortcutDisplay("device", "Ctrl+Shift+D"), ToggleDevicePanelCommand);
        Add("clear-log", L10n.T("Text.Btn.ClearOutput"), viewCategory, string.Empty, ClearLogCommand);
        Add("copy-diagnostic", L10n.T("Text.Diagnostic.Copy"), toolsCategory, string.Empty, CopyDiagnosticStatusCommand);
        Add("open-ai-agent", "AI Agent", toolsCategory, GetShortcutDisplay("ai-agent", "Ctrl+Shift+A"), OpenAiAgentCommand);
        Add("script-syntax", L10n.T("Text.Btn.ScriptSyntax"), toolsCategory, string.Empty, ShowScriptSyntaxCommand);
        Add("audio-labels", L10n.T("Text.AudioLabel.Title"), toolsCategory, string.Empty, OpenAudioLabelsCommand);
        Add("audio-match-test", L10n.T("Text.AudioMatch.Title"), toolsCategory, string.Empty, OpenAudioMatchTestCommand);
        Add("esp-config", L10n.T("Text.Feature.ESPConfig"), toolsCategory, string.Empty, OpenESPConfigCommand);
        Add("drawing-board", L10n.T("Text.Feature.Splatoon"), toolsCategory, string.Empty, OpenDrawingBoardCommand);
        Add("key-mapping", L10n.T("Text.Btn.KeyMapping"), toolsCategory, string.Empty, Controller.EditKeyMappingCommand);
        Add("alert-config", L10n.T("Text.Config.PushSettings"), configCategory, string.Empty, OpenAlertConfigCommand);
        Add("models-config", L10n.T("Text.Config.Models"), configCategory, string.Empty, OpenModelsConfigCommand);
        Add("mcp-config", L10n.T("Text.Config.McpServers"), configCategory, string.Empty, OpenMcpConfigCommand);
        Add("check-update", L10n.T("Text.Config.CheckUpdate"), configCategory, string.Empty, CheckUpdateCommand);
        Add("open-github", L10n.T("Text.Command.OpenGitHub"), configCategory, string.Empty, OpenGitHubCommand);

        // 动态参数命令：支持「命令 参数」形式，例如「配色 深色」「风格 卡片」「工具 喷射战士」
        items.Add(new CommandPaletteItem("color-scheme", L10n.T("Text.Command.ColorScheme"), viewCategory, string.Empty, SelectColorSchemeCommand)
        {
            Keywords = "配色 颜色 外观 主题 light warm dark scheme color",
            ArgumentHint = L10n.T("Text.Command.ColorScheme.Hint"),
            ArgumentResolver = ResolveColorSchemeArgument,
        });
        items.Add(new CommandPaletteItem("theme-style", L10n.T("Text.Command.ThemeStyle"), viewCategory, string.Empty, SelectThemeStyleCommand)
        {
            Keywords = "主题 风格 外观 经典 卡片 classic card default rounded theme style",
            ArgumentHint = L10n.T("Text.Command.ThemeStyle.Hint"),
            ArgumentResolver = ResolveThemeStyleArgument,
        });
        items.Add(new CommandPaletteItem("open-tool", L10n.T("Text.Command.OpenTool"), toolsCategory, string.Empty, OpenToolCommand)
        {
            Keywords = "工具 打开 ai agent 语法 音频标签 匹配测试 esp 手柄 画图 画板 喷射战士 按键映射 推送 模型 mcp tool",
            ArgumentHint = L10n.T("Text.Command.OpenTool.Hint"),
            ArgumentResolver = ResolveToolArgument,
        });
        return items;
    }

    private string? GetCurrentScriptRootDirectory()
    {
        var currentPath = CurrentScriptPath;
        // 用 HasSelectedScriptPath 语义判定（原实现硬编码中文哨兵 "未选择脚本"，英文界面下失效）
        if (HasSelectedScriptPath() && File.Exists(currentPath))
        {
            if (IsPathInsideDirectory(currentPath, _projectDirectoryPath, _fileSystem))
                return _projectDirectoryPath;

            return Path.GetDirectoryName(currentPath);
        }

        return _projectDirectoryPath;
    }

    private static bool IsPathInsideDirectory(string filePath, string? directoryPath, IFileSystem fileSystem)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !fileSystem.DirectoryExists(directoryPath))
            return false;

        try
        {
            var relativePath = Path.GetRelativePath(directoryPath, filePath);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return relativePath == "."
                || (relativePath != ".."
                    && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", pathComparison)
                    && !relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", pathComparison)
                    && !Path.IsPathRooted(relativePath));
        }
        catch
        {
            return false;
        }
    }

    partial void OnIsMonitorPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(MonitorPauseButtonText));
        if (_monitorViewModel == null) return;
        if (value)
            _monitorViewModel.StopMonitoring();
        else
            _monitorViewModel.StartMonitoring();
    }

    partial void OnIsMonitorVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(MonitorVisibilityButtonText));
    }

    partial void OnIsMonitorFullScreenChanged(bool value)
    {
        // 切换预览分辨率档位：全屏 1080、小窗 720
        _monitorViewModel?.SetPreviewFullScreen(value);
        if (value)
        {
            // 进入全屏：确保监视器可见且在拉流（即使之前被隐藏/暂停）
            if (!IsMonitorVisible)
                IsMonitorVisible = true;
            if (IsMonitorPaused)
                IsMonitorPaused = false;
            _monitorViewModel?.StartMonitoring();
        }
    }
    partial void OnIsAutoCompletionEnabledChanged(bool value)
    {
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnAutoSwitchLayoutEnabledChanged(bool value)
    {
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnAutoSwitchColorSchemeEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(IsManualColorSchemeEnabled));

        if (value)
            ApplySystemColorScheme();

        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnShowFoldingChanged(bool value)
    {
        FoldingVisibilityChanged?.Invoke(value);
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnWelcomeTextChanged(string value)
    {
        Welcome.SetWelcomeText(value);
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnSelectedEditorTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsTextEditorTabSelected));
        OnPropertyChanged(nameof(IsTagEditorTabSelected));
        OnPropertyChanged(nameof(IsCardEditorHeaderVisible));
        if (IsConfigModalOpen)
            IsConfigModalOpen = false;
        NotifySaveCommandCanExecuteChanged();
        _settings.ScheduleSave(CollectUserSettings);
    }

    partial void OnSelectedConfigSectionChanged(int value)
    {
        OnPropertyChanged(nameof(IsUserConfigSectionSelected));
        OnPropertyChanged(nameof(IsFeatureCenterSectionSelected));
        OnPropertyChanged(nameof(IsAboutSectionSelected));
    }

    private void DropFile(string? path)
    {
        if (!string.IsNullOrEmpty(path))
            OpenScriptFromPath(path);
    }

    [ObservableProperty]
    private bool _showDebugInfo;

    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStartRecordEnabled));
        OnPropertyChanged(nameof(IsStopRecordEnabled));
    }

    partial void OnShowDebugInfoChanged(bool value)
    {
        _deviceService.ShowDebugInfo = value;
        _settings.ScheduleSave(CollectUserSettings);
    }

    private async Task RunScriptAsync()
    {
        try
        {
            if (_scriptService.IsRunning)
            {
                _scriptService.Stop();
                return;
            }

            string[]? args = null;
            if (HasArgsShebang(EditorText))
            {
                args = await _dialogService.ShowScriptArgsDialogAsync();
                if (args == null) return; // 用户取消
            }

            string? fileName = HasSelectedScriptPath() ? CurrentScriptPath : null;
            _scriptService.RunFromContent(EditorText, args, fileName);
        }
        catch (Exception ex)
        {
            _logService.AddLog(string.Format(L10n.T("Text.Msg.RunScriptFail"), ex.Message));
        }
    }

    private static bool HasArgsShebang(string script)
    {
        var firstLine = script.Split('\n', '\r').FirstOrDefault()?.Trim();
        return firstLine != null && firstLine.StartsWith("#! args");
    }

    private void ClearLog()
    {
        _logService.Clear();
    }

    // 公共方法用于添加日志
    public void AddLog(string message)
    {
        _logService.AddLog(message);
    }

    /// <summary>打开应用内关闭确认浮层（替代独立模态子窗口，避免关闭后键盘焦点丢失）。</summary>
    public void RequestCloseConfirm() => IsCloseConfirmOpen = true;

    private void ConfirmClose()
    {
        IsCloseConfirmOpen = false;
        CloseConfirmed?.Invoke();
    }

    private void CancelCloseConfirm()
    {
        IsCloseConfirmOpen = false;
    }

    /// <summary>
    /// 主窗口关闭时调用，关闭所有子窗口和监视器。
    /// </summary>
    public void OnMainWindowClosing()
    {
        Welcome.Stop();

        // 解除标签编辑器协调器的事件订阅
        _tagCoordinator?.Dispose();

        // 立即写入防抖中挂起的用户配置
        _settings.Flush(CollectUserSettings);

        // 关闭嵌入式监视器
        if (_monitorViewModel != null)
        {
            _monitorViewModel.Close();
            _monitorViewModel = null;
        }

        Audio.Dispose();

        // 主窗口一关 vpad 必须退出（覆盖层 + SDL 键盘钩子），不能等 desktop.Exit：
        // 任何残留窗口拖住 lifetime 都会让 vpad 挂着（ac7e16c 回归）。Disconnect 幂等；
        // Dispose（SDL3 事件循环等）仍留在 App desktop.Exit 单一清理入口。
        _controllerService.Disconnect();

        // 取消在途 AI 请求并退订其静态事件订阅
        AiAgent.Dispose();

        // 释放 MCP 连接（终止子进程）。DisposeAsync 内含最长数秒的进程等待，
        // 放到后台执行，避免拖住窗口关闭；异常仅记日志（进程即将退出）。
        _ = Task.Run(async () =>
        {
            try
            {
                await _mcpManager.DisposeAsync();
            }
            catch (Exception ex)
            {
                _logService.AddLog($"MCP 清理失败: {ex.Message}");
            }
        });
    }
    private async Task StartRecordAsync()
    {
        if (IsRecording)
        {
            _logService.AddLog("脚本录制已在进行中");
            return;
        }

        if (!Switch.IsNintendoSwitchConnected)
        {
            _logService.AddLog(L10n.T("Text.Msg.ConnectFirst"));
            return;
        }

        if (!Controller.IsControllerConnected)
        {
            _logService.AddLog("请先连接虚拟手柄");
            return;
        }

        _logService.AddLog(L10n.T("Text.Msg.RecordStart"));
        try
        {
            bool ok = (await _deviceService.CommandAsync(new("start-record"))).Ok;
            await _ui.InvokeAsync(() => IsRecording = ok);
        }
        catch (Exception ex)
        {
            _logService.AddLog($"开始录制失败: {ex.Message}");
        }
    }

    private async Task StopRecordAsync()
    {
        if (!Switch.IsNintendoSwitchConnected)
        {
            _logService.AddLog(L10n.T("Text.Msg.ConnectFirst"));
            return;
        }

        if (!IsRecording)
        {
            _logService.AddLog("当前没有正在录制的脚本");
            return;
        }

        try
        {
            if (!(await _deviceService.CommandAsync(new("stop-record"))).Ok) return;
            await _ui.InvokeAsync(() => IsRecording = false);
            string? script = (await _deviceService.CommandAsync(new("get-record-script"))).Text;
            if (!string.IsNullOrEmpty(script))
            {
                await _ui.InvokeAsync(() => EditorText = script);
                _logService.AddLog("录制完成，脚本已加载到编辑器");
            }
            else
            {
                _logService.AddLog("录制完成，但没有生成脚本内容");
            }
        }
        catch (Exception ex)
        {
            // StopRecord 失败时保持 IsRecording=true，允许用户重试停止
            _logService.AddLog($"停止录制失败: {ex.Message}");
        }
    }
}