using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Config;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Editor;
using EasyCon2.Avalonia.FileTree;
using EasyCon2.Avalonia.KeyMapping;
using EasyCon2.Avalonia.Models;
using EasyCon2.Avalonia.Services;
using EasyCon2.Avalonia.Shell;
using EasyDevice;
using EasyScript;

namespace EasyCon2.Avalonia.UiTests;

[TestFixture]
public partial class MainWindowSaveTests
{
    private static bool _stylesInitialized;
    private string _tempRoot = "";

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        if (Application.Current == null)
            TestAppBuilder.BuildAvaloniaApp().SetupWithoutStarting();

        if (_stylesInitialized)
            return;

        if (!Application.Current!.Styles.OfType<FluentTheme>().Any())
            Application.Current.Styles.Add(new FluentTheme());
        AddStyleIfMissing("avares://EasyCon2.Avalonia/Resources/Styles/EasyConWorkbenchTheme.axaml");
        AddStyleIfMissing("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml");
        _stylesInitialized = true;
    }

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "easycon-save-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [TestCase("classic", "ScriptEditor")]
    [TestCase("card", "ScriptEditor")]
    [Explicit("真实主窗口键盘路由用例需单独运行，避免共享 Headless Dispatcher 的测试线程交叉")]
    [Category("Manual")]
    public void CtrlS_SavesLatestEditorTextFromTheFocusedEditor(string themeStyle, string editorName)
    {
        string scriptPath = Path.Combine(_tempRoot, "focused-script.ecs");
        TestServices services = new() { SavePath = scriptPath };
        MainWindowViewModel vm = CreateViewModel(services, new ConfigState { ThemeStyleName = themeStyle });
        MainWindow? window = null;

        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm };
            window.Show();
            WaitUntil(() => window.IsVisible && window.FindControl<ScriptEditorControl>(editorName)?.IsEffectivelyVisible == true,
                TimeSpan.FromSeconds(5), "真实主窗口编辑器没有显示");
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            ScriptEditorControl editor = window.FindControl<ScriptEditorControl>(editorName)!;
            editor.TextEditor.CaretOffset = editor.TextEditor.Document.TextLength;
            editor.TextEditor.TextArea.Focus();
            WaitUntil(() => editor.TextEditor.TextArea.IsFocused,
                TimeSpan.FromSeconds(3),
                $"编辑器文本区没有获得焦点（窗口激活={window.IsActive}，文本区可见={editor.TextEditor.TextArea.IsEffectivelyVisible}）");

            window.KeyTextInput("before-latest");
            const string expectedText = "before-latest";
            WaitUntil(() => vm.EditorText == expectedText, TimeSpan.FromSeconds(3), "输入没有同步到当前编辑文档");

            window.KeyPressQwerty(PhysicalKey.ControlLeft, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.S, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.ControlLeft, RawInputModifiers.None);

            WaitUntil(() => !vm.IsScriptModified && File.ReadAllText(scriptPath) == expectedText,
                TimeSpan.FromSeconds(5), "空白编辑区直接输入后，Ctrl+S 没有保存最新文本");

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(scriptPath), Is.EqualTo(expectedText));
                Assert.That(vm.IsScriptModified, Is.False);
                Assert.That(services.SaveDialogCalls, Is.EqualTo(1), "无路径文档首次 Ctrl+S 应打开一次保存对话框");
                Assert.That(services.Messages.Count(message => message.StartsWith("已保存脚本:", StringComparison.Ordinal)), Is.EqualTo(1),
                    "一次 Ctrl+S 只能进入一次保存流程");
            });

            string saveAsPath = Path.Combine(_tempRoot, "focused-script-copy.ecs");
            services.SavePath = saveAsPath;
            editor.TextEditor.CaretOffset = editor.TextEditor.Document.TextLength;
            window.KeyTextInput("-copy");
            const string expectedCopyText = "before-latest-copy";
            WaitUntil(() => vm.EditorText == expectedCopyText, TimeSpan.FromSeconds(3), "另存为前的输入没有同步到编辑文档");

            RawInputModifiers controlShift = RawInputModifiers.Control | RawInputModifiers.Shift;
            window.KeyPressQwerty(PhysicalKey.ControlLeft, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.S, controlShift);
            window.KeyReleaseQwerty(PhysicalKey.S, controlShift);
            window.KeyReleaseQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Control);
            window.KeyReleaseQwerty(PhysicalKey.ControlLeft, RawInputModifiers.None);

            WaitUntil(() => !vm.IsScriptModified && File.Exists(saveAsPath),
                TimeSpan.FromSeconds(5), "Ctrl+Shift+S 没有保存到另存为目标");
            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(saveAsPath), Is.EqualTo(expectedCopyText));
                Assert.That(File.ReadAllText(scriptPath), Is.EqualTo(expectedText), "另存为不能覆盖原路径");
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(saveAsPath));
                Assert.That(services.Messages.Count(message => message.StartsWith("已保存脚本:", StringComparison.Ordinal)), Is.EqualTo(2));
            });
        }
        finally
        {
            vm.IsScriptModified = false;
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task ModifiedEditorWithoutPath_CanSaveDirectInputAndAfterPathIsCleared()
    {
        string firstPath = Path.Combine(_tempRoot, "direct-input.ecs");
        string secondPath = Path.Combine(_tempRoot, "after-close.ecs");
        TestServices services = new() { SavePath = firstPath };
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            Assert.That(vm.SaveScriptCommand.CanExecute(null), Is.False,
                "没有路径且未编辑的空白区不应启动保存");

            vm.EditorText = "typed before creating a document";
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsScriptModified, Is.True);
                Assert.That(vm.SaveScriptCommand.CanExecute(null), Is.True);
                Assert.That(vm.SaveScriptAsCommand.CanExecute(null), Is.True);
            });

            Task firstSave = vm.SaveScriptCommand.ExecuteAsync(null);
            WaitUntil(() => firstSave.IsCompleted, TimeSpan.FromSeconds(5), "直接输入后的首次保存没有结束");
            await firstSave.ConfigureAwait(false);
            WaitUntil(() => vm.FileTreeVM.HasLoadedDirectory, TimeSpan.FromSeconds(5), "首次保存后没有加载目标目录");

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(firstPath), Is.EqualTo("typed before creating a document"));
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(firstPath));
                Assert.That(vm.GetCurrentProjectDirectory(), Is.EqualTo(_tempRoot));
                Assert.That(services.SaveDialogCalls, Is.EqualTo(1));
            });

            // Simulate the editor returning to a no-path state after its prior document closes.
            vm.CurrentScriptPath = string.Empty;
            vm.EditorText = "typed after clearing the previous document path";
            services.SavePath = secondPath;

            Assert.That(vm.SaveScriptCommand.CanExecute(null), Is.True,
                "关闭文档后直接输入的内容也应可保存");
            Task secondSave = vm.SaveScriptCommand.ExecuteAsync(null);
            WaitUntil(() => secondSave.IsCompleted, TimeSpan.FromSeconds(5), "关闭文档后输入内容的保存没有结束");
            await secondSave.ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(secondPath), Is.EqualTo("typed after clearing the previous document path"));
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(secondPath));
                Assert.That(vm.IsScriptModified, Is.False);
                Assert.That(services.SaveDialogCalls, Is.EqualTo(2));
            });
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task SaveAsCancelAndWriteFailure_PreservePathDirtyStateAndProjectRoot()
    {
        string projectPath = Path.Combine(_tempRoot, "project");
        Directory.CreateDirectory(projectPath);
        string scriptPath = Path.Combine(projectPath, "main.ecs");
        File.WriteAllText(scriptPath, "original");
        string invalidTarget = Path.Combine(_tempRoot, "is-a-directory");
        Directory.CreateDirectory(invalidTarget);

        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            vm.OpenProjectFromDirectory(projectPath);
            WaitUntil(() => vm.FileTreeVM.HasLoadedDirectory, TimeSpan.FromSeconds(5), "项目树加载超时");
            vm.CurrentScriptPath = scriptPath;
            vm.EditorText = "unsaved edit";

            services.SavePath = null;
            await vm.SaveScriptAsCommand.ExecuteAsync(null).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(scriptPath));
                Assert.That(vm.IsScriptModified, Is.True);
                Assert.That(vm.GetCurrentProjectDirectory(), Is.EqualTo(projectPath));
                Assert.That(vm.FileTreeVM.RootItems.Single().FullPath, Is.EqualTo(projectPath));
            });

            services.SavePath = invalidTarget;
            await vm.SaveScriptAsCommand.ExecuteAsync(null).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(scriptPath));
                Assert.That(vm.IsScriptModified, Is.True);
                Assert.That(vm.GetCurrentProjectDirectory(), Is.EqualTo(projectPath));
                Assert.That(vm.FileTreeVM.RootItems.Single().FullPath, Is.EqualTo(projectPath));
                Assert.That(services.Messages.Any(message => message.StartsWith("保存脚本失败(", StringComparison.Ordinal)), Is.True);
                Assert.That(services.Messages.Any(message => message.StartsWith("已保存脚本:", StringComparison.Ordinal)), Is.False);
            });
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task SaveAsOutsideProject_UpdatesDocumentPathAndKeepsOriginalProjectRoot()
    {
        string projectPath = Path.Combine(_tempRoot, "project");
        Directory.CreateDirectory(projectPath);
        string scriptPath = Path.Combine(projectPath, "main.ecs");
        File.WriteAllText(scriptPath, "original");
        string copyPath = Path.Combine(_tempRoot, "saved-copy.ecs");

        TestServices services = new() { SavePath = copyPath };
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            vm.OpenProjectFromDirectory(projectPath);
            WaitUntil(() => vm.FileTreeVM.HasLoadedDirectory, TimeSpan.FromSeconds(5), "项目树加载超时");
            vm.CurrentScriptPath = scriptPath;
            vm.EditorText = "saved copy";

            await vm.SaveScriptAsCommand.ExecuteAsync(null).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(copyPath), Is.EqualTo("saved copy"));
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(copyPath));
                Assert.That(vm.IsScriptModified, Is.False);
                Assert.That(vm.GetCurrentProjectDirectory(), Is.EqualTo(projectPath));
                Assert.That(vm.FileTreeVM.RootItems.Single().FullPath, Is.EqualTo(projectPath));
            });
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task FirstSaveOfUntitledDocument_UsesDialogAndLoadsParentAfterSuccess()
    {
        string savedPath = Path.Combine(_tempRoot, "first-save.ecs");
        TestServices services = new() { SavePath = savedPath };
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            vm.FileTreeVM.NewScriptCommand.Execute(null);
            vm.EditorText = "first document";
            Task saveTask = vm.SaveScriptCommand.ExecuteAsync(null);
            WaitUntil(() => saveTask.IsCompleted, TimeSpan.FromSeconds(5), "首次保存没有完成");
            await saveTask.ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(savedPath), Is.EqualTo("first document"));
                Assert.That(vm.CurrentScriptPath, Is.EqualTo(savedPath));
                Assert.That(vm.IsScriptModified, Is.False);
                Assert.That(services.SaveDialogCalls, Is.EqualTo(1));
                Assert.That(vm.GetCurrentProjectDirectory(), Is.EqualTo(_tempRoot));
                Assert.That(vm.FileTreeVM.RootItems.Single().FullPath, Is.EqualTo(_tempRoot));
            });
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task SaveAndSaveAsShareOneBusyGateWhileDialogIsOpen()
    {
        string scriptPath = Path.Combine(_tempRoot, "busy.ecs");
        File.WriteAllText(scriptPath, "before");
        TestServices services = new() { SaveDialogCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            vm.CurrentScriptPath = scriptPath;
            vm.EditorText = "unsaved";
            Task saveAsTask = vm.SaveScriptAsCommand.ExecuteAsync(null);

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsSavingScript, Is.True);
                Assert.That(vm.SaveScriptCommand.CanExecute(null), Is.False);
                Assert.That(vm.SaveScriptAsCommand.CanExecute(null), Is.False);
                Assert.That(services.SaveDialogCalls, Is.EqualTo(1));
            });

            services.SaveDialogCompletion!.SetResult(null);
            WaitUntil(() => saveAsTask.IsCompleted, TimeSpan.FromSeconds(5), "对话框关闭后保存流程没有结束");
            await saveAsTask.ConfigureAwait(false);
            Assert.That(vm.IsSavingScript, Is.False);
            Assert.That(vm.IsScriptModified, Is.True);
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void SaveCommands_AreDisabledOutsideTheScriptEditorTab()
    {
        string scriptPath = Path.Combine(_tempRoot, "main.ecs");
        File.WriteAllText(scriptPath, "script");
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        try
        {
            vm.CurrentScriptPath = scriptPath;
            vm.EditorText = "changed";
            vm.SelectedEditorTab = 1;

            Assert.Multiple(() =>
            {
                Assert.That(vm.SaveScriptCommand.CanExecute(null), Is.False);
                Assert.That(vm.SaveScriptAsCommand.CanExecute(null), Is.False);
            });
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void DeviceDrawer_EscapeClosesOverlay()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            vm.ToggleDevicePanelCommand.Execute(null);
            Border? drawer = window.FindControl<Border>("DeviceDrawer");
            WaitUntil(() => drawer?.IsEffectivelyVisible == true, TimeSpan.FromSeconds(3), "设备连接抽屉没有展开");

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.IsDevicePanelOpen && drawer?.IsEffectivelyVisible == false,
                TimeSpan.FromSeconds(3), "Esc 没有关闭设备连接抽屉");
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void DeviceDrawer_StaysAnchoredBottomWhenPanelDockedLeft()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            vm.SelectPanelDockCommand.Execute("left");
            Dispatcher.UIThread.RunJobs();
            vm.ToggleDevicePanelCommand.Execute(null);
            Border? drawer = window.FindControl<Border>("DeviceDrawer");
            Border? scrim = window.FindControl<Border>("DeviceDrawerScrim");
            Grid? contentGrid = window.FindControl<Grid>("ContentLayoutGrid");
            WaitUntil(() => drawer?.IsEffectivelyVisible == true, TimeSpan.FromSeconds(3), "设备连接抽屉没有展开");
            window.UpdateLayout();

            Assert.That(contentGrid, Is.Not.Null);
            Assert.That(drawer, Is.Not.Null);
            Assert.That(scrim, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(drawer!.Bounds.Y, Is.GreaterThan(contentGrid!.Bounds.Height / 2), "左侧停靠时设备抽屉仍应贴在底部");
                Assert.That(drawer.Bounds.Y + drawer.Bounds.Height, Is.EqualTo(contentGrid.Bounds.Height).Within(2), "抽屉底缘应贴住工作区底缘");
                Assert.That(drawer.Bounds.Width, Is.EqualTo(contentGrid.Bounds.Width).Within(2), "抽屉应横跨工作区");
                Assert.That(scrim!.Bounds.X, Is.EqualTo(0).Within(1), "遮罩应覆盖工作区整行");
                Assert.That(scrim.Bounds.Width, Is.EqualTo(contentGrid.Bounds.Width).Within(2), "遮罩应覆盖工作区整列");
            });
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void CloseConfirm_CommandsRaiseOnlyOnConfirm()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        bool closed = false;
        try
        {
            int confirmed = 0;
            vm.CloseConfirmed += () => confirmed++;
            Assert.That(vm.IsCloseConfirmOpen, Is.False);

            vm.RequestCloseConfirm();
            Assert.That(vm.IsCloseConfirmOpen, Is.True);
            vm.CancelCloseConfirmCommand.Execute(null);
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsCloseConfirmOpen, Is.False);
                Assert.That(confirmed, Is.EqualTo(0));
            });

            vm.RequestCloseConfirm();
            vm.ConfirmCloseCommand.Execute(null);
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsCloseConfirmOpen, Is.False);
                Assert.That(confirmed, Is.EqualTo(1));
            });

            vm.OnMainWindowClosing();
            closed = true;
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void UnsavedCloseConfirm_UsesInlineOverlayAndCancelRestoresEditorInput()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        bool closed = false;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            ScriptEditorControl editor = window.FindControl<ScriptEditorControl>("ScriptEditor")!;
            editor.TextEditor.TextArea.Focus();
            Dispatcher.UIThread.RunJobs();
            string initialText = vm.EditorText;

            vm.IsScriptModified = true;
            window.Close();
            CloseConfirmDialogView? dialog = window.FindControl<CloseConfirmDialogView>("CloseConfirmDialog");
            Button? cancelButton = dialog?.FindControl<Button>("CancelButton");
            WaitUntil(() => vm.IsCloseConfirmOpen && dialog?.IsEffectivelyVisible == true,
                TimeSpan.FromSeconds(3), "未保存关闭确认浮层没有展开");

            Assert.Multiple(() =>
            {
                Assert.That(window.IsVisible, Is.True, "确认浮层展开时主窗口应保持打开");
                Assert.That(dialog, Is.Not.Null);
                Assert.That(cancelButton, Is.Not.Null);
                Assert.That(cancelButton!.Command, Is.SameAs(vm.CancelCloseConfirmCommand));
                Assert.That(dialog!.GetVisualDescendants().OfType<Button>()
                    .Any(button => ReferenceEquals(button.Command, vm.ConfirmCloseCommand)), Is.True);
            });

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.IsCloseConfirmOpen && dialog.IsEffectivelyVisible == false,
                TimeSpan.FromSeconds(3), "Esc 没有取消关闭确认浮层");
            WaitUntil(() => editor.TextEditor.TextArea.IsFocused,
                TimeSpan.FromSeconds(3), "取消关闭后编辑器没有恢复键盘焦点");

            string beforeTyping = vm.EditorText;
            window.KeyTextInput("x");
            WaitUntil(() => vm.EditorText.Length == beforeTyping.Length + 1 && vm.EditorText != beforeTyping,
                TimeSpan.FromSeconds(3), "取消关闭后编辑器无法继续输入");
            Assert.Multiple(() =>
            {
                Assert.That(vm.EditorText, Does.Contain("x"));
                Assert.That(vm.IsScriptModified, Is.True);
                Assert.That(window.IsVisible, Is.True);
            });

            window.Close();
            WaitUntil(() => vm.IsCloseConfirmOpen && dialog.IsEffectivelyVisible == true,
                TimeSpan.FromSeconds(3), "再次关闭时确认浮层没有展开");
            Button confirmButton = dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => ReferenceEquals(button.Command, vm.ConfirmCloseCommand));
            confirmButton.Command!.Execute(confirmButton.CommandParameter);
            WaitUntil(() => !window.IsVisible, TimeSpan.FromSeconds(3), "确认放弃后主窗口没有关闭");
            closed = true;

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsCloseConfirmOpen, Is.False);
                Assert.That(initialText, Is.Not.EqualTo(vm.EditorText));
            });
        }
        finally
        {
            if (!closed)
            {
                vm.IsScriptModified = false;
                window?.Close();
                vm.OnMainWindowClosing();
            }
        }
    }

    [Test]
    public void BottomPanel_TogglePersistsAndFallsBackToLegacyRightPaneWidth()
    {
        TestServices services = new();
        ConfigState config = new()
        {
            BottomPanelHeight = 300,
            BottomPanelVisible = false,
            MonitorPaneWidth = 0,
            MonitorPaneHeight = 260,
            PanelDock = "right",
            RightPaneWidth = 410,
        };
        MainWindowViewModel vm = CreateViewModel(services, config);
        bool closed = false;
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(vm.BottomPanelHeight, Is.EqualTo(300));
                Assert.That(vm.MonitorPaneWidth, Is.EqualTo(410));
                Assert.That(vm.MonitorPaneHeight, Is.EqualTo(260));
                Assert.That(vm.PanelDock, Is.EqualTo("right"));
                Assert.That(vm.IsPanelDockRight, Is.True);
                Assert.That(vm.IsBottomPanelVisible, Is.False);
            });

            vm.ToggleBottomPanelCommand.Execute(null);
            vm.SaveWindowBounds(1200, 800, false, 240, 280, 360, 340);
            vm.OnMainWindowClosing();
            closed = true;

            Assert.Multiple(() =>
            {
                Assert.That(config.BottomPanelVisible, Is.True);
                Assert.That(config.BottomPanelHeight, Is.EqualTo(280));
                Assert.That(config.MonitorPaneWidth, Is.EqualTo(360));
                Assert.That(config.MonitorPaneHeight, Is.EqualTo(340));
                Assert.That(config.PanelDock, Is.EqualTo("right"));
                Assert.That(config.RightPaneWidth, Is.EqualTo(360));
            });
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void BottomPanel_ToggleCollapsesAndRestoresRowHeightAndMonitorWidth()
    {
        TestServices services = new();
        ConfigState config = new() { BottomPanelHeight = 300, MonitorPaneWidth = 400 };
        MainWindowViewModel vm = CreateViewModel(services, config);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Grid contentGrid = window.FindControl<Grid>("ContentLayoutGrid")!;
            Grid bottomPanel = window.FindControl<Grid>("BottomPanel")!;
            GridSplitter splitter = window.FindControl<GridSplitter>("BottomPanelSplitter")!;
            Assert.Multiple(() =>
            {
                Assert.That(contentGrid.RowDefinitions[2].Height.Value, Is.EqualTo(300).Within(0.5));
                Assert.That(bottomPanel.ColumnDefinitions[0].Width.Value, Is.EqualTo(400).Within(0.5));
                Assert.That(splitter.IsEffectivelyVisible, Is.True);
            });

            vm.ToggleBottomPanelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsBottomPanelVisible, Is.False);
                Assert.That(contentGrid.RowDefinitions[2].Height.Value, Is.EqualTo(0));
                Assert.That(contentGrid.RowDefinitions[1].Height.Value, Is.EqualTo(0));
                Assert.That(splitter.IsEffectivelyVisible, Is.False);
                Assert.That(bottomPanel.IsEffectivelyVisible, Is.False);
            });

            vm.ToggleBottomPanelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsBottomPanelVisible, Is.True);
                Assert.That(contentGrid.RowDefinitions[2].Height.Value, Is.EqualTo(300).Within(0.5));
                Assert.That(splitter.IsEffectivelyVisible, Is.True);
            });
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void FeatureCenter_ShowsAllCardsInConfigModalWithSidebar()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            vm.OpenConfigCommand.Execute("feature");
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "ConfigSidebar" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "FeatureRemoteCard" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "FeatureFirmwareCompileCard" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "FeatureFirmwareCard" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "FeatureControllerCard" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<Border>().Any(border => border.Name == "FeatureDrawingCard" && border.IsEffectivelyVisible), Is.True);
                Assert.That(window.GetVisualDescendants().OfType<UserConfigPage>().Any(page => page.IsEffectivelyVisible), Is.False);
            });
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void ConfigModal_OpensAsOverlayAndSidebarSwitchesPages()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();

            Assert.That(vm.IsConfigModalOpen, Is.False);
            vm.OpenConfigCommand.Execute("user");
            Dispatcher.UIThread.RunJobs();

            ConfigModalView? modal = window.FindControl<ConfigModalView>("ConfigModal");
            UserConfigPage? userPage = window.GetVisualDescendants().OfType<UserConfigPage>().FirstOrDefault();
            FeatureCenterPage? featurePage = window.GetVisualDescendants().OfType<FeatureCenterPage>().FirstOrDefault();
            AboutPage? aboutPage = window.GetVisualDescendants().OfType<AboutPage>().FirstOrDefault();
            Border? sidebar = modal?.FindControl<Border>("ConfigSidebar");
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsConfigModalOpen, Is.True);
                Assert.That(modal, Is.Not.Null);
                Assert.That(modal!.IsEffectivelyVisible, Is.True);
                Assert.That(sidebar, Is.Not.Null);
                Assert.That(sidebar!.IsEffectivelyVisible, Is.True);
                Assert.That(userPage, Is.Not.Null);
                Assert.That(userPage!.IsEffectivelyVisible, Is.True);
                Assert.That(featurePage, Is.Not.Null);
                Assert.That(featurePage!.IsEffectivelyVisible, Is.False);
                Assert.That(aboutPage, Is.Not.Null);
                Assert.That(aboutPage!.IsEffectivelyVisible, Is.False);
            });

            vm.SelectConfigSectionCommand.Execute("feature");
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsFeatureCenterSectionSelected, Is.True);
                Assert.That(userPage.IsEffectivelyVisible, Is.False);
                Assert.That(featurePage.IsEffectivelyVisible, Is.True);
                Assert.That(aboutPage.IsEffectivelyVisible, Is.False);
            });

            vm.SelectConfigSectionCommand.Execute("about");
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(vm.IsAboutSectionSelected, Is.True);
                Assert.That(userPage.IsEffectivelyVisible, Is.False);
                Assert.That(featurePage.IsEffectivelyVisible, Is.False);
                Assert.That(aboutPage.IsEffectivelyVisible, Is.True);
            });

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            WaitUntil(() => !vm.IsConfigModalOpen && modal.IsEffectivelyVisible == false,
                TimeSpan.FromSeconds(3), "Esc 没有关闭配置模态框");
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void CommandSearchButton_SharesTitleBarRowAndIsCentered()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false)
            {
                DataContext = vm,
                Width = 1000,
                Height = 700,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Button commandSearch = window.FindControl<Button>("CommandSearchButton")!;
            CommandBarView commandBar = window.FindControl<CommandBarView>("CommandBar")!;
            Grid contentGrid = window.FindControl<Grid>("ContentLayoutGrid")!;
            Border titleBar = commandSearch.GetVisualAncestors().OfType<Border>().First();
            Point searchInTitle = commandSearch.TranslatePoint(new Point(0, 0), titleBar)!.Value;
            double titleBarBottom = titleBar.TranslatePoint(new Point(0, titleBar.Bounds.Height), window)!.Value.Y;
            double commandBarTop = commandBar.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            double contentTop = contentGrid.TranslatePoint(new Point(0, 0), window)!.Value.Y;

            Assert.Multiple(() =>
            {
                Assert.That(commandSearch.IsEffectivelyVisible, Is.True);
                Assert.That(searchInTitle.X + commandSearch.Bounds.Width / 2, Is.EqualTo(titleBar.Bounds.Width / 2).Within(1), "命令面板入口应在标题栏内水平居中");
                Assert.That(searchInTitle.Y, Is.GreaterThanOrEqualTo(0));
                Assert.That(searchInTitle.Y + commandSearch.Bounds.Height, Is.LessThanOrEqualTo(titleBar.Bounds.Height + 0.5), "命令面板入口应与版本号同处标题栏一行");
                Assert.That(commandBar.IsEffectivelyVisible, Is.True);
                Assert.That(commandBarTop, Is.GreaterThanOrEqualTo(titleBarBottom - 0.5), "菜单与运行控件仍保留在标题栏下方的命令栏");
                Assert.That(contentTop, Is.GreaterThanOrEqualTo(commandBarTop + commandBar.Bounds.Height - 0.5));
                Assert.That(commandBar.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "CommandSearchButton"), Is.False);
            });
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void CommandPalette_ResolvesDynamicArgumentsForThemeColorAndTools()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        bool closed = false;
        try
        {
            vm.OpenCommandPaletteCommand.Execute(null);
            vm.Palette.Query = "配色 深色";
            Assert.That(vm.Palette.FilteredCommands, Has.Count.GreaterThanOrEqualTo(1));
            CommandPaletteItem? colorItem = vm.Palette.FilteredCommands.FirstOrDefault(item => item.Key == "color-scheme");
            Assert.That(colorItem, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(colorItem!.Parameter, Is.EqualTo("深色"));
                Assert.That(colorItem.NeedsArgument, Is.False);
            });

            vm.Palette.Query = "风格 卡片";
            CommandPaletteItem? styleItem = vm.Palette.FilteredCommands.FirstOrDefault(item => item.Key == "theme-style");
            Assert.That(styleItem, Is.Not.Null);
            Assert.That(styleItem!.Parameter, Is.EqualTo("卡片"));

            vm.Palette.Query = "工具 喷射战士";
            CommandPaletteItem? toolItem = vm.Palette.FilteredCommands.FirstOrDefault(item => item.Key == "open-tool");
            Assert.That(toolItem, Is.Not.Null);
            Assert.That(toolItem!.Parameter, Is.EqualTo("drawing"));

            vm.Palette.Query = "配色 荧光";
            Assert.That(vm.Palette.FilteredCommands, Is.Empty);

            vm.Palette.Close();
            vm.OnMainWindowClosing();
            closed = true;
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void ShortcutSettings_LoadCustomOverridesRebuildBindingsAndPersistChanges()
    {
        TestServices services = new();
        ConfigState config = new()
        {
            ShortcutOverrides = new Dictionary<string, string>
            {
                ["save"] = "ctrl+alt+s",
                ["run"] = string.Empty,
                ["palette"] = "not-a-gesture",
            },
        };
        MainWindowViewModel vm = CreateViewModel(services, config);
        bool closed = false;
        try
        {
            ShortcutSettingViewModel save = vm.ShortcutSettings.Single(setting => setting.ActionKey == "save");
            ShortcutSettingViewModel run = vm.ShortcutSettings.Single(setting => setting.ActionKey == "run");
            ShortcutSettingViewModel palette = vm.ShortcutSettings.Single(setting => setting.ActionKey == "palette");
            Assert.Multiple(() =>
            {
                Assert.That(save.NormalizedGesture, Is.EqualTo("Ctrl+Alt+S"));
                Assert.That(run.NormalizedGesture, Is.Empty);
                Assert.That(palette.NormalizedGesture, Is.EqualTo("Ctrl+K"));
                Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "Ctrl+Alt+S" && ReferenceEquals(binding.Command, vm.SaveScriptCommand)), Is.True);
                Assert.That(vm.ShortcutBindings.Any(binding => ReferenceEquals(binding.Command, vm.RunScriptCommand)), Is.False);
            });

            int bindingChanges = 0;
            vm.ShortcutBindingsChanged += () => bindingChanges++;
            save.Gesture = "Ctrl+Ctrl+S";
            Assert.Multiple(() =>
            {
                Assert.That(save.IsValid, Is.False);
                Assert.That(bindingChanges, Is.EqualTo(0));
                Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "Ctrl+Alt+S" && ReferenceEquals(binding.Command, vm.SaveScriptCommand)), Is.True);
            });

            save.Gesture = "shift+ctrl+s";
            Assert.Multiple(() =>
            {
                Assert.That(save.IsValid, Is.True);
                Assert.That(save.NormalizedGesture, Is.EqualTo("Ctrl+Shift+S"));
                Assert.That(bindingChanges, Is.EqualTo(1));
                Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "Ctrl+Shift+S" && ReferenceEquals(binding.Command, vm.SaveScriptCommand)), Is.True);
            });

            run.Gesture = "Alt+F5";
            Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "Alt+F5" && ReferenceEquals(binding.Command, vm.RunScriptCommand)), Is.True);
            vm.OpenCommandPaletteCommand.Execute(null);
            CommandPaletteItem? runPaletteItem = vm.Palette.FilteredCommands.SingleOrDefault(item => item.Key == "run-script");
            Assert.That(runPaletteItem, Is.Not.Null);
            Assert.That(runPaletteItem!.Shortcut, Is.EqualTo("Alt+F5"));
            vm.Palette.Close();

            vm.OnMainWindowClosing();
            closed = true;
            Assert.Multiple(() =>
            {
                Assert.That(config.ShortcutOverrides["save"], Is.EqualTo("Ctrl+Shift+S"));
                Assert.That(config.ShortcutOverrides["run"], Is.EqualTo("Alt+F5"));
                Assert.That(config.ShortcutOverrides.ContainsKey("palette"), Is.False);
            });
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void ResetShortcuts_RestoresDefaultsAndClearsOverrides()
    {
        TestServices services = new();
        ConfigState config = new()
        {
            ShortcutOverrides = new Dictionary<string, string> { ["save"] = "Ctrl+Alt+S", ["run"] = string.Empty },
        };
        MainWindowViewModel vm = CreateViewModel(services, config);
        bool closed = false;
        try
        {
            int bindingChanges = 0;
            vm.ShortcutBindingsChanged += () => bindingChanges++;
            vm.ResetShortcutsCommand.Execute(null);

            Assert.Multiple(() =>
            {
                Assert.That(vm.ShortcutSettings.All(setting => setting.NormalizedGesture == setting.DefaultGesture), Is.True);
                Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "Ctrl+S" && ReferenceEquals(binding.Command, vm.SaveScriptCommand)), Is.True);
                Assert.That(vm.ShortcutBindings.Any(binding => binding.Gesture == "F5" && ReferenceEquals(binding.Command, vm.RunScriptCommand)), Is.True);
                Assert.That(bindingChanges, Is.EqualTo(1));
            });

            vm.OnMainWindowClosing();
            closed = true;
            Assert.That(config.ShortcutOverrides, Is.Empty);
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void PanelDock_SelectCommandNormalizesAndExpandsPanel()
    {
        TestServices services = new();
        ConfigState config = new() { PanelDock = "diagonal", BottomPanelVisible = false };
        MainWindowViewModel vm = CreateViewModel(services, config);
        bool closed = false;
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(vm.PanelDock, Is.EqualTo("bottom"));
                Assert.That(vm.IsPanelDockBottom, Is.True);
                Assert.That(vm.IsPanelDockRight, Is.False);
                Assert.That(vm.IsPanelDockLeft, Is.False);
                Assert.That(vm.IsPanelDockTop, Is.False);
            });

            vm.SelectPanelDockCommand.Execute("right");
            Assert.Multiple(() =>
            {
                Assert.That(vm.PanelDock, Is.EqualTo("right"));
                Assert.That(vm.IsPanelDockRight, Is.True);
                Assert.That(vm.IsPanelDockBottom, Is.False);
                Assert.That(vm.IsBottomPanelVisible, Is.True);
            });

            vm.IsBottomPanelVisible = false;
            vm.SelectPanelDockCommand.Execute("left");
            Assert.Multiple(() =>
            {
                Assert.That(vm.PanelDock, Is.EqualTo("left"));
                Assert.That(vm.IsPanelDockLeft, Is.True);
                Assert.That(vm.IsBottomPanelVisible, Is.True);
            });

            vm.IsBottomPanelVisible = false;
            vm.SelectPanelDockCommand.Execute("up");
            Assert.Multiple(() =>
            {
                Assert.That(vm.PanelDock, Is.EqualTo("top"));
                Assert.That(vm.IsPanelDockTop, Is.True);
                Assert.That(vm.IsBottomPanelVisible, Is.True);
            });

            vm.IsBottomPanelVisible = false;
            vm.SelectPanelDockCommand.Execute("down");
            Assert.Multiple(() =>
            {
                Assert.That(vm.PanelDock, Is.EqualTo("bottom"));
                Assert.That(vm.IsPanelDockBottom, Is.True);
                Assert.That(vm.IsBottomPanelVisible, Is.True);
            });

            vm.SelectPanelDockCommand.Execute("unknown");
            Assert.That(vm.PanelDock, Is.EqualTo("bottom"));

            vm.OpenCommandPaletteCommand.Execute(null);
            string[] dockKeys = ["dock-bottom", "dock-right", "dock-left", "dock-top"];
            Assert.Multiple(() =>
            {
                foreach (string key in dockKeys)
                    Assert.That(vm.Palette.FilteredCommands.Any(item => item.Key == key), Is.True, key);
            });
            CommandPaletteItem leftDock = vm.Palette.FilteredCommands.Single(item => item.Key == "dock-left");
            Assert.Multiple(() =>
            {
                Assert.That(leftDock.Parameter, Is.EqualTo("left"));
                Assert.That(ReferenceEquals(leftDock.Command, vm.SelectPanelDockCommand), Is.True);
            });
            leftDock.Command.Execute(leftDock.Parameter);
            Assert.That(vm.PanelDock, Is.EqualTo("left"));
            vm.Palette.Close();

            vm.OnMainWindowClosing();
            closed = true;
            Assert.That(config.PanelDock, Is.EqualTo("left"));
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void PanelDock_AllDirectionsArrangeMonitorAndOutputAndPersistOnClose()
    {
        TestServices services = new();
        ConfigState config = new()
        {
            PanelDock = "bottom",
            BottomPanelHeight = 260,
            MonitorPaneWidth = 360,
            MonitorPaneHeight = 240,
        };
        MainWindowViewModel vm = CreateViewModel(services, config);
        MainWindow? window = null;
        bool closed = false;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Grid contentGrid = window.FindControl<Grid>("ContentLayoutGrid")!;
            Grid workspace = window.FindControl<Grid>("FileTreeLayoutGrid")!;
            Grid panel = window.FindControl<Grid>("BottomPanel")!;
            GridSplitter outerSplitter = window.FindControl<GridSplitter>("BottomPanelSplitter")!;
            Border monitorCard = window.FindControl<Border>("MonitorCard")!;
            GridSplitter innerSplitter = window.FindControl<GridSplitter>("BottomPanelColumnSplitter")!;
            Border outputCard = window.FindControl<Border>("OutputCard")!;

            void AssertDock(string dock)
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                bool horizontal = dock is "top" or "bottom";
                if (horizontal)
                {
                    int panelRow = dock == "top" ? 0 : 2;
                    int workspaceRow = dock == "top" ? 2 : 0;
                    Assert.Multiple(() =>
                    {
                        Assert.That(Grid.GetRow(panel), Is.EqualTo(panelRow), $"{dock}: panel row");
                        Assert.That(Grid.GetColumnSpan(panel), Is.EqualTo(3), $"{dock}: panel column span");
                        Assert.That(Grid.GetRow(workspace), Is.EqualTo(workspaceRow), $"{dock}: workspace row");
                        Assert.That(Grid.GetColumnSpan(workspace), Is.EqualTo(3), $"{dock}: workspace column span");
                        Assert.That(Grid.GetRow(outerSplitter), Is.EqualTo(1), $"{dock}: outer splitter row");
                        Assert.That(Grid.GetColumnSpan(outerSplitter), Is.EqualTo(3), $"{dock}: outer splitter column span");
                        Assert.That(outerSplitter.ResizeDirection, Is.EqualTo(GridResizeDirection.Rows), $"{dock}: outer splitter direction");
                        Assert.That(contentGrid.RowDefinitions[panelRow].Height.Value, Is.EqualTo(260).Within(0.5), $"{dock}: panel height");
                        Assert.That(contentGrid.RowDefinitions[1].Height.Value, Is.EqualTo(18).Within(0.5), $"{dock}: panel splitter height");
                        Assert.That(contentGrid.ColumnDefinitions[0].Width.IsStar, Is.True, $"{dock}: content width");
                        Assert.That(panel.ColumnDefinitions[0].Width.Value, Is.EqualTo(360).Within(0.5), $"{dock}: monitor width");
                        Assert.That(panel.ColumnDefinitions[2].Width.IsStar, Is.True, $"{dock}: output width");
                        Assert.That(Grid.GetRow(monitorCard), Is.EqualTo(0), $"{dock}: monitor row");
                        Assert.That(Grid.GetColumn(monitorCard), Is.EqualTo(0), $"{dock}: monitor column");
                        Assert.That(Grid.GetRow(outputCard), Is.EqualTo(0), $"{dock}: output row");
                        Assert.That(Grid.GetColumn(outputCard), Is.EqualTo(2), $"{dock}: output column");
                        Assert.That(Grid.GetRow(innerSplitter), Is.EqualTo(0), $"{dock}: inner splitter row");
                        Assert.That(Grid.GetColumn(innerSplitter), Is.EqualTo(1), $"{dock}: inner splitter column");
                        Assert.That(innerSplitter.ResizeDirection, Is.EqualTo(GridResizeDirection.Columns), $"{dock}: inner splitter direction");
                        Assert.That(monitorCard.Bounds.X, Is.LessThan(outputCard.Bounds.X), $"{dock}: video left of output");
                        Assert.That(monitorCard.Bounds.Y, Is.EqualTo(outputCard.Bounds.Y).Within(0.5), $"{dock}: video/output aligned");
                        Assert.That(dock == "top" ? panel.Bounds.Y < workspace.Bounds.Y : panel.Bounds.Y > workspace.Bounds.Y, Is.True,
                            $"{dock}: panel is positioned on the {dock} side");
                    });
                }
                else
                {
                    int panelColumn = dock == "left" ? 0 : 2;
                    int workspaceColumn = dock == "left" ? 2 : 0;
                    Assert.Multiple(() =>
                    {
                        Assert.That(Grid.GetColumn(panel), Is.EqualTo(panelColumn), $"{dock}: panel column");
                        Assert.That(Grid.GetRowSpan(panel), Is.EqualTo(1), $"{dock}: panel row span");
                        Assert.That(Grid.GetColumn(workspace), Is.EqualTo(workspaceColumn), $"{dock}: workspace column");
                        Assert.That(Grid.GetRowSpan(workspace), Is.EqualTo(1), $"{dock}: workspace row span");
                        Assert.That(Grid.GetColumn(outerSplitter), Is.EqualTo(1), $"{dock}: outer splitter column");
                        Assert.That(Grid.GetRowSpan(outerSplitter), Is.EqualTo(1), $"{dock}: outer splitter row span");
                        Assert.That(outerSplitter.ResizeDirection, Is.EqualTo(GridResizeDirection.Columns), $"{dock}: outer splitter direction");
                        Assert.That(contentGrid.ColumnDefinitions[panelColumn].Width.Value, Is.EqualTo(360).Within(0.5), $"{dock}: panel width");
                        Assert.That(contentGrid.ColumnDefinitions[1].Width.Value, Is.EqualTo(18).Within(0.5), $"{dock}: panel splitter width");
                        Assert.That(contentGrid.RowDefinitions[0].Height.IsStar, Is.True, $"{dock}: content height");
                        Assert.That(panel.RowDefinitions[0].Height.Value, Is.EqualTo(240).Within(0.5), $"{dock}: monitor height");
                        Assert.That(panel.RowDefinitions[2].Height.IsStar, Is.True, $"{dock}: output height");
                        Assert.That(Grid.GetRow(monitorCard), Is.EqualTo(0), $"{dock}: monitor row");
                        Assert.That(Grid.GetColumn(monitorCard), Is.EqualTo(0), $"{dock}: monitor column");
                        Assert.That(Grid.GetRow(outputCard), Is.EqualTo(2), $"{dock}: output row");
                        Assert.That(Grid.GetColumn(outputCard), Is.EqualTo(0), $"{dock}: output column");
                        Assert.That(Grid.GetRow(innerSplitter), Is.EqualTo(1), $"{dock}: inner splitter row");
                        Assert.That(Grid.GetColumn(innerSplitter), Is.EqualTo(0), $"{dock}: inner splitter column");
                        Assert.That(innerSplitter.ResizeDirection, Is.EqualTo(GridResizeDirection.Rows), $"{dock}: inner splitter direction");
                        Assert.That(monitorCard.Bounds.Y, Is.LessThan(outputCard.Bounds.Y), $"{dock}: video above output");
                        Assert.That(monitorCard.Bounds.X, Is.EqualTo(outputCard.Bounds.X).Within(0.5), $"{dock}: video/output aligned");
                        Assert.That(dock == "left" ? panel.Bounds.X < workspace.Bounds.X : panel.Bounds.X > workspace.Bounds.X, Is.True,
                            $"{dock}: panel is positioned on the {dock} side");
                    });
                }
            }

            AssertDock("bottom");
            vm.SelectPanelDockCommand.Execute("right");
            AssertDock("right");
            vm.SelectPanelDockCommand.Execute("left");
            AssertDock("left");
            vm.SelectPanelDockCommand.Execute("top");
            AssertDock("top");
            vm.SelectPanelDockCommand.Execute("right");
            AssertDock("right");

            vm.OnMainWindowClosing();
            closed = true;
            Assert.Multiple(() =>
            {
                Assert.That(config.PanelDock, Is.EqualTo("right"));
                Assert.That(config.BottomPanelHeight, Is.EqualTo(260).Within(0.5));
                Assert.That(config.MonitorPaneWidth, Is.EqualTo(360).Within(0.5));
                Assert.That(config.MonitorPaneHeight, Is.EqualTo(240).Within(0.5));
            });
        }
        finally
        {
            window?.Close();
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void DiagnosticStatus_BuildsCopyableSummaryAndRaisesCopyEvent()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        bool closed = false;
        try
        {
            vm.SelectedEditorTab = 1;
            vm.IsBottomPanelVisible = false;
            string? copied = null;
            int notifications = 0;
            vm.DiagnosticStatusCopyRequested += text =>
            {
                copied = text;
                notifications++;
            };

            string summary = vm.BuildDiagnosticStatusText();
            vm.CopyDiagnosticStatusCommand.Execute(null);

            Assert.Multiple(() =>
            {
                Assert.That(summary, Does.Contain("EasyCon "));
                Assert.That(summary, Does.Contain("OS: "));
                Assert.That(summary, Does.Contain(".NET: "));
                Assert.That(summary, Does.Contain("Language: "));
                Assert.That(summary, Does.Contain("Theme: "));
                Assert.That(summary, Does.Contain("MCU: "));
                Assert.That(summary, Does.Contain("Capture: "));
                Assert.That(summary, Does.Contain("Audio: "));
                Assert.That(summary, Does.Contain("Controller: "));
                Assert.That(summary, Does.Contain("Script: "));
                Assert.That(summary, Does.Contain("Workspace: tab=1, bottomPanel=False, dock=bottom, monitor=True, deviceDrawer=False, debugLog=False"));
                Assert.That(copied, Is.EqualTo(summary));
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(services.Messages, Is.Not.Empty);
            });
        }
        finally
        {
            if (!closed)
                vm.OnMainWindowClosing();
        }
    }

    [Test]
    public void ConfigurationPageAndStatusBar_ExposeP3Controls()
    {
        TestServices services = new();
        MainWindowViewModel vm = CreateViewModel(services);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            vm.OpenConfigCommand.Execute("user");
            Dispatcher.UIThread.RunJobs();

            UserConfigPage? configPage = window.GetVisualDescendants().OfType<UserConfigPage>().FirstOrDefault();
            Assert.That(configPage, Is.Not.Null);
            Border? workspaceGroup = configPage!.FindControl<Border>("UserConfigGroupWorkspace");
            RadioButton? dockBottom = configPage.FindControl<RadioButton>("PanelDockBottomOption");
            RadioButton? dockRight = configPage.FindControl<RadioButton>("PanelDockRightOption");
            RadioButton? dockLeft = configPage.FindControl<RadioButton>("PanelDockLeftOption");
            RadioButton? dockTop = configPage.FindControl<RadioButton>("PanelDockTopOption");
            Border? shortcutGroup = configPage.FindControl<Border>("UserConfigGroupShortcuts");
            Border? serverGroup = configPage.FindControl<Border>("UserConfigGroupServer");
            Button? restartServer = configPage.FindControl<Button>("RestartServerButton");
            Button? stopServer = configPage.FindControl<Button>("StopServerButton");
            StatusBarView? statusBar = window.FindControl<StatusBarView>("StatusBar");
            Assert.That(statusBar, Is.Not.Null);
            Button? copyButton = statusBar!.FindControl<Button>("CopyDiagnosticButton");
            Assert.Multiple(() =>
            {
                Assert.That(workspaceGroup, Is.Not.Null);
                Assert.That(dockBottom, Is.Not.Null);
                Assert.That(dockRight, Is.Not.Null);
                Assert.That(dockLeft, Is.Not.Null);
                Assert.That(dockTop, Is.Not.Null);
                Assert.That(shortcutGroup, Is.Not.Null);
                Assert.That(serverGroup, Is.Not.Null);
                Assert.That(restartServer, Is.Not.Null);
                Assert.That(stopServer, Is.Not.Null);
                Assert.That(stopServer!.Classes.Contains("server-stop"), Is.True);
                Assert.That(copyButton, Is.Not.Null);
                Assert.That(copyButton!.IsEffectivelyVisible, Is.True);
                Assert.That(dockBottom!.IsChecked, Is.True);
                Assert.That(dockRight!.IsChecked, Is.False);
                Assert.That(dockLeft!.IsChecked, Is.False);
                Assert.That(dockTop!.IsChecked, Is.False);
                Assert.That(dockBottom.CommandParameter, Is.EqualTo("bottom"));
                Assert.That(dockRight.CommandParameter, Is.EqualTo("right"));
                Assert.That(dockLeft.CommandParameter, Is.EqualTo("left"));
                Assert.That(dockTop.CommandParameter, Is.EqualTo("top"));
                Assert.That(window.KeyBindings.Count, Is.EqualTo(vm.ShortcutBindings.Count));
            });

            vm.SelectPanelDockCommand.Execute("right");
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(dockBottom.IsChecked, Is.False);
                Assert.That(dockRight.IsChecked, Is.True);
                Assert.That(dockLeft.IsChecked, Is.False);
                Assert.That(dockTop.IsChecked, Is.False);
            });

            ShortcutSettingViewModel save = vm.ShortcutSettings.Single(setting => setting.ActionKey == "save");
            save.Gesture = "Ctrl+Alt+S";
            Dispatcher.UIThread.RunJobs();
            Assert.That(window.KeyBindings.OfType<KeyBinding>().Any(binding =>
                binding.Gesture is KeyGesture { Key: Key.S, KeyModifiers: KeyModifiers.Control | KeyModifiers.Alt }
                && ReferenceEquals(binding.Command, vm.SaveScriptCommand)), Is.True);
        }
        finally
        {
            window?.Close();
            vm.OnMainWindowClosing();
        }
    }

    [Test]
    public async Task SourceSummary_WaitsForHealthyServerAndUsesRefreshedSources()
    {
        TestServices services = new() { Ports = [], VideoSources = [] };
        FakeServerClient server = new();
        MainWindowViewModel vm = CreateViewModel(services, server: server);
        TaskCompletionSource<string> logged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        services.LogAppended += (text, _) =>
        {
            if (text != null && text.StartsWith("已加载 ", StringComparison.Ordinal))
                logged.TrySetResult(text);
        };
        try
        {
            Assert.That(services.Messages.Any(message => message.StartsWith("已加载 ", StringComparison.Ordinal)), Is.False,
                "后台服务健康前不应输出来源汇总日志");

            services.Ports = ["COM1", "COM2", "COM3"];
            services.VideoSources = ["USB Video"];
            server.SetState(ServerConnectionState.Connected);

            string summary = await logged.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Assert.That(summary, Is.EqualTo("已加载 3 个可用串口, 1 个视频源, 0 个音频源"));
        }
        finally
        {
            vm.OnMainWindowClosing();
        }
    }

    private static MainWindowViewModel CreateViewModel(TestServices services, ConfigState? config = null, IUiDispatcher? dispatcher = null, IServerClient? server = null)
    {
        return new MainWindowViewModel(
            services,
            services,
            services,
            services,
            services,
            services,
            services,
            dispatcher ?? SynchronousUiDispatcher.Instance,
            userSettings: new UserSettingsService(() => config ?? new ConfigState(), _ => { }),
            server: server);
    }

    private static void AddStyleIfMissing(string uri)
    {
        if (Application.Current!.Styles.OfType<StyleInclude>().Any(include => include.Source?.AbsoluteUri == uri))
            return;

        Application.Current.Styles.Add(new StyleInclude(new Uri("avares://EasyCon2.Avalonia/"))
        {
            Source = new Uri(uri)
        });
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout, string message)
        => UiTestPump.Until(condition, timeout, message);

    private sealed partial class TestServices : ILogService, IDeviceService, ICaptureService, IScriptService,
        IControllerService, IDialogService, IWindowService
    {
        private readonly List<string> _messages = [];
        public IReadOnlyList<string> Messages => _messages;
        public bool IsConnected => false;
        public bool ShowDebugInfo { get; set; }
        public string CaptureType { get; set; } = "ANY";
        public bool IsRunning => false;
        public bool HasKeyAction => false;
        public string? SavePath { get; set; }
        public string? FolderPath { get; set; }
        public int SaveDialogCalls { get; private set; }
        public TaskCompletionSource<string?>? SaveDialogCompletion { get; set; }
        public event Action<string?, string?>? LogAppended;
        public event Action? ConnectionLost;
        public event Action? ConnectionRestored;
        public event Action? ConnectionStateChanged;
        public event Action<bool>? IsRunningChanged;
        public event Action? AvailableSourcesChanged;
        public event Action? Disconnected;

        public void AddLog(string message, string? color = null)
        {
            _messages.Add(message);
            LogAppended?.Invoke(message, color);
        }

        public void Clear()
        {
            _messages.Clear();
            LogAppended?.Invoke(null, null);
        }

        public void Print(string message, bool newline = true) => AddLog(message);
        public void Alert(string message) => AddLog(message);
        public string ReadLine() => "";
        public bool TryReadLine(out string line) { line = ""; return false; }
        public string[] GetAvailablePorts() => Ports;
        public string[] GetAvailableSources() => VideoSources;
        IReadOnlyList<ControlSourceInfo> IControllerService.GetAvailableSources() => [];
        public bool TryConnect(string sourceName) => false;
        public string? AutoConnect() => null;
        public void Disconnect() { }
        public IControllerDevice GetDevice() => new FakeController(this);
        public void Reset() { }
        public async Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
        {
            await Task.Delay(10, token).ConfigureAwait(false);
            return new(request.Op == "clear-flash" || request is { Op: "flash", Bytes.Length: > 0 }, 0x45);
        }
        public bool UnPair() => false;
        public Task DisconnectAsync() => Task.CompletedTask;
        public FrameLease? AcquireLatestFrame() => null;
        public void SetCaptureProperties(int width, int height) { }
        public Task<bool> CompileAsync(string scriptText, string? fileName) => Task.FromResult(false);
        public string GetFormattedCode() => "";
        public Task<byte[]> BuildAsync(bool stripDebug) => Task.FromResult(Array.Empty<byte>());
        public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug) =>
            Task.FromResult((false, Array.Empty<byte>()));
        public Task<ExportFormatProbe> ProbeFormatsAsync(string scriptText, string? fileName) =>
            Task.FromResult(new ExportFormatProbe(true, null, true, null));
        public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, EcxFormat format) =>
            Task.FromResult((true, new byte[] { 1 }));
        public void Run(string scriptPath, string[]? args = null) { }
        public void RunFromContent(string content, string[]? args = null, string? fileName = null) { }
        public void Stop() { }
        public ScriptRequirements GetRequirements() => default!;
        public void SetOwnerWindow(Window owner) { }
        public void Dispose() { }
        public Task<IReadOnlyList<string>> OpenFilesAsync(string title, IReadOnlyList<FileDialogFilter>? filters = null, string? suggestedStartPath = null)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> SaveFileAsync(string title, string defaultExtension, IReadOnlyList<FileDialogFilter>? filters = null, string? suggestedFileName = null)
        {
            SaveDialogCalls++;
            return SaveDialogCompletion?.Task ?? Task.FromResult(SavePath);
        }
        public Task<string?> OpenFolderAsync(string title, string? suggestedStartPath = null)
            => Task.FromResult(FolderPath);
        public Task<DialogColor?> PickColorAsync(DialogColor current) => Task.FromResult<DialogColor?>(null);
        public Task<string[]?> ShowScriptArgsDialogAsync() => Task.FromResult<string[]?>(null);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Window? Owner { get; set; }
        public void Register(string key, Func<Window> factory) { }
        public bool Show(string key) => false;

        private sealed class FakeController(TestServices owner) : IControllerDevice
        {
            public bool InputConnected => owner.InputConnected;
            public bool SupportsLegacyCommands => true;
            public string? FirmwareName => null;
            public string? FirmwareVersion => null;
            public bool? ConsoleConnected => owner.InputConnected;
            public string? LastConnectionError => null;
            public string? InputEndpoint => null;
            public long InputEpoch { get; set; }
            public long ConnectionEpoch => InputEpoch;
            public bool ControllerConnected => owner.InputConnected;
            public bool IsConnected() => owner.InputConnected;
            public bool CanAcceptManualInput => owner.InputConnected;
            public IPadInput CreatePad() => throw new NotSupportedException();
            public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
                => owner.CommandAsync(request, token);
            public SwitchReport GetReport() => new();
            public void Down(ECKey key) { }
            public void Up(ECKey key) { }
            public void LeftDirection(DirectionKey key, bool down) { }
            public void RightDirection(DirectionKey key, bool down) { }
            public void HatDirection(DirectionKey key, bool down) { }
            public void ApplyReport(SwitchReport report) { }
            public void Reset() { }
            public bool UnPair() => false;
            public bool ChangeAmiiboIndex(byte index) => false;
            public bool ChangeControllerMode(byte mode) => false;
            public bool ChangeControllerColor(byte[] color) => false;
            public bool SaveAmiibo(byte index, byte[] data) => false;
        }
    }

    private sealed class FakeServerClient : IServerClient
    {
        private ServerConnectionState _state = ServerConnectionState.Connecting;
        public ServerConnectionOptions Options { get; } = new();
        public Uri BaseUri => Options.BaseUri;
        public ServerConnectionState State => _state;
        public string? LastError => null;
        public ServerSnapshotDto? Snapshot => null;
        public bool IsConnected => _state == ServerConnectionState.Connected;
        public event Action<ServerConnectionState>? StateChanged;
        public event Action<ServerSnapshotDto>? SnapshotChanged;
        public event Action<LogLineDto>? LogReceived;
        public event Action<AlertEventDto>? AlertReceived;
        public event Action<RunRecordDto>? RunReceived;
        public ISnapshotClient Snapshots => throw new NotSupportedException();
        public IDeviceClient Devices => throw new NotSupportedException();
        public ICaptureClient Capture => throw new NotSupportedException();
        public IRecognitionClient Recognition => throw new NotSupportedException();
        public IScriptRunClient Scripts => throw new NotSupportedException();
        public IAlertClient Alerts => throw new NotSupportedException();
        public IServerOptionsClient OptionsClient => throw new NotSupportedException();
        public IPadClient Pads => throw new NotSupportedException();
        public IFrameStreamClient Frames => throw new NotSupportedException();
        public void SetState(ServerConnectionState state)
        {
            _state = state;
            StateChanged?.Invoke(state);
        }
        public void Start() { }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSnapshotDto> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Uri ResolveWebSocketUri(string wsUrl) => throw new NotSupportedException();
        public Task ConnectWebSocketAsync(System.Net.WebSockets.ClientWebSocket socket, Uri uri, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}