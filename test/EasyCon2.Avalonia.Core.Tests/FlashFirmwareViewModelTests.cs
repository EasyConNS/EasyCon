using CommunityToolkit.Mvvm.Input;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Services;
using EasyDevice;
using EasyScript;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;

namespace EasyCon2.Avalonia.Core.Tests;

/// <summary>
/// 烧录编排回归：串口 I/O 在后台线程执行，但 L10n 必须在 UI 线程读取（真实实现访问 Avalonia 资源字典）。
/// </summary>
[TestFixture]
public class FlashFirmwareViewModelTests
{
    private sealed class FakeLogService : ILogService
    {
        private readonly object _lock = new();
        private readonly List<string> _messages = [];

        public event Action<string?, string?>? LogAppended
        {
            add { }
            remove { }
        }

        public List<string> Messages
        {
            get { lock (_lock) return [.. _messages]; }
        }

        public void AddLog(string message, string? color = null)
        {
            lock (_lock) _messages.Add(message);
        }

        public void Clear()
        {
            lock (_lock) _messages.Clear();
        }

        public void Print(string message, bool newline = true) => AddLog(message);
        public void Alert(string message) => AddLog(message);
        public string ReadLine() => "";
        public bool TryReadLine(out string line)
        {
            line = "";
            return false;
        }
    }

    private sealed class FakeDeviceService : IDeviceService
    {
        public List<DeviceCommandRequest> Commands { get; } = [];
        public int Version { get; set; } = 0x45;
        public bool FlashResult { get; set; } = true;
        public bool Connected { get; set; } = true;
        public bool SupportsLegacyCommands { get; set; } = true;

        public bool IsConnected => Connected;
        public bool ShowDebugInfo { get; set; }
        public event Action? ConnectionLost
        {
            add { }
            remove { }
        }
        public event Action? ConnectionStateChanged
        {
            add { }
            remove { }
        }

        public string[] GetAvailablePorts() => [];
        public bool TryConnect(string port) => false;
        public string? AutoConnect() => null;
        public void Disconnect() { }
        public IControllerDevice GetDevice() => new FakeController(this);
        public void Reset() { }
        public async Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
        {
            Commands.Add(request);
            await Task.Delay(5, token).ConfigureAwait(false);
            return new(FlashResult && Version >= 0x45, Version);
        }

        public bool UnPair() => false;

        /// <summary>假手柄设备：串口命令转发回 FakeDeviceService 记录，其余成员测试不涉及。</summary>
        private sealed class FakeController(FakeDeviceService owner) : IControllerDevice
        {
            public bool InputConnected => owner.IsConnected;
            public bool SupportsLegacyCommands => true;
            public string? FirmwareName => null;
            public string? FirmwareVersion => null;
            public bool? ConsoleConnected => owner.IsConnected;
            public string? LastConnectionError => null;
            public string? InputEndpoint => null;
            public long InputEpoch { get; set; }
            public long ConnectionEpoch => InputEpoch;
            public bool ControllerConnected => owner.IsConnected;
            public bool IsConnected() => owner.IsConnected;
            public bool CanAcceptManualInput => owner.IsConnected;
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

    private sealed class FakeScriptService(byte[] bytes) : IScriptService
    {
        public List<EcxFormat> CompiledFormats { get; } = [];
        public bool IsRunning => false;
        public event Action<bool>? IsRunningChanged
        {
            add { }
            remove { }
        }
        public bool HasKeyAction => false;

        public Task<bool> CompileAsync(string scriptText, string? fileName) => Task.FromResult(true);
        public string GetFormattedCode() => "";
        public Task<byte[]> BuildAsync(bool stripDebug) => Task.FromResult(bytes);
        public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, bool stripDebug) =>
            Task.FromResult((true, bytes));
        public Task<ExportFormatProbe> ProbeFormatsAsync(string scriptText, string? fileName) =>
            Task.FromResult(new ExportFormatProbe(true, null, true, null));
        public Task<(bool Compiled, byte[] Bytes)> CompileAndBuildAsync(string scriptText, string? fileName, EcxFormat format) =>
            RecordCompile(format);
        public ScriptRequirements GetRequirements() => new(false, false, true, false);
        public void Run(string scriptPath, string[]? args = null) { }
        public void RunFromContent(string content, string[]? args = null, string? fileName = null) { }
        public void Stop() { }

        private Task<(bool Compiled, byte[] Bytes)> RecordCompile(EcxFormat format)
        {
            CompiledFormats.Add(format);
            return Task.FromResult((true, bytes));
        }
    }

    /// <summary>把所有 await 续体排队回到当前测试线程，模拟真实 UI 线程的 SynchronizationContext。</summary>
    private sealed class PumpSynchronizationContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public void Run(Task task)
        {
            while (!task.IsCompleted)
            {
                if (_queue.TryTake(out var item, 20))
                    item.Callback(item.State);
            }
            while (_queue.TryTake(out var item))
                item.Callback(item.State);
            task.GetAwaiter().GetResult();
        }
    }

    private static Dictionary<string, string> Locale() => new()
    {
        ["Text.Msg.CompileStart"] = "开始编译...",
        ["Text.Msg.VersionMismatch"] = "固件版本不匹配 (当前: 0x{0:X2}，最低需要: 0x{1:X2})，请先更新固件",
        ["Text.Msg.Flashing"] = "正在烧录 ({0} 字节)...",
        ["Text.Msg.FlashOk"] = "烧录成功",
        ["Text.Msg.FlashFail"] = "烧录失败",
        ["Text.Msg.FlashError"] = "烧录失败: {0}",
        ["Text.Msg.ConnectFirst"] = "请先连接单片机",
        ["Text.Msg.ScsUsePscEditor"] = "SCS（10B ECX）字节码已生成，请使用独立的 PSC 编辑器进行烧录",
    };

    private static (FakeLogService Log, List<string> OffThreadKeys, List<string> Statuses, FlashFirmwareViewModel ViewModel) RunCompileFlash(
        PumpSynchronizationContext context, FakeDeviceService device, byte[] bytes,
        Action<FlashFirmwareViewModel>? beforeConfirm = null, FakeScriptService? scriptService = null,
        string? scriptPath = null, string? projectDirectory = null)
    {
        Dictionary<string, string> locale = Locale();
        List<string> offThreadKeys = [];
        List<string> statuses = [];
        int uiThread = Environment.CurrentManagedThreadId;
        L10nBridge.Resolver = key =>
        {
            if (Environment.CurrentManagedThreadId != uiThread)
            {
                lock (offThreadKeys) offThreadKeys.Add(key);
                throw new InvalidOperationException($"L10n off UI thread: {key}");
            }
            return locale.GetValueOrDefault(key, key);
        };

        var log = new FakeLogService();
        var viewModel = new FlashFirmwareViewModel(device, scriptService ?? new FakeScriptService(bytes), log,
            () => "PRINT 1", () => scriptPath, () => projectDirectory, SynchronousUiDispatcher.Instance);
        viewModel.StatusReported += message => statuses.Add(message);
        Task command = ((IAsyncRelayCommand)viewModel.CompileFlashCommand).ExecuteAsync(null);
        context.Run(command);
        beforeConfirm?.Invoke(viewModel);
        // 烧录先弹格式选择框，确认导出后才真正烧录
        Task confirm = ((IAsyncRelayCommand)viewModel.ConfirmExportCommand).ExecuteAsync(null);
        context.Run(confirm);
        return (log, offThreadKeys, statuses, viewModel);
    }

    [Test]
    public void CompileFlash_Success_ResolvesLocalizedTextOnlyOnUiThread()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService();
            var (log, offThreadKeys, statuses, _) = RunCompileFlash(context, device, [1, 2, 3]);

            Assert.Multiple(() =>
            {
                Assert.That(offThreadKeys, Is.Empty);
                Assert.That(device.Commands.Select(command => command.Op), Is.EqualTo(new[] { "flash" }));
                Assert.That(device.Commands.Single().Bytes, Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(log.Messages, Is.Empty);
                Assert.That(statuses, Does.Contain("正在烧录 (3 字节)..."));
                Assert.That(statuses, Does.Contain("烧录成功"));
                Assert.That(statuses.Any(message => message.StartsWith("烧录失败", StringComparison.Ordinal)), Is.False);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
        }
    }

    [Test]
    public void CompileFlash_VersionMismatch_ResolvesLocalizedTextOnlyOnUiThread()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService { Version = 0x44 };
            var (log, offThreadKeys, statuses, _) = RunCompileFlash(context, device, [1, 2, 3]);

            Assert.Multiple(() =>
            {
                Assert.That(offThreadKeys, Is.Empty);
                Assert.That(device.Commands.Select(command => command.Op), Is.EqualTo(new[] { "flash" }));
                Assert.That(log.Messages, Is.Empty);
                Assert.That(statuses, Does.Contain("固件版本不匹配 (当前: 0x44，最低需要: 0x45)，请先更新固件"));
                Assert.That(statuses.Any(message => message.StartsWith("烧录失败", StringComparison.Ordinal)), Is.False);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
        }
    }

    [Test]
    public void CompileFlash_NewerFirmwareVersion_SucceedsAsBackwardCompatible()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService { Version = 0x46 };
            var (log, offThreadKeys, statuses, _) = RunCompileFlash(context, device, [1, 2, 3]);

            Assert.Multiple(() =>
            {
                Assert.That(offThreadKeys, Is.Empty);
                Assert.That(device.Commands.Select(command => command.Op), Is.EqualTo(new[] { "flash" }));
                Assert.That(log.Messages, Is.Empty);
                Assert.That(statuses, Does.Contain("烧录成功"));
                Assert.That(statuses.Any(message => message.StartsWith("固件版本不匹配", StringComparison.Ordinal)), Is.False);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
        }
    }

    [Test]
    public async Task ClearFlash_SendsOneExplicitCommand()
    {
        FakeDeviceService device = new();
        FlashFirmwareViewModel vm = new(device, new FakeScriptService([]), new FakeLogService(), () => null, () => null, () => null, SynchronousUiDispatcher.Instance);
        await ((IAsyncRelayCommand)vm.ClearFlashCommand).ExecuteAsync(null);
        Assert.That(device.Commands.Single(), Is.EqualTo(new DeviceCommandRequest("clear-flash")));
        Assert.That(vm.IsFlashing, Is.False);
    }

    [Test]
    public void CompileFlash_NoProjectOrScript_WritesTimestampAndMd5PrefixEcxToCompileTempDirectory()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [7, 8, 9];
        string tempRoot = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        string timestamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string hashPrefix = Convert.ToHexString(MD5.HashData(bytes))[..16];
        string path = Path.Combine(tempRoot, "easycon-compile",
            timestamp + hashPrefix + ".ecx");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService();
            _ = RunCompileFlash(context, device, bytes);

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public void CompileFlash_NoProjectOrScript_SelectedEcx10B_WritesTimestampAndMd5PrefixScsToCompileTempDirectory()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [27, 28, 29];
        string tempRoot = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        string timestamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string hashPrefix = Convert.ToHexString(MD5.HashData(bytes))[..16];
        string path = Path.Combine(tempRoot, "easycon-compile",
            timestamp + hashPrefix + ".scs");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService();
            var (_, _, statuses, _) = RunCompileFlash(context, device, bytes,
                beforeConfirm: vm => vm.SelectedFormat = EcxFormat.Ecx10B);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                Assert.That(statuses, Does.Contain("SCS（10B ECX）字节码已生成，请使用独立的 PSC 编辑器进行烧录"));
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Test]
    public void CompileFlash_WithProjectDirectory_WritesEcxNamedAfterProjectDirectory()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [11, 12, 13];
        string projectDirectory = Path.Combine(Path.GetTempPath(), "ezcon-project-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(projectDirectory, Path.GetFileName(projectDirectory) + ".ecx");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            _ = RunCompileFlash(context, new FakeDeviceService(), bytes,
                scriptPath: Path.Combine(projectDirectory, "ignored.ecs"), projectDirectory: projectDirectory);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                Assert.That(File.Exists(Path.Combine(projectDirectory, "ignored.ecx")), Is.False);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (Directory.Exists(projectDirectory))
                Directory.Delete(projectDirectory, true);
        }
    }

    [Test]
    public void CompileFlash_WithScriptPath_WritesEcxNamedAfterScript()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [21, 22, 23];
        string scriptDirectory = Path.Combine(Path.GetTempPath(), "ezcon-script-" + Guid.NewGuid().ToString("N"));
        string scriptPath = Path.Combine(scriptDirectory, "main.ecs");
        string path = Path.Combine(scriptDirectory, "main.ecx");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            _ = RunCompileFlash(context, new FakeDeviceService(), bytes, scriptPath: scriptPath);

            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (Directory.Exists(scriptDirectory))
                Directory.Delete(scriptDirectory, true);
        }
    }

    [Test]
    public void CompileFlash_Disconnected_StillOpensFormatDialog()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService { Connected = false };
            var log = new FakeLogService();
            var vm = new FlashFirmwareViewModel(device, new FakeScriptService([1, 2, 3]), log,
                () => "PRINT 1", () => null, () => null, SynchronousUiDispatcher.Instance);
            L10nBridge.Resolver = key => Locale().GetValueOrDefault(key, key);

            Task command = ((IAsyncRelayCommand)vm.CompileFlashCommand).ExecuteAsync(null);
            context.Run(command);

            Assert.Multiple(() =>
            {
                Assert.That(vm.IsExportDialogOpen, Is.True);
                Assert.That(vm.SelectedFormat, Is.EqualTo(EcxFormat.Vmn1));
                Assert.That(vm.StatusMessage, Is.Empty);
                Assert.That(device.Commands, Is.Empty);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
        }
    }

    [Test]
    public void ConfirmFlash_Vmn1_Disconnected_GeneratesBytecodeThenAsksToConnect()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService { Connected = false };
            var script = new FakeScriptService([4, 5, 6]);
            var (_, _, statuses, _) = RunCompileFlash(context, device, [4, 5, 6], scriptService: script);

            Assert.Multiple(() =>
            {
                Assert.That(script.CompiledFormats, Is.EqualTo(new[] { EcxFormat.Vmn1 }));
                Assert.That(statuses, Does.Contain("请先连接单片机"));
                Assert.That(statuses.Any(message => message.StartsWith("正在烧录", StringComparison.Ordinal)), Is.False);
                Assert.That(device.Commands, Is.Empty);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
        }
    }

    [Test]
    public void ConfirmFlash_Ecx10B_GeneratesBytecodeAndPromptsForPscEditorWithoutFlashing()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [17, 18, 19];
        string scriptDirectory = Path.Combine(Path.GetTempPath(), "ezcon-ecx10b-" + Guid.NewGuid().ToString("N"));
        string scriptPath = Path.Combine(scriptDirectory, "legacy.ecs");
        string path = Path.Combine(scriptDirectory, "legacy.scs");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService { Connected = false };
            var script = new FakeScriptService(bytes);
            var (_, _, statuses, _) = RunCompileFlash(context, device, bytes,
                beforeConfirm: vm => vm.SelectedFormat = EcxFormat.Ecx10B, scriptService: script, scriptPath: scriptPath);

            Assert.Multiple(() =>
            {
                Assert.That(script.CompiledFormats, Is.EqualTo(new[] { EcxFormat.Ecx10B }));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                Assert.That(statuses, Does.Contain("SCS（10B ECX）字节码已生成，请使用独立的 PSC 编辑器进行烧录"));
                Assert.That(statuses.Any(message => message.StartsWith("正在烧录", StringComparison.Ordinal)), Is.False);
                Assert.That(statuses, Does.Not.Contain("请先连接单片机"));
                Assert.That(device.Commands, Is.Empty);
            });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (Directory.Exists(scriptDirectory))
                Directory.Delete(scriptDirectory, true);
        }
    }
}