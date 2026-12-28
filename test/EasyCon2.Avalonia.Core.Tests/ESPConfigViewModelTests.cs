using EasyCon.Core.Capabilities;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.Models;
using EasyCon2.Avalonia.Services;
using EasyDevice;

namespace EasyCon2.Avalonia.Core.Tests;

[TestFixture]
public class ESPConfigViewModelTests
{
    private sealed class FakeLogService : ILogService
    {
        public List<string> Messages { get; } = [];

        public event Action<string?, string?>? LogAppended
        {
            add { }
            remove { }
        }

        public void AddLog(string message, string? color = null) => Messages.Add(message);
        public void Clear() => Messages.Clear();
        public void Print(string message, bool newline = true) => AddLog(message);
        public void Alert(string message) => AddLog(message);
        public string ReadLine() => "";
        public bool TryReadLine(out string line)
        {
            line = "";
            return false;
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Task<IReadOnlyList<string>> OpenFilesAsync(string title,
            IReadOnlyList<FileDialogFilter>? filters = null,
            string? suggestedStartPath = null) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> SaveFileAsync(string title,
            string defaultExtension,
            IReadOnlyList<FileDialogFilter>? filters = null,
            string? suggestedFileName = null) => Task.FromResult<string?>(null);
        public Task<string?> OpenFolderAsync(string title,
            string? suggestedStartPath = null) => Task.FromResult<string?>(null);
        public Task<DialogColor?> PickColorAsync(DialogColor current) => Task.FromResult<DialogColor?>(null);
        public Task<string[]?> ShowScriptArgsDialogAsync() => Task.FromResult<string[]?>(null);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }

    private sealed class FakeDeviceService : IDeviceService
    {
        public bool Connected { get; set; }
        public bool ModeResult { get; set; } = true;
        public List<byte> ModeRequests { get; } = [];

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
        public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
            => Task.FromResult(new DeviceCommandResultDto(false));
        public bool UnPair() => false;

        private sealed class FakeController(FakeDeviceService owner) : IControllerDevice
        {
            public bool InputConnected => owner.Connected;
            public bool SupportsLegacyCommands => true;
            public string? FirmwareName => null;
            public string? FirmwareVersion => null;
            public bool? ConsoleConnected => owner.Connected;
            public string? LastConnectionError => null;
            public string? InputEndpoint => null;
            public long InputEpoch { get; set; }
            public long ConnectionEpoch => InputEpoch;
            public bool ControllerConnected => owner.Connected;
            public bool IsConnected() => owner.Connected;
            public bool CanAcceptManualInput => owner.Connected;
            public IPadInput CreatePad() => throw new NotSupportedException();
            public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken token = default)
                => throw new NotSupportedException();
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
            public bool ChangeControllerMode(byte mode)
            {
                owner.ModeRequests.Add(mode);
                return owner.ModeResult;
            }
            public bool ChangeControllerColor(byte[] color) => false;
            public bool SaveAmiibo(byte index, byte[] data) => false;
        }
    }

    private static ESPConfigViewModel CreateViewModel(FakeDeviceService device) =>
        new(device, new FakeLogService(), new FakeDialogService());

    [Test]
    public async Task SelectMode_WhenDisconnected_DoesNotSendOrChangeSelection()
    {
        var device = new FakeDeviceService { Connected = false };
        var viewModel = CreateViewModel(device);

        await viewModel.SelectModeCommand.ExecuteAsync((byte)2);

        Assert.Multiple(() =>
        {
            Assert.That(device.ModeRequests, Is.Empty);
            Assert.That(viewModel.SelectedMode, Is.EqualTo((byte)3));
            Assert.That(viewModel.StatusMessage, Is.EqualTo("串口未连接"));
        });
    }

    [Test]
    public async Task SelectMode_WhenDeviceRejects_KeepsSelection()
    {
        var device = new FakeDeviceService { Connected = true, ModeResult = false };
        var viewModel = CreateViewModel(device);

        await viewModel.SelectModeCommand.ExecuteAsync((byte)1);

        Assert.Multiple(() =>
        {
            Assert.That(device.ModeRequests, Is.EqualTo(new byte[] { 1 }));
            Assert.That(viewModel.SelectedMode, Is.EqualTo((byte)3));
            Assert.That(viewModel.StatusMessage, Is.EqualTo("手柄模式修改失败"));
        });
    }

    [Test]
    public async Task SelectMode_WhenDeviceAccepts_UpdatesSelection()
    {
        var device = new FakeDeviceService { Connected = true, ModeResult = true };
        var viewModel = CreateViewModel(device);

        await viewModel.SelectModeCommand.ExecuteAsync((byte)2);

        Assert.Multiple(() =>
        {
            Assert.That(device.ModeRequests, Is.EqualTo(new byte[] { 2 }));
            Assert.That(viewModel.SelectedMode, Is.EqualTo((byte)2));
            Assert.That(viewModel.StatusMessage, Is.EqualTo("手柄模式修改成功，请重启手柄后查看效果"));
        });
    }
}