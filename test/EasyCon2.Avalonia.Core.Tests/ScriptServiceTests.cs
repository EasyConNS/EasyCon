using EasyCon.Capture;
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Services;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.Services;
using EasyDevice;
using EasyScript;

namespace EasyCon2.Avalonia.Core.Tests;

/// <summary>
/// ScriptService 冒烟测试：编译失败诊断、文件上下文与需求门控。
/// UI 侧 ScriptService 只负责本地编译/格式化/ECX 导出；运行/停止已交给 server。
/// </summary>
[TestFixture]
public partial class ScriptServiceTests
{
    private List<string> _scriptDirectories = [];

    [SetUp]
    public void Setup()
    {
        _scriptDirectories = [];
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string directory in _scriptDirectories)
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    // ── fakes ────────────────────────────────

    private sealed class FakeLogService(Action<string>? onLog = null) : ILogService
    {
        private readonly object _lock = new();
        private readonly List<string> _messages = [];

        public event Action<string?, string?>? LogAppended
        {
            add { }
            remove { }
        }

        public void AddLog(string message, string? color = null)
        {
            lock (_lock)
            {
                _messages.Add(message);
            }
            onLog?.Invoke(message);
        }

        public void Clear()
        {
            lock (_lock)
            {
                _messages.Clear();
            }
        }

        public List<string> Snapshot()
        {
            lock (_lock)
            {
                return [.. _messages];
            }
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

    private sealed class FakeControllerDevice : IControllerDevice
    {
        private readonly object _gate = new();
        private readonly SwitchReport _report = new();

        public bool InputConnected { get; set; }
        public bool SupportsLegacyCommands => true;
        public string? FirmwareName => null;
        public string? FirmwareVersion => null;
        public bool? ConsoleConnected => InputConnected;
        public string? LastConnectionError => null;
        public string? InputEndpoint { get; set; }
        public long InputEpoch { get; set; }
        public long ConnectionEpoch => InputEpoch;
        public bool ControllerConnected => InputConnected;
        public bool IsConnected() => InputConnected;
        public bool CanAcceptManualInput => InputConnected;

        public IPadInput CreatePad() => throw new NotSupportedException();
        public SwitchReport GetReport() { lock (_gate) return (SwitchReport)_report.Clone(); }
        public void Down(ECKey key) { }
        public void Up(ECKey key) { }
        public void LeftDirection(DirectionKey key, bool down) { }
        public void RightDirection(DirectionKey key, bool down) { }
        public void HatDirection(DirectionKey key, bool down) { }
        public void ApplyReport(SwitchReport report) { }
        public void Reset() { lock (_gate) _report.Reset(); }
        public bool Flash(byte[] bytes) => false;
        public bool RemoteStart() => false;
        public bool RemoteStop() => false;
        public int GetVersion() => -1;
        public bool UnPair() => false;
        public bool ChangeAmiiboIndex(byte index) => false;
        public bool ChangeControllerMode(byte mode) => false;
        public bool ChangeControllerColor(byte[] color) => false;
        public bool SaveAmiibo(byte index, byte[] data) => false;
        public void StartRecord() { }
        public void StopRecord() { }
        public void PauseRecord() { }
        public string GetRecordScript() => "";
    }

    private sealed class FakeDeviceService : IDeviceService
    {
        public FakeDeviceService(bool connected = false, string? endpoint = null)
        {
            Device = new FakeControllerDevice
            {
                InputConnected = connected,
                InputEndpoint = endpoint,
                InputEpoch = connected ? 1 : 0,
            };
        }

        public FakeControllerDevice Device { get; }
        public bool IsConnected => Device.InputConnected;
        public bool ShowDebugInfo { get; set; }
        public string[] AvailablePorts { get; set; } = [];
        public int AutoConnectCalls { get; private set; }
        public int ResetCalls { get; private set; }

        public event Action? ConnectionLost
        {
            add { }
            remove { }
        }

        public event Action? ConnectionStateChanged;

        public string[] GetAvailablePorts() => AvailablePorts;

        public bool TryConnect(string port)
        {
            Device.InputConnected = true;
            Device.InputEndpoint = port;
            Device.InputEpoch++;
            return true;
        }

        public string? AutoConnect()
        {
            AutoConnectCalls++;
            return null;
        }

        public void Disconnect()
        {
            Device.InputConnected = false;
            Device.InputEndpoint = null;
            Device.InputEpoch++;
        }

        public IControllerDevice GetDevice() => Device;

        public void Reset() => ResetCalls++;

        public bool RemoteStart() => false;

        public bool RemoteStop() => false;

        public bool Flash(byte[] asmBytes) => false;

        public int GetVersion() => -1;

        public bool UnPair() => false;
    }

    private sealed class FakeCaptureService : ICaptureService
    {
        private readonly object _lock = new();
        private readonly List<(int Width, int Height)> _setPropertiesCalls = [];

        public bool IsConnected { get; set; }
        public string? ActiveSource { get; set; }
        public string? ActiveBackend => "DSHOW";
        public string[] AvailableSources { get; set; } = [];
        public string CaptureType { get; set; } = "ANY";

        public event Action? ConnectionLost
        {
            add { }
            remove { }
        }

        public event Action? ConnectionStateChanged;

        public event Action? ConnectionRestored
        {
            add { }
            remove { }
        }

        public List<(int Width, int Height)> SnapshotSetPropertiesCalls()
        {
            lock (_lock)
            {
                return [.. _setPropertiesCalls];
            }
        }

        public string[] GetAvailableSources() => AvailableSources;

        public bool TryConnect(string sourceName) => false;

        public Task DisconnectAsync() => Task.CompletedTask;

        public FrameLease? AcquireLatestFrame() => null;

        public void SetCaptureProperties(int width, int height)
        {
            lock (_lock)
            {
                _setPropertiesCalls.Add((width, height));
            }
        }
    }

    private ScriptService CreateService(FakeLogService log) => new(log);

    private string CreateScriptFile(string fileName, string contents)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ScriptService_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        _scriptDirectories.Add(directory);
        string path = Path.Combine(directory, fileName);
        File.WriteAllText(path, contents);
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string timeoutMessage, int timeoutMs = 15000, Func<string>? detail = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(50);
        }
        var detailText = detail != null ? $"，实际日志: {detail()}" : "";
        Assert.That(condition(), Is.True, timeoutMessage + detailText);
    }

    // ── 测试 ────────────────────────────────

    [Test]
    public async Task PendingSelectionsAndRefresh_DoNotRetargetConnectedModules_OrSelectFallback()
    {
        FakeDeviceService device = new(connected: true, endpoint: "fake://script-service")
        {
            AvailablePorts = ["fake://script-service", "fake://other"],
        };
        FakeCaptureService capture = new()
        {
            IsConnected = true,
            ActiveSource = "source-A",
            AvailableSources = ["source-A", "source-B"],
        };
        FakeLogService log = new();
        SwitchConnectionViewModel input = new(device, log, SynchronousUiDispatcher.Instance);
        CaptureConnectionViewModel video = new(capture, log, SynchronousUiDispatcher.Instance);
        await input.RefreshSerialPortsCommand.ExecuteAsync(null);
        await video.RefreshCaptureSourcesCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(input.SelectedSerialPort, Is.EqualTo("fake://script-service"));
            Assert.That(video.SelectedCaptureSource, Is.EqualTo("source-A"));
        });
        string connectedInputStatus = input.NintendoSwitchStatus;
        long inputEpoch = device.GetDevice().InputEpoch;
        input.SelectedSerialPort = "fake://other";
        video.SelectedCaptureSource = "source-B";
        device.AvailablePorts = [];
        capture.AvailableSources = [];
        await input.RefreshSerialPortsCommand.ExecuteAsync(null);
        await video.RefreshCaptureSourcesCommand.ExecuteAsync(null);
        Assert.Multiple(() =>
        {
            Assert.That(input.SelectedSerialPort, Is.Null);
            Assert.That(video.SelectedCaptureSource, Is.Null);
            Assert.That(input.SerialPortOptions, Is.Empty);
            Assert.That(video.CaptureSourceOptions, Is.Empty);
            Assert.That(input.SelectionUnavailable, Is.False);
            Assert.That(video.SelectionUnavailable, Is.False);
            Assert.That(device.GetDevice().InputEndpoint, Is.EqualTo("fake://script-service"));
            Assert.That(device.GetDevice().InputEpoch, Is.EqualTo(inputEpoch));
            Assert.That(capture.ActiveSource, Is.EqualTo("source-A"));
            Assert.That(input.NintendoSwitchStatus, Is.EqualTo(connectedInputStatus));
            Assert.That(video.CaptureSourceStatus, Is.EqualTo(connectedInputStatus));
        });
    }

    [Test]
    public async Task ConfiguredBridgeSelection_IsPreservedWithoutPretendingItWasDiscovered()
    {
        FakeDeviceService device = new() { AvailablePorts = [] };
        SwitchConnectionViewModel input = new(device, new FakeLogService(), SynchronousUiDispatcher.Instance);
        await input.RefreshSerialPortsCommand.ExecuteAsync(null);
        Assert.That(input.SerialPortOptions, Is.Empty);
        input.SelectedSerialPort = "tcp://localhost:31789";
        await input.RefreshSerialPortsCommand.ExecuteAsync(null);
        Assert.That(input.SelectedSerialPort, Is.EqualTo("tcp://localhost:31789"));
        Assert.That(input.SerialPortOptions, Is.EqualTo(new[] { "tcp://localhost:31789" }));
        Assert.That(input.SelectionUnavailable, Is.False);
        input.SelectedSerialPort = "tcp://localhost";
        Assert.That(input.SelectionUnavailable, Is.True);
    }

    [Test]
    public async Task CompileAsync_WhenScriptHasError_ReturnsFalseAndLogsLineAndMessage()
    {
        var log = new FakeLogService();
        var service = CreateService(log);

        var ok = await service.CompileAsync("BREAK", null);

        var messages = log.Snapshot();
        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.False, "含错误的脚本应编译失败");
            Assert.That(messages, Does.Contain("开始编译..."));
            Assert.That(messages.Any(m => m.StartsWith("行 ") && m.Contains(": ")), Is.True,
                $"日志应包含行号与错误消息，实际: {string.Join(" | ", messages)}");
            Assert.That(messages.Any(m => m.Contains("BREAK")), Is.True,
                $"错误消息应包含出错内容，实际: {string.Join(" | ", messages)}");
        });
    }

    [Test]
    public async Task CompileAsync_WithFileName_UsesUnsavedTextAndRootLibContext()
    {
        var log = new FakeLogService();
        var service = CreateService(log);
        string path = CreateScriptFile("main.ecs", "BREAK\n");
        string libraryPath = Path.Combine(Path.GetDirectoryName(path)!, "lib", "answer.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
        File.WriteAllText(libraryPath, "FUNC answer():INT\n    RETURN 42\nENDFUNC\n");
        // 导入规则 R3：main 隐式导入 lib/——编辑器内容无需显式 IMPORT
        const string editorText = "$r = answer()\nPRINT $r\n";

        bool compiled = await service.CompileAsync(editorText, path);

        Assert.Multiple(() =>
        {
            Assert.That(compiled, Is.True, string.Join(" | ", log.Snapshot()));
            Assert.That(service.GetFormattedCode(), Does.Contain("answer()"));
            Assert.That(log.Snapshot(), Does.Not.Contain("行 1: BREAK"), "不应读取磁盘上的旧脚本内容");
        });

        string labelsDirectory = Path.Combine(Path.GetDirectoryName(path)!, "ImgLabel");
        new ImgLabel { name = "enemy", searchMethod = SearchMethod.TesserDetect }.Save(labelsDirectory);
        Assert.That(await service.CompileAsync("PRINT @enemy", path), Is.True,
            "带路径的编辑器编译应从脚本目录加载图像标签并设置 ExtVars");
    }

    [Test]
    public async Task CompileAsync_ReportsLibraryFileAndLine()
    {
        var log = new FakeLogService();
        var service = CreateService(log);
        string path = CreateScriptFile("main.ecs", "PRINT 1\n");
        string libraryPath = Path.Combine(Path.GetDirectoryName(path)!, "lib", "00_bad.ecs");
        Directory.CreateDirectory(Path.GetDirectoryName(libraryPath)!);
        File.WriteAllText(libraryPath, "$r = missing()\n");

        bool compiled = await service.CompileAsync(File.ReadAllText(path), path);

        Assert.That(compiled, Is.False);
        Assert.That(log.Snapshot().Any(m => m.Replace('\\', '/').Contains("lib/00_bad.ecs:1:")), Is.True,
            string.Join(" | ", log.Snapshot()));
    }
}