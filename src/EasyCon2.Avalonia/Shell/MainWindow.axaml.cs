using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit.Folding;
using EasyCon2.Avalonia.Controls;
using EasyCon2.Avalonia.Editor;
using EasyCon2.Avalonia.Editor.Lsp;
using EasyCon2.Avalonia.Services;
using System.ComponentModel;

namespace EasyCon2.Avalonia.Shell;

public partial class MainWindow : ChromelessWindow
{
    private readonly bool _initializeEditorServices;
    private readonly HashSet<ScriptEditorControl> _initializedEditors = [];
    private readonly Dictionary<ScriptEditorControl, FoldingManager> _foldingManagers = [];
    private LspClientService? _lspService;
    private CustomFoldingStrategy? _foldingStrategy;
    private double _lastNormalWindowWidth;
    private double _lastNormalWindowHeight;
    private IInputElement? _focusBeforeDeviceDrawer;
    private const double DefaultBottomPanelHeight = 240;
    private const double DefaultMonitorPaneWidth = 380;
    private const double DefaultMonitorPaneHeight = 320;
    private const double PanelSplitterThickness = 8;

    public MainWindow()
        : this(initializeEditorServices: true)
    {
    }

    internal MainWindow(bool initializeEditorServices)
    {
        _initializeEditorServices = initializeEditorServices;
        InitializeComponent();
        Closing += OnClosing;
        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (WindowState != WindowState.Maximized && e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            _lastNormalWindowWidth = e.NewSize.Width;
            _lastNormalWindowHeight = e.NewSize.Height;
        }
        UpdateDeviceDrawerHeight();
    }

    // 设备连接抽屉高度随窗口缩放，占当前窗口高度的 1/4，且不低于卡片内容所需高度。
    private void UpdateDeviceDrawerHeight()
    {
        Border? drawer = this.FindControl<Border>("DeviceDrawer");
        if (drawer == null)
            return;
        double windowHeight = Bounds.Height > 0 ? Bounds.Height : Height;
        if (windowHeight > 0)
            drawer.Height = Math.Max(windowHeight / 4, 260);
    }

    private void OnLoaded(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Application.Current != null)
            Application.Current.ActualThemeVariantChanged += OnApplicationActualThemeVariantChanged;

        ThemeManager.Instance.DarkModeChanged += OnDarkModeChanged;
        ApplyEditorTheme(ThemeManager.Instance.IsDarkMode);
        UpdateSystemColorScheme();

        if (DataContext is MainWindowViewModel vm)
        {
            if (vm.WindowWidth > 0 && vm.WindowHeight > 0)
            {
                Width = Math.Max(vm.WindowWidth, MinWidth);
                Height = Math.Max(vm.WindowHeight, MinHeight);
            }
            if (vm.WindowMaximized)
                WindowState = WindowState.Maximized;

            Grid? fileTreeGrid = this.FindControl<Grid>("FileTreeLayoutGrid");
            if (fileTreeGrid != null && vm.FileTreePaneWidth > 0)
                fileTreeGrid.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(vm.FileTreePaneWidth, 160, 360));
            ApplyPanelLayout(vm);
            UpdateDeviceDrawerHeight();

            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.EmbeddedEditorInitializeRequested += OnEmbeddedEditorInitializeRequested;
            vm.FoldingVisibilityChanged += OnFoldingVisibilityChanged;
            vm.ShortcutBindingsChanged -= ApplyShortcutBindings;
            vm.ShortcutBindingsChanged += ApplyShortcutBindings;
            vm.DiagnosticStatusCopyRequested -= OnDiagnosticStatusCopyRequested;
            vm.DiagnosticStatusCopyRequested += OnDiagnosticStatusCopyRequested;
            vm.CloseConfirmed -= OnCloseConfirmed;
            vm.CloseConfirmed += OnCloseConfirmed;
            ApplyShortcutBindings();
        }

        // 测试可保留真实窗口/编辑控件和快捷键路由，同时跳过外部 LSP 进程。
        if (_initializeEditorServices)
        {
            EnsureEditorInitialized();
            if (_lspService != null && !_lspService.IsConnected)
                _ = _lspService.InitializeAsync(string.Empty);
        }
    }

    private void OnDarkModeChanged(bool isDarkMode)
    {
        ApplyEditorTheme(isDarkMode);
    }

    /// <summary>按 VM 当前有效快捷键重建窗口 KeyBindings（支持运行时自定义）。</summary>
    private void ApplyShortcutBindings()
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        KeyBindings.Clear();
        foreach (ShortcutBinding binding in vm.ShortcutBindings)
        {
            KeyGesture gesture;
            try
            {
                gesture = KeyGesture.Parse(binding.Gesture);
            }
            catch (Exception)
            {
                continue;
            }

            KeyBindings.Add(new KeyBinding
            {
                Gesture = gesture,
                Command = binding.Command,
                CommandParameter = binding.Parameter,
            });
        }
    }

    private async void OnDiagnosticStatusCopyRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                DataTransfer transfer = new();
                transfer.Add(DataTransferItem.CreateText(text));
                await clipboard.SetDataAsync(transfer);
            }
        }
        catch (Exception)
        {
            // 剪贴板不可用（无桌面会话/被占用）时静默忽略，不阻塞主窗口。
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (e.PropertyName is nameof(MainWindowViewModel.IsBottomPanelVisible) or nameof(MainWindowViewModel.PanelDock))
        {
            ApplyPanelLayout(vm);
            return;
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsCloseConfirmOpen))
        {
            if (!vm.IsCloseConfirmOpen)
                Dispatcher.UIThread.Post(RestoreFocusAfterCloseConfirm, DispatcherPriority.Input);
            return;
        }

        if (e.PropertyName != nameof(MainWindowViewModel.IsDevicePanelOpen))
            return;

        if (vm.IsDevicePanelOpen)
        {
            _focusBeforeDeviceDrawer = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            Dispatcher.UIThread.Post(FocusDeviceDrawer, DispatcherPriority.Input);
        }
        else
        {
            Dispatcher.UIThread.Post(RestoreFocusAfterDeviceDrawer, DispatcherPriority.Input);
        }
    }

    /// <summary>
    /// 按停靠方向排列工作区与监视器/输出面板：
    /// 上/下面板横向分栏（视频左、输出右），左/右面板纵向排列（视频上、输出下）。
    /// 面板收起时把对应行/列归零，让编辑器占满工作区。
    /// </summary>
    private void ApplyPanelLayout(MainWindowViewModel vm)
    {
        Grid? contentGrid = this.FindControl<Grid>("ContentLayoutGrid");
        Grid? workspace = this.FindControl<Grid>("FileTreeLayoutGrid");
        Grid? panel = this.FindControl<Grid>("BottomPanel");
        GridSplitter? outerSplitter = this.FindControl<GridSplitter>("BottomPanelSplitter");
        Border? monitorCard = this.FindControl<Border>("MonitorCard");
        GridSplitter? innerSplitter = this.FindControl<GridSplitter>("BottomPanelColumnSplitter");
        Border? outputCard = this.FindControl<Border>("OutputCard");
        if (contentGrid == null || workspace == null || panel == null || outerSplitter == null
            || monitorCard == null || innerSplitter == null || outputCard == null)
            return;

        string dock = MainWindowViewModel.NormalizePanelDock(vm.PanelDock);
        bool visible = vm.IsBottomPanelVisible;
        double windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        double windowHeight = Bounds.Height > 0 ? Bounds.Height : Height;
        double maxHeight = windowHeight > 0 ? Math.Min(480, Math.Max(160, windowHeight - 360)) : 480;
        double maxWidth = windowWidth > 0 ? Math.Min(480, Math.Max(280, windowWidth - 520)) : 480;
        double panelHeight = visible
            ? Math.Clamp(vm.BottomPanelHeight > 0 ? vm.BottomPanelHeight : DefaultBottomPanelHeight, 160, maxHeight)
            : 0;
        double monitorHeight = Math.Clamp(vm.MonitorPaneHeight > 0 ? vm.MonitorPaneHeight : DefaultMonitorPaneHeight, 160, maxHeight);
        double monitorWidth = Math.Clamp(vm.MonitorPaneWidth > 0 ? vm.MonitorPaneWidth : DefaultMonitorPaneWidth, 280, maxWidth);
        double panelWidth = visible ? monitorWidth : 0;

        if (dock is "left" or "right")
        {
            contentGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            contentGrid.RowDefinitions[1].Height = new GridLength(0);
            contentGrid.RowDefinitions[2].Height = new GridLength(0);
            if (dock == "right")
            {
                contentGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                contentGrid.ColumnDefinitions[1].Width = new GridLength(visible ? PanelSplitterThickness : 0);
                contentGrid.ColumnDefinitions[2].Width = new GridLength(panelWidth);
                SetGridSlot(workspace, 0, 0, 1, 1);
                SetGridSlot(outerSplitter, 0, 1, 1, 1);
                SetGridSlot(panel, 0, 2, 1, 1);
            }
            else
            {
                contentGrid.ColumnDefinitions[0].Width = new GridLength(panelWidth);
                contentGrid.ColumnDefinitions[1].Width = new GridLength(visible ? PanelSplitterThickness : 0);
                contentGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
                SetGridSlot(panel, 0, 0, 1, 1);
                SetGridSlot(outerSplitter, 0, 1, 1, 1);
                SetGridSlot(workspace, 0, 2, 1, 1);
            }

            outerSplitter.Width = PanelSplitterThickness;
            outerSplitter.Height = double.NaN;
            outerSplitter.ResizeDirection = GridResizeDirection.Columns;

            panel.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            panel.ColumnDefinitions[1].Width = new GridLength(0);
            panel.ColumnDefinitions[2].Width = new GridLength(0);
            panel.RowDefinitions[0].Height = new GridLength(monitorHeight);
            panel.RowDefinitions[1].Height = new GridLength(PanelSplitterThickness);
            panel.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            SetGridSlot(monitorCard, 0, 0, 1, 1);
            SetGridSlot(innerSplitter, 1, 0, 1, 1);
            SetGridSlot(outputCard, 2, 0, 1, 1);
            innerSplitter.Width = double.NaN;
            innerSplitter.Height = PanelSplitterThickness;
            innerSplitter.ResizeDirection = GridResizeDirection.Rows;
            return;
        }

        contentGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        contentGrid.ColumnDefinitions[1].Width = new GridLength(0);
        contentGrid.ColumnDefinitions[2].Width = new GridLength(0);
        if (dock == "top")
        {
            contentGrid.RowDefinitions[0].Height = new GridLength(panelHeight);
            contentGrid.RowDefinitions[1].Height = new GridLength(visible ? PanelSplitterThickness : 0);
            contentGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            SetGridSlot(panel, 0, 0, 1, 3);
            SetGridSlot(outerSplitter, 1, 0, 1, 3);
            SetGridSlot(workspace, 2, 0, 1, 3);
        }
        else
        {
            contentGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            contentGrid.RowDefinitions[1].Height = new GridLength(visible ? PanelSplitterThickness : 0);
            contentGrid.RowDefinitions[2].Height = new GridLength(panelHeight);
            SetGridSlot(workspace, 0, 0, 1, 3);
            SetGridSlot(outerSplitter, 1, 0, 1, 3);
            SetGridSlot(panel, 2, 0, 1, 3);
        }

        outerSplitter.Width = double.NaN;
        outerSplitter.Height = PanelSplitterThickness;
        outerSplitter.ResizeDirection = GridResizeDirection.Rows;

        panel.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        panel.RowDefinitions[1].Height = new GridLength(0);
        panel.RowDefinitions[2].Height = new GridLength(0);
        panel.ColumnDefinitions[0].Width = new GridLength(monitorWidth);
        panel.ColumnDefinitions[1].Width = new GridLength(PanelSplitterThickness);
        panel.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        SetGridSlot(monitorCard, 0, 0, 1, 1);
        SetGridSlot(innerSplitter, 0, 1, 1, 1);
        SetGridSlot(outputCard, 0, 2, 1, 1);
        innerSplitter.Width = PanelSplitterThickness;
        innerSplitter.Height = double.NaN;
        innerSplitter.ResizeDirection = GridResizeDirection.Columns;
    }

    private static void SetGridSlot(Control control, int row, int column, int rowSpan, int columnSpan)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetRowSpan(control, rowSpan);
        Grid.SetColumnSpan(control, columnSpan);
    }

    private void FocusDeviceDrawer()
    {
        if (DataContext is not MainWindowViewModel { IsDevicePanelOpen: true })
            return;

        this.FindControl<Border>("DeviceDrawer")?.Focus();
    }

    private void RestoreFocusAfterDeviceDrawer()
    {
        IInputElement? previous = _focusBeforeDeviceDrawer;
        _focusBeforeDeviceDrawer = null;
        if (previous is InputElement { Focusable: true, IsEffectivelyVisible: true } element && element.Focus())
            return;

        if (DataContext is MainWindowViewModel vm && vm.IsDevicePanelOpen)
            return;

        FocusActiveScriptEditor();
    }

    /// <summary>取消关闭确认后把键盘焦点还给编辑器，避免主窗口看起来可点但无法输入。</summary>
    private void RestoreFocusAfterCloseConfirm()
    {
        if (!IsVisible)
            return;

        Activate();
        FocusActiveScriptEditor();
    }

    private void FocusActiveScriptEditor()
    {
        ScriptEditorControl? editor = GetActiveScriptEditor();
        if (editor == null)
            return;

        if (!editor.TextEditor.TextArea.Focus())
            editor.Focus();
    }

    /// <summary>Esc：优先取消未保存关闭确认，其次关闭命令面板，最后关闭设备连接抽屉。</summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
            return;

        if (vm.IsCloseConfirmOpen)
        {
            if (e.Key == Key.Escape)
            {
                vm.CancelCloseConfirmCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key != Key.Escape)
            return;

        if (vm.Palette.IsOpen)
        {
            vm.Palette.Close();
            e.Handled = true;
        }
        else if (vm.IsConfigModalOpen)
        {
            vm.CloseConfigModalCommand.Execute(null);
            e.Handled = true;
        }
        else if (vm.IsDevicePanelOpen)
        {
            vm.ToggleDevicePanelCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDeviceDrawerScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsDevicePanelOpen: true } vm)
            vm.ToggleDevicePanelCommand.Execute(null);
        e.Handled = true;
    }

    private void OnApplicationActualThemeVariantChanged(object? sender, EventArgs e)
    {
        UpdateSystemColorScheme();
    }

    private void UpdateSystemColorScheme()
    {
        if (DataContext is MainWindowViewModel vm)
            vm.UpdateSystemColorScheme(Application.Current?.ActualThemeVariant == ThemeVariant.Dark);
    }

    private void ApplyEditorTheme(bool isDarkMode)
    {
        Classes.Set("dark", isDarkMode);

        foreach (var editor in GetScriptEditors())
            editor.IsDarkTheme = isDarkMode;
    }

    private void OnEmbeddedEditorInitializeRequested(string filePath)
    {
        LoadFileInEditor(filePath);
    }

    /// <summary>
    /// 一次性初始化编辑器基础设施（LSP、折叠、语法高亮）。
    /// 仅在首次调用时执行，后续调用跳过。
    /// </summary>
    private void EnsureEditorInitialized()
    {
        EcsHighlightingLoader.RegisterAll();

        _lspService ??= new LspClientService();
        _foldingStrategy ??= new CustomFoldingStrategy();

        foreach (var editor in GetScriptEditors())
            EnsureEditorInitialized(editor);
    }

    private void EnsureEditorInitialized(ScriptEditorControl editor)
    {
        if (!_initializedEditors.Add(editor))
            return;

        editor.SyntaxHighlighting = EcsHighlightingLoader.GetByName("ECScript");
        editor.AttachLsp(_lspService!);

        var foldingManager = FoldingManager.Install(editor.TextArea);
        _foldingManagers[editor] = foldingManager;
        editor.EditorTextChanged += (_, _) =>
        {
            // 检查ViewModel的ShowFolding属性
            if (DataContext is MainWindowViewModel vm && vm.ShowFolding)
                _foldingStrategy?.UpdateFoldings(foldingManager, editor.TextDocument);
        };
    }

    private static readonly HashSet<string> LspSupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ecs", ".txt"
    };

    /// <summary>
    /// 在编辑器中加载指定文件。首次调用会初始化 LSP 和折叠管理器。
    /// 切换文件时先关闭旧 LSP 文档再加载新文件。
    /// LSP 仅对 ecs/txt 文件初始化。
    /// </summary>
    private void LoadFileInEditor(string filePath)
    {
        EnsureEditorInitialized();

        var editors = GetScriptEditors().ToArray();
        if (editors.Length == 0) return;

        var ext = Path.GetExtension(filePath);

        // 仅对 ecs/txt 文件初始化 LSP 连接
        if (_lspService != null && !_lspService.IsConnected && LspSupportedExtensions.Contains(ext))
        {
            _ = _lspService.InitializeAsync(filePath);
        }

        foreach (var editor in editors)
        {
            // 关闭旧 LSP 文档，防止文档叠加
            editor.Clear();

            if (File.Exists(filePath))
                editor.Load(filePath);
        }
    }

    private bool _closeConfirmed;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // 有未保存修改时先打开应用内确认浮层：本次关闭被取消，确认放弃后置位重入关闭
        if (!_closeConfirmed && DataContext is MainWindowViewModel { IsScriptModified: true } vmPending)
        {
            e.Cancel = true;
            vmPending.RequestCloseConfirm();
            return;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            bool maximized = WindowState == WindowState.Maximized;
            double width = maximized && vm.WindowWidth > 0 ? vm.WindowWidth : _lastNormalWindowWidth;
            double height = maximized && vm.WindowHeight > 0 ? vm.WindowHeight : _lastNormalWindowHeight;
            if (width <= 0)
                width = Bounds.Width;
            if (height <= 0)
                height = Bounds.Height;
            double fileTreeWidth = this.FindControl<Grid>("FileTreeLayoutGrid")?.ColumnDefinitions[0].ActualWidth ?? 0;
            double bottomPanelHeight = vm.BottomPanelHeight;
            double monitorPaneWidth = vm.MonitorPaneWidth;
            double monitorPaneHeight = vm.MonitorPaneHeight;
            Grid? contentGrid = this.FindControl<Grid>("ContentLayoutGrid");
            Grid? panel = this.FindControl<Grid>("BottomPanel");
            if (vm.IsBottomPanelVisible && contentGrid != null && panel != null)
            {
                string dock = MainWindowViewModel.NormalizePanelDock(vm.PanelDock);
                if (dock is "top" or "bottom")
                {
                    int panelRow = dock == "top" ? 0 : 2;
                    if (contentGrid.RowDefinitions[panelRow].ActualHeight > 1)
                        bottomPanelHeight = contentGrid.RowDefinitions[panelRow].ActualHeight;
                    if (panel.ColumnDefinitions[0].ActualWidth > 1)
                        monitorPaneWidth = panel.ColumnDefinitions[0].ActualWidth;
                }
                else
                {
                    int panelColumn = dock == "left" ? 0 : 2;
                    if (contentGrid.ColumnDefinitions[panelColumn].ActualWidth > 1)
                        monitorPaneWidth = contentGrid.ColumnDefinitions[panelColumn].ActualWidth;
                    if (panel.RowDefinitions[0].ActualHeight > 1)
                        monitorPaneHeight = panel.RowDefinitions[0].ActualHeight;
                }
            }
            vm.SaveWindowBounds(width, height, maximized, fileTreeWidth, bottomPanelHeight, monitorPaneWidth, monitorPaneHeight);
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.EmbeddedEditorInitializeRequested -= OnEmbeddedEditorInitializeRequested;
            vm.FoldingVisibilityChanged -= OnFoldingVisibilityChanged;
            vm.ShortcutBindingsChanged -= ApplyShortcutBindings;
            vm.DiagnosticStatusCopyRequested -= OnDiagnosticStatusCopyRequested;
            vm.CloseConfirmed -= OnCloseConfirmed;
            vm.OnMainWindowClosing();
        }

        ThemeManager.Instance.DarkModeChanged -= OnDarkModeChanged;
        if (Application.Current != null)
            Application.Current.ActualThemeVariantChanged -= OnApplicationActualThemeVariantChanged;

        // 清理编辑器资源
        foreach (var editor in GetScriptEditors())
            editor.Cleanup();
        if (_lspService != null)
            _ = _lspService.DisposeAsync();
    }

    private void OnCloseConfirmed()
    {
        _closeConfirmed = true;
        Close();
    }

    private void MonitorArea_DoubleTapped(object? sender, TappedEventArgs e)
    {
        // 双击小窗 → 全屏遮罩（1080p）；全屏中再双击 → 恢复停靠小窗（720p）
        if (DataContext is MainWindowViewModel vm)
            vm.IsMonitorFullScreen = !vm.IsMonitorFullScreen;
    }

    private void MonitorFullScreenOverlay_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.IsMonitorFullScreen = false;
    }

    private void MonitorFullScreenOverlay_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 画面区域按住拖动也可移动整个主窗口（标题栏未被遮罩覆盖，其原生拖拽同样可用）。
        // 复用标题栏的 BeginMoveWindow：仅单击启动拖动，双击交给 DoubleTapped 退出全屏。
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveWindow(sender, e);
    }

    private void OnFoldingVisibilityChanged(bool showFolding)
    {
        if (showFolding)
        {
            foreach (var (editor, foldingManager) in _foldingManagers)
            {
                _foldingStrategy?.UpdateFoldings(foldingManager, editor.TextDocument);
            }
        }
        else
        {
            foreach (var foldingManager in _foldingManagers.Values)
                foldingManager.Clear();
        }
    }

    private IEnumerable<ScriptEditorControl> GetScriptEditors()
    {
        var editor = this.FindControl<ScriptEditorControl>("ScriptEditor");
        if (editor != null)
            yield return editor;
    }

    private ScriptEditorControl? GetActiveScriptEditor()
    {
        return GetScriptEditors().FirstOrDefault(editor => editor.IsEffectivelyVisible)
            ?? GetScriptEditors().FirstOrDefault();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty)
        {
            WindowFrameService.UpdateWindowStatePadding(this);
            CaptionButtonsControl?.UpdateState(WindowState);
        }
    }

}
