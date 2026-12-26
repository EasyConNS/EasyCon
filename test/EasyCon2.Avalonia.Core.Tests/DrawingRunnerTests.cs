using EasyCon.Core.Capabilities;
using EasyCon2.Avalonia.DrawingBoard;
using EasyCon2.Avalonia.Services;
using EasyDevice;
using EasyScript;

namespace EasyCon2.Avalonia.Core.Tests;

/// <summary>远程画板执行器：手柄输入经 <see cref="IControllerDevice.CreatePad"/> 发往 server，不在 UI 进程持有真实设备。</summary>
[TestFixture]
public class DrawingRunnerTests
{
    [Test]
    public void KeepAwake_AcquireAndRelease_CallsThePlatformApiWithoutThrowing()
    {
        // macOS / Windows 上真实调用系统接口（Objective-C 运行时 / kernel32），签名写错会在这里崩溃或抛异常
        for (int i = 0; i < 3; i++)
        {
            using KeepAwake awake = KeepAwake.Acquire();
        }
    }

    [Test]
    public void Run_CreatesRemotePadAndPassesCancellationToken()
    {
        using FakeControllerDevice device = new();
        RemoteDrawingRunner runner = new(device);
        using CancellationTokenSource cts = new();
        IPadInput? seenPad = null;
        CancellationToken seenToken = default;

        runner.Run((pad, token) =>
        {
            seenPad = pad;
            seenToken = token;
            pad.PressButtons(GamePadKey.A);
            pad.ReleaseButtons(GamePadKey.A);
        }, keepAwake: false, cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(runner.IsConnected, Is.True);
            Assert.That(seenPad, Is.SameAs(device.Pad));
            Assert.That(seenToken, Is.EqualTo(cts.Token));
            Assert.That(device.Pad.Pressed, Is.EqualTo(new[] { GamePadKey.A }));
        });
    }

    private sealed class RecordingPad : IPadInput
    {
        public List<GamePadKey> Pressed { get; } = [];
        public void ClickButtons(GamePadKey key, int duration, CancellationToken token) { }
        public void PressButtons(GamePadKey key) => Pressed.Add(key);
        public void ReleaseButtons(GamePadKey key) { }
        public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken token) { }
        public void SetStick(GamePadKey key, byte x, byte y) { }
        public void ChangeAmiibo(uint index) { }
    }

    private sealed class FakeControllerDevice : IControllerDevice, IDisposable
    {
        private readonly object _gate = new();
        private readonly SwitchReport _report = new();

        public RecordingPad Pad { get; } = new();
        public bool InputConnected => true;
        public bool SupportsLegacyCommands => true;
        public string? FirmwareName => null;
        public string? FirmwareVersion => null;
        public bool? ConsoleConnected => true;
        public string? LastConnectionError => null;
        public string? InputEndpoint => "ws://fake";
        public long InputEpoch => 1;
        public long ConnectionEpoch => 1;
        public bool ControllerConnected => true;
        public bool IsConnected() => true;
        public bool CanAcceptManualInput => true;

        public IPadInput CreatePad() => Pad;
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
        public void Dispose() { }
    }
}