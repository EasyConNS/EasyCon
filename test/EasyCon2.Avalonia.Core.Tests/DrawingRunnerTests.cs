#nullable enable
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyCon2.Avalonia.DrawingBoard;
using EasyScript;

namespace EasyCon2.Avalonia.Core.Tests;

/// <summary>远程画板执行器：绘制逻辑在 GUI 侧运行，按键命令经 server 命令通道独占执行。</summary>
[TestFixture]
public class DrawingRunnerTests
{
    private sealed class Devices(Func<DeviceCommandRequest, CancellationToken, Task<DeviceCommandResultDto>> send) : IDeviceClient
    {
        public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken ct = default) => send(request, ct);
        public Task<PortsDto> GetPortsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSnapshotDto> ConnectAsync(string endpoint, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSnapshotDto> DisconnectAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<OkResponse> SetDebugAsync(bool enabled, CancellationToken ct = default) => throw new NotSupportedException();
    }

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
    public void Run_SendsInputCommandsThroughCommandChannel_AndEndsSession()
    {
        List<DeviceCommandRequest> commands = [];
        RemoteDrawingRunner runner = new(new Devices((request, _) =>
        {
            lock (commands) commands.Add(request);
            return Task.FromResult(new DeviceCommandResultDto(true));
        }), () => true);
        using CancellationTokenSource cts = new();
        IPadInput? seenPad = null;
        CancellationToken seenToken = default;

        runner.Run((pad, token) =>
        {
            seenPad = pad;
            seenToken = token;
            pad.PressButtons(GamePadKey.A);
            pad.ClickButtons(GamePadKey.RIGHT, 50, token);
            pad.ClickStick(GamePadKey.LS, 0, 0, 4000, token);
            pad.ReleaseButtons(GamePadKey.A);
        }, keepAwake: false, cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(runner.IsConnected, Is.True);
            Assert.That(seenPad, Is.Not.Null);
            Assert.That(seenToken, Is.EqualTo(cts.Token));
            Assert.That(commands.Select(c => c.Op), Is.EqualTo(new[]
            {
                "input-begin", "input-press", "input-click", "input-stick", "input-release", "input-end",
            }));
            string? id = commands[0].SessionId;
            Assert.That(id, Does.Match("^[0-9a-f]{32}$"));
            Assert.That(commands.All(c => c.SessionId == id), Is.True);
            Assert.That(commands[1].Key, Is.EqualTo(nameof(GamePadKey.A)));
            Assert.That(commands[2].Key, Is.EqualTo(nameof(GamePadKey.RIGHT)));
            Assert.That(commands[2].Duration, Is.EqualTo(50));
            Assert.That(commands[3].Key, Is.EqualTo(nameof(GamePadKey.LS)));
            Assert.That(commands[3].X, Is.EqualTo(0));
            Assert.That(commands[3].Y, Is.EqualTo(0));
            Assert.That(commands[3].Duration, Is.EqualTo(4000));
            Assert.That(commands[4].Key, Is.EqualTo(nameof(GamePadKey.A)));
        });
    }

    [Test]
    public async Task Stop_CancelsRunningCommand_AndEndsSessionForCleanup()
    {
        using CancellationTokenSource cts = new();
        TaskCompletionSource clickStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string?> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> ops = [];
        string? id = null;
        RemoteDrawingRunner runner = new(new Devices((request, ct) =>
        {
            lock (ops) ops.Add(request.Op);
            if (request.Op == "input-begin")
            {
                id = request.SessionId;
                return Task.FromResult(new DeviceCommandResultDto(true));
            }
            if (request.Op == "input-click")
            {
                clickStarted.TrySetResult();
                return WaitForCancelAsync(ct);
            }
            if (request.Op == "input-end")
            {
                ended.TrySetResult(request.SessionId);
                return Task.FromResult(new DeviceCommandResultDto(true));
            }
            return Task.FromResult(new DeviceCommandResultDto(true));
        }), () => true);

        Task run = Task.Run(() => runner.Run((pad, token) => pad.ClickButtons(GamePadKey.A, 50, token), false, cts.Token));
        await clickStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.That(await ended.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.EqualTo(id).And.Not.Null);
        Assert.That(ops[0], Is.EqualTo("input-begin"));
        Assert.That(ops[^1], Is.EqualTo("input-end"));
    }

    private static async Task<DeviceCommandResultDto> WaitForCancelAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new DeviceCommandResultDto(true);
    }

    [Test]
    public void Busy_IsMappedToTheLocalizedDrawingError()
    {
        RemoteDrawingRunner runner = new(new Devices((_, _) => throw new ServerApiException(ApiErrorCodes.DeviceBusy, "busy")), () => true);
        Assert.That(Assert.Throws<ControllerOperationException>(() => runner.Run((_, _) => { }, false, default))!.ErrorCode,
            Is.EqualTo("Busy"));
    }
}