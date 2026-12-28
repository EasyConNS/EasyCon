using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Core.Config;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Markup;
using EasyCon2.Avalonia.Services;
using EasyCon2.Avalonia.Shell;
using SkiaSharp;
using System.Text.Json;

namespace EasyCon2.Avalonia.UiTests;

public partial class MainWindowSaveTests
{
    [Test]
    public void FirmwareCommands_UseAvaloniaResourcesAndNotifyOnDispatcher()
    {
        ResourceDictionary locale = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://EasyCon2.Avalonia/Resources/Locales/zh_CN.axaml"));
        Application.Current!.Resources.MergedDictionaries.Add(locale);
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        L10nBridge.Resolver = L10n.T;
        try
        {
            TestServices services = new() { Ports = ["fake"] };
            ((IDeviceService)services).TryConnect("fake");
            FlashFirmwareViewModel vm = new(services, new ScriptService(services), services, () => "A 50", () => null, () => null, AvaloniaUiDispatcher.Instance);
            List<bool> notifications = [];
            vm.PropertyChanged += (_, _) => notifications.Add(Dispatcher.UIThread.CheckAccess());
            Task compile = ((IAsyncRelayCommand)vm.CompileFlashCommand).ExecuteAsync(null);
            WaitUntil(() => compile.IsCompleted, TimeSpan.FromSeconds(5), "烧录命令未完成");
            compile.GetAwaiter().GetResult();
            Assert.That(vm.IsExportDialogOpen, Is.True, "烧录前应弹出格式选择框");
            notifications.Clear();
            foreach (IAsyncRelayCommand command in new[] { vm.ConfirmExportCommand, vm.ClearFlashCommand })
            {
                Task work = command.ExecuteAsync(null);
                WaitUntil(() => work.IsCompleted, TimeSpan.FromSeconds(5), "烧录命令未完成");
                work.GetAwaiter().GetResult();
            }
            Assert.That(services.Messages, Is.Empty);
            Assert.That(vm.StatusMessage, Is.EqualTo("清除烧录成功"));
            Assert.That(notifications, Is.Not.Empty);
            Assert.That(notifications, Is.All.True);
        }
        finally
        {
            L10nBridge.Resolver = previousResolver;
            Application.Current.Resources.MergedDictionaries.Remove(locale);
        }
    }

    [TestCase("classic", 1200)]
    [TestCase("classic", 800)]
    [TestCase("card", 1200)]
    [TestCase("card", 800)]
    [Explicit("M18 真实连接区渲染、悬停和键盘选择；使用测试连接服务，不代表实机验收")]
    [Category("Manual")]
    public void ConnectionPanels_RenderShortStatesAndStableWidths_AndExposeFullEndpointNames(string layout, int width)
    {
        string output = Environment.GetEnvironmentVariable("EASYCON_CONNECTION_RENDER_DIR")
            ?? Path.Combine(Path.GetTempPath(), "opencode", "connection-qa");
        Directory.CreateDirectory(output);
        ResourceDictionary locale = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://EasyCon2.Avalonia/Resources/Locales/zh_CN.axaml"));
        Application.Current!.Resources.MergedDictionaries.Add(locale);
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        L10nBridge.Resolver = L10n.T;
        TestServices services = new()
        {
            Ports = ["COM3", "通信端口-" + new string('P', 110) + " [COM4]", "通信端口-" + new string('P', 110) + " [COM5]"],
            VideoSources = ["USB Video", "同名采集器-" + new string('V', 110) + " [DSHOW #0]", "同名采集器-" + new string('V', 110) + " [DSHOW #1]"],
        };
        MainWindowViewModel vm = CreateViewModel(services, new ConfigState { ThemeStyleName = layout }, new AvaloniaUiDispatcher());
        MainWindow window = new(initializeEditorServices: false) { DataContext = vm, Width = width, Height = 800 };
        List<object> evidence = [];
        try
        {
            window.Show();
            window.Activate();
            vm.ToggleDevicePanelCommand.Execute(null);
            ComboBox input = window.FindControl<ComboBox>("ControllerSource")!;
            ComboBox capture = window.FindControl<ComboBox>("CaptureSource")!;
            WaitUntil(() => input.IsEffectivelyVisible && input.Bounds.Width > 0, TimeSpan.FromSeconds(5), "连接区域没有显示");
            window.CaptureRenderedFrame()?.Dispose();
            double inputWidth = input.Bounds.Width, captureWidth = capture.Bounds.Width;
            for (int nameIndex = 0; nameIndex < 3; nameIndex++)
            {
                input.SelectedIndex = nameIndex;
                capture.SelectedIndex = nameIndex;
                foreach ((bool inputConnected, bool captureConnected) in new[] { (false, false), (true, false), (true, true), (false, true) })
                {
                    SetConnected(vm, services, inputConnected, captureConnected);
                    using WriteableBitmap frame = window.CaptureRenderedFrame()!;
                    Assert.Multiple(() =>
                    {
                        Assert.That(input.Bounds.Width, Is.EqualTo(inputWidth).Within(0.01));
                        Assert.That(capture.Bounds.Width, Is.EqualTo(captureWidth).Within(0.01));
                        Assert.That(vm.Switch.NintendoSwitchStatus, Is.EqualTo(L10n.T(inputConnected ? "Text.Status.Connected" : "Text.Status.NotConnected")));
                        Assert.That(vm.Capture.CaptureSourceStatus, Is.EqualTo(L10n.T(captureConnected ? "Text.Status.Connected" : "Text.Status.NotConnected")));
                        Assert.That(ToolTip.GetTip(input), Is.EqualTo(services.Ports[nameIndex]));
                        Assert.That(ToolTip.GetTip(capture), Is.EqualTo(services.VideoSources[nameIndex]));
                    });
                    foreach (ComboBox combo in new[] { input, capture })
                    {
                        TextBlock selected = combo.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == (string)combo.SelectedItem!);
                        Assert.That(selected.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
                        Assert.That(selected.Bounds.Width, Is.LessThan(combo.Bounds.Width - 12), "选中文本必须给下拉箭头留出空间");
                    }
                    foreach (Button button in window.GetVisualDescendants().OfType<Button>()
                        .Where(button => button.IsEffectivelyVisible && button.Classes.Contains("connection-action")))
                    {
                        TextBlock text = button.GetVisualDescendants().OfType<TextBlock>().Single();
                        Point end = text.TranslatePoint(new Point(text.Bounds.Width, text.Bounds.Height), button)!.Value;
                        Assert.That(end.X, Is.LessThanOrEqualTo(button.Bounds.Width + 0.1), $"按钮文字超出边界: {text.Text}");
                    }
                    string image = $"{layout}-{width}-name{nameIndex}-input{inputConnected}-capture{captureConnected}.png";
                    SaveConnectionFrame(frame, Path.Combine(output, image));
                    evidence.Add(new { layout, width, nameIndex, inputConnected, captureConnected, inputWidth, captureWidth, image });
                }
            }
            capture.SelectedIndex = 1;
            capture.Focus();
            capture.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.That(capture.ContainerFromIndex(1)?.DataContext, Is.EqualTo(services.VideoSources[1]));
            Assert.That(capture.ContainerFromIndex(2)?.DataContext, Is.EqualTo(services.VideoSources[2]));
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            WaitUntil(() => !capture.IsDropDownOpen && capture.SelectedIndex == 2, TimeSpan.FromSeconds(3), "未选中第二个同名来源");
            Assert.That(vm.Capture.SelectedCaptureSource, Is.EqualTo(services.VideoSources[2]));
            TextBlock tooltipTarget = capture.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == services.VideoSources[2]);
            ToolTip.SetShowDelay(tooltipTarget, 0);
            window.MouseMove(new Point(10, 100));
            Point hover = tooltipTarget.TranslatePoint(new Point(tooltipTarget.Bounds.Width / 2, tooltipTarget.Bounds.Height / 2), window)!.Value;
            window.MouseMove(hover);
            WaitUntil(() => ToolTip.GetIsOpen(tooltipTarget), TimeSpan.FromSeconds(3), "实际悬停没有显示完整来源 tooltip");
            Assert.That(ToolTip.GetTip(tooltipTarget), Is.EqualTo(services.VideoSources[2]));
            using WriteableBitmap hoverFrame = window.CaptureRenderedFrame()!;
            SaveConnectionFrame(hoverFrame, Path.Combine(output, $"{layout}-{width}-hover.png"));
            evidence.Add(new { layout, width, hover = "passed", duplicateSelection = "passed", fullName = services.VideoSources[2] });
            File.WriteAllText(Path.Combine(output, $"{layout}-{width}.json"), JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            ToolTip.SetIsOpen(window.FindControl<ComboBox>("CaptureSource")!, false);
            window.Close();
            vm.OnMainWindowClosing();
            L10nBridge.Resolver = previousResolver;
            Application.Current.Resources.MergedDictionaries.Remove(locale);
        }
    }

    [Test]
    [Explicit("诊断：断开采集时状态栏胶囊颜色/类是否切换")]
    [Category("Manual")]
    public void CapturePill_ColorSwitchesOnDisconnect()
    {
        ResourceDictionary locale = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://EasyCon2.Avalonia/Resources/Locales/zh_CN.axaml"));
        Application.Current!.Resources.MergedDictionaries.Add(locale);
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        L10nBridge.Resolver = L10n.T;
        TestServices services = new() { Ports = ["COM3"], VideoSources = ["USB Video"] };
        MainWindowViewModel vm = CreateViewModel(services, new ConfigState(), new AvaloniaUiDispatcher());
        MainWindow window = new(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            window.Activate();
            Dispatcher.UIThread.RunJobs();
            StatusBarView bar = window.GetVisualDescendants().OfType<StatusBarView>().Single();
            Border[] pills = bar.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("status-pill")).ToArray();
            TestContext.Out.WriteLine($"pill count={pills.Length}");
            // 状态栏已移除后台服务胶囊：顺序为单片机、采集、音频、手柄
            Border capture = pills[1];
            vm.Capture.SelectedCaptureSource = "USB Video";
            Dispatcher.UIThread.RunJobs();
            SetConnected(vm, services, false, true);
            Dispatcher.UIThread.RunJobs();
            TestContext.Out.WriteLine($"CONNECTED vm={vm.Capture.IsCaptureSourceConnected} classes=[{string.Join(",", capture.Classes)}] bg={Describe(capture.Background)}");
            Assert.That(capture.Classes.Contains("connected"), Is.True, "连接后应有 connected 类");
            SetConnected(vm, services, false, false);
            Dispatcher.UIThread.RunJobs();
            TestContext.Out.WriteLine($"DISCONNECTED vm={vm.Capture.IsCaptureSourceConnected} classes=[{string.Join(",", capture.Classes)}] bg={Describe(capture.Background)}");
            Assert.That(capture.Classes.Contains("connected"), Is.False, "断开后 connected 类应移除");
            Assert.That(capture.Classes.Contains("disconnected"), Is.True, "断开后应有 disconnected 类");
        }
        finally
        {
            window.Close();
            vm.OnMainWindowClosing();
            L10nBridge.Resolver = previousResolver;
            Application.Current.Resources.MergedDictionaries.Remove(locale);
        }
    }

    [Test]
    public void DeviceDrawerCards_MatchDrawerHeightDynamically()
    {
        ResourceDictionary locale = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://EasyCon2.Avalonia/Resources/Locales/zh_CN.axaml"));
        Application.Current!.Resources.MergedDictionaries.Add(locale);
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        L10nBridge.Resolver = L10n.T;
        TestServices services = new() { Ports = ["COM3"], VideoSources = ["USB Video"] };
        MainWindowViewModel vm = CreateViewModel(services, new ConfigState(), new AvaloniaUiDispatcher());
        MainWindow window = new(initializeEditorServices: false) { DataContext = vm, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            vm.ToggleDevicePanelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Border drawer = window.FindControl<Border>("DeviceDrawer")!;
            Border[] Cards() => drawer.GetVisualDescendants().OfType<Border>()
                .Where(border => border.Classes.Contains("workbench-card")).ToArray();

            double initialCardHeight = Cards()[0].Bounds.Height;
            Assert.Multiple(() =>
            {
                Assert.That(drawer.Height, Is.EqualTo(260).Within(0.5));
                AssertCardsFillDrawer(drawer, Cards(), "四张卡片应等高并铺满抽屉内容区");
            });

            window.Height = 1200;
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(drawer.Height, Is.EqualTo(300).Within(0.5));
                AssertCardsFillDrawer(drawer, Cards(), "窗口放大后卡片高度应同步增长");
                Assert.That(Cards()[0].Bounds.Height, Is.EqualTo(initialCardHeight + 40).Within(0.5));
            });

            window.Height = 600;
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(drawer.Height, Is.EqualTo(260).Within(0.5));
                AssertCardsFillDrawer(drawer, Cards(), "窗口过小时抽屉保持最小高度，卡片仍与外框一致");
                Assert.That(Cards()[0].Bounds.Height, Is.EqualTo(initialCardHeight).Within(0.5));
            });
        }
        finally
        {
            window.Close();
            vm.OnMainWindowClosing();
            L10nBridge.Resolver = previousResolver;
            Application.Current.Resources.MergedDictionaries.Remove(locale);
        }
    }

    private static void AssertCardsFillDrawer(Border drawer, Border[] cards, string message)
    {
        Assert.That(cards, Has.Length.EqualTo(4), message);
        double height = cards[0].Bounds.Height;
        Assert.That(height, Is.GreaterThan(0), message);
        foreach (Border card in cards)
            Assert.That(card.Bounds.Height, Is.EqualTo(height).Within(0.5), message);
        Assert.That(drawer.Bounds.Height - height, Is.InRange(40, 90), message);
    }

    private static string Describe(IBrush? brush) => brush switch
    {
        ISolidColorBrush solid => $"#{solid.Color}",
        null => "null",
        _ => brush.GetType().Name,
    };

    private static void SetConnected(MainWindowViewModel vm, TestServices services, bool input, bool capture)
    {
        if (services.InputConnected != input)
        {
            Task command = ((IAsyncRelayCommand)vm.Switch.ConnectNintendoSwitchCommand).ExecuteAsync(null);
            WaitUntil(() => command.IsCompleted && !vm.Switch.IsConnectingNintendoSwitch && vm.Switch.IsNintendoSwitchConnected == input,
                TimeSpan.FromSeconds(5), "手柄连接命令未完成");
            command.GetAwaiter().GetResult();
        }
        if (services.VideoConnected != capture)
        {
            Task command = ((IAsyncRelayCommand)vm.Capture.ConnectCaptureSourceCommand).ExecuteAsync(null);
            WaitUntil(() => command.IsCompleted && !vm.Capture.IsConnectingCaptureSource && vm.Capture.IsCaptureSourceConnected == capture,
                TimeSpan.FromSeconds(5), "采集连接命令未完成");
            command.GetAwaiter().GetResult();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveConnectionFrame(WriteableBitmap frame, string path)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        SKImageInfo info = new(buffer.Size.Width, buffer.Size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKImage image = SKImage.FromPixels(info, buffer.Address, buffer.RowBytes);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream stream = File.Create(path);
        data.SaveTo(stream);
    }

    private sealed partial class TestServices
    {
        public string[] Ports { get; set; } = [];
        public string[] VideoSources { get; set; } = [];
        public bool InputConnected { get; private set; }
        public bool VideoConnected { get; private set; }
        bool IDeviceService.IsConnected => InputConnected;
        bool ICaptureService.IsConnected => VideoConnected;
        bool IDeviceService.TryConnect(string port)
        {
            InputConnected = Ports.Contains(port);
            ConnectionStateChanged?.Invoke();
            return InputConnected;
        }
        bool ICaptureService.TryConnect(string sourceName)
        {
            VideoConnected = VideoSources.Contains(sourceName);
            ConnectionStateChanged?.Invoke();
            return VideoConnected;
        }
        void IDeviceService.Disconnect()
        {
            InputConnected = false;
            ConnectionStateChanged?.Invoke();
        }
        Task ICaptureService.DisconnectAsync()
        {
            VideoConnected = false;
            ConnectionStateChanged?.Invoke();
            return Task.CompletedTask;
        }
    }
}