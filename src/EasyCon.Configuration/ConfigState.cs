namespace EasyCon.Core.Config;

public record ConfigState
{
    public const string DefaultWelcomeText = "欢迎使用 easycon";

    public string CaptureType { get; set; } = "ANY";
    [System.Text.Json.Serialization.JsonPropertyName("controller_profile")]
    public ControllerProfile? ControllerProfile { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("capture_profile")]
    public CaptureProfile? CaptureProfile { get; set; }
    public bool ShowControllerHelp { get; set; } = true;
    public bool EnableAutoCompletion { get; set; } = false;
    public bool AutoRunAfterFlash { get; set; } = false;
    public bool AutoSaveLog { get; set; } = false;
    public bool DarkMode { get; set; } = false;
    public string ColorSchemeName { get; set; } = "";
    public bool AutoSwitchColorSchemeEnabled { get; set; } = false;
    public string ThemeStyleName { get; set; } = "";
    public bool ShowFolding { get; set; } = true;
    public bool ShowDebugInfo { get; set; } = false;
    public bool AutoSwitchLayoutEnabled { get; set; } = false;
    public bool IsIdleThreeColumnLayoutSelected { get; set; } = true;
    public bool IsIdleTwoColumnLayoutSelected { get; set; } = false;
    public bool IsRunningThreeColumnLayoutSelected { get; set; } = false;
    public bool IsRunningTwoColumnLayoutSelected { get; set; } = true;
    public bool IsRunningOneColumnLayoutSelected { get; set; } = false;
    public double EditorFontSize { get; set; } = 14;
    public bool HighResolutionTiming { get; set; } = false;
    public string WelcomeText { get; set; } = DefaultWelcomeText;

    /// <summary>界面语言（文化代码，如 zh_CN / en_US）。空值 = 默认 zh_CN。</summary>
    public string LanguageCode { get; set; } = "";

    /// <summary>工作树排序偏好。字符串值保持稳定，不依赖 Avalonia.Core 中的枚举序号。</summary>
    public string FileTreeSortMode { get; set; } = "name-asc";

    /// <summary>上次关闭时的窗口宽度（0 表示未记录，使用默认尺寸）。</summary>
    public double WindowWidth { get; set; }
    /// <summary>上次关闭时的窗口高度（0 表示未记录，使用默认尺寸）。</summary>
    public double WindowHeight { get; set; }
    /// <summary>上次关闭时窗口是否最大化。</summary>
    public bool WindowMaximized { get; set; }
    /// <summary>当前页面：0 文本编辑 / 1 标签编辑 / 2 用户配置 / 3 功能中心。</summary>
    public int SelectedEditorTab { get; set; }
    /// <summary>文件树列宽（0 表示使用默认布局宽度）。</summary>
    public double FileTreePaneWidth { get; set; }
    /// <summary>旧版右侧列宽（仅兼容旧配置读取；新布局使用 <see cref="MonitorPaneWidth"/>）。</summary>
    public double RightPaneWidth { get; set; }
    /// <summary>底部面板（监视器 + 输出）高度（0 表示默认高度）。</summary>
    public double BottomPanelHeight { get; set; }
    /// <summary>监视器 + 输出面板是否展开。</summary>
    public bool BottomPanelVisible { get; set; } = true;
    /// <summary>监视器 + 输出面板的停靠方向：bottom / right / left / top。</summary>
    public string PanelDock { get; set; } = "bottom";
    /// <summary>监视器列宽；侧边停靠时同时作为整个停靠面板的宽度（0 表示默认宽度）。</summary>
    public double MonitorPaneWidth { get; set; }
    /// <summary>侧边停靠时监视器行高（0 表示默认高度）。</summary>
    public double MonitorPaneHeight { get; set; }
    /// <summary>命令面板最近执行的命令键（最新在前，用于排序与快速再次执行）。</summary>
    public string[] RecentCommandKeys { get; set; } = [];

    /// <summary>用户自定义的快捷键覆盖（动作键 → 快捷键文本；空字符串表示禁用）。未出现的动作使用默认值。</summary>
    public Dictionary<string, string> ShortcutOverrides { get; set; } = new();
}