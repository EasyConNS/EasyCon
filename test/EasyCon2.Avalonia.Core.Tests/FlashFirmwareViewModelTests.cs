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

        public bool IsConnected => true;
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
            return new(FlashResult && Version == 0x45, Version);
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
            Task.FromResult((true, bytes));
        public ScriptRequirements GetRequirements() => new(false, false, true, false);
        public void Run(string scriptPath, string[]? args = null) { }
        public void RunFromContent(string content, string[]? args = null, string? fileName = null) { }
        public void Stop() { }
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
        ["Text.Msg.VersionMismatch"] = "固件版本不匹配 (当前: 0x{0:X2}，需要: 0x{1:X2})，请先更新固件",
        ["Text.Msg.Flashing"] = "正在烧录 ({0} 字节)...",
        ["Text.Msg.FlashOk"] = "烧录成功",
        ["Text.Msg.FlashFail"] = "烧录失败",
        ["Text.Msg.FlashError"] = "烧录失败: {0}",
    };

    private static (FakeLogService Log, List<string> OffThreadKeys, List<string> Statuses) RunCompileFlash(
        PumpSynchronizationContext context, FakeDeviceService device, byte[] bytes, Func<string?>? getProjectDirectory = null)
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
        var viewModel = new FlashFirmwareViewModel(device, new FakeScriptService(bytes), log,
            () => "PRINT 1", () => null, getProjectDirectory ?? (() => null), SynchronousUiDispatcher.Instance);
        viewModel.StatusReported += message => statuses.Add(message);
        Task command = ((IAsyncRelayCommand)viewModel.CompileFlashCommand).ExecuteAsync(null);
        context.Run(command);
        // 烧录先弹格式选择框，确认导出后才真正烧录
        Task confirm = ((IAsyncRelayCommand)viewModel.ConfirmExportCommand).ExecuteAsync(null);
        context.Run(confirm);
        return (log, offThreadKeys, statuses);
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
            var (log, offThreadKeys, statuses) = RunCompileFlash(context, device, [1, 2, 3]);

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
            var (log, offThreadKeys, statuses) = RunCompileFlash(context, device, [1, 2, 3]);

            Assert.Multiple(() =>
            {
                Assert.That(offThreadKeys, Is.Empty);
                Assert.That(device.Commands.Select(command => command.Op), Is.EqualTo(new[] { "flash" }));
                Assert.That(log.Messages, Is.Empty);
                Assert.That(statuses, Does.Contain("固件版本不匹配 (当前: 0x44，需要: 0x45)，请先更新固件"));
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
    public async Task ClearFlash_SendsOneExplicitCommand()
    {
        FakeDeviceService device = new();
        FlashFirmwareViewModel vm = new(device, new FakeScriptService([]), new FakeLogService(), () => null, () => null, () => null, SynchronousUiDispatcher.Instance);
        await ((IAsyncRelayCommand)vm.ClearFlashCommand).ExecuteAsync(null);
        Assert.That(device.Commands.Single(), Is.EqualTo(new DeviceCommandRequest("clear-flash")));
        Assert.That(vm.IsFlashing, Is.False);
    }

    [Test]
    public void CompileFlash_OpenProject_WritesProjectTempBinary()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        string projectDirectory = Path.Combine(Path.GetTempPath(), "easycon-flash-tests", Guid.NewGuid().ToString("N"));
        byte[] bytes = [4, 5, 6];
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService();
            RunCompileFlash(context, device, bytes, () => projectDirectory);

            Assert.That(Path.Combine(projectDirectory, "~tmp.bin"), Does.Exist);
            Assert.That(File.ReadAllBytes(Path.Combine(projectDirectory, "~tmp.bin")), Is.EqualTo(bytes));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            L10nBridge.Resolver = previousResolver;
            if (Directory.Exists(projectDirectory))
                Directory.Delete(projectDirectory, recursive: true);
        }
    }

    [Test]
    public void CompileFlash_NoProject_WritesMd5NamedBinaryToTemp()
    {
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        Func<string, string>? previousResolver = L10nBridge.Resolver;
        byte[] bytes = [7, 8, 9];
        string path = Path.Combine(Path.GetTempPath(), "ezcon-compile",
            Convert.ToHexString(MD5.HashData(bytes)) + ".bin");
        try
        {
            var context = new PumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var device = new FakeDeviceService();
            RunCompileFlash(context, device, bytes);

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
}