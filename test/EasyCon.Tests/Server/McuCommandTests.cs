#nullable enable
using EasyCon.Core.Maa;
using EasyCon.Core.Scripting;
using EasyCon.Protocol;
using EasyCon.Server;
using EasyDevice;
using EasyDevice.Connection;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;

namespace EasyCon.Tests.Server;

[TestFixture]
[NonParallelizable]
public sealed class McuCommandTests
{
    private sealed class Wire : IConnection
    {
        public readonly ConcurrentQueue<string> Writes = new();
        public readonly TaskCompletionSource Connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Pressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Stall { get; init; }
        public byte Version { get; set; } = 0x45;
        public Action? OnVersion { get; set; }
        public override int ConnectTimeoutMilliseconds => 30000;
        public override event BytesTransferedHandler BytesReceived = delegate { };
        public override event BytesTransferedHandler BytesSent = delegate { };
        public override event StatusChangedHandler StatusChanged = delegate { };
        public override Status CurrentStatus { get; protected set; } = Status.Connecting;
        public override void Connect()
        {
            Connecting.TrySetResult();
            if (Stall) return;
            CurrentStatus = Status.Connected;
            StatusChanged(CurrentStatus);
        }
        public override void Disconnect() => CurrentStatus = Status.Connecting;
        public override void ClearQueue() { }
        public override void WriteReport(SwitchReport report)
        {
            byte[] bytes = report.GetBytes();
            bool neutral = bytes.SequenceEqual(new SwitchReport().GetBytes());
            Writes.Enqueue(neutral ? "neutral" : "pressed");
            if (!neutral) Pressed.TrySetResult();
            BytesSent("fake", bytes);
        }
        public override void Write(params byte[] bytes)
        {
            Writes.Enqueue(Convert.ToHexString(bytes));
            if (bytes is [0xA5, 0x85]) OnVersion?.Invoke();
            byte ack = bytes switch
            {
                [0xA5, 0x85] => Version,
                [0xA5, 0x83 or 0x84] => 0x83,
                [0xA5, .., 0x82] => 0x81,
                _ => 0x82,
            };
            BytesReceived("fake", [ack]);
        }
    }

    private static MaaControllerSession Controller(Wire wire) =>
        new(new NintendoSwitch([new SerialConnectionProvider([new SerialProtocol(115200, (_, _) => wire)])]));

    [Test]
    public async Task FlashAndClear_AreAtomicWithVersionCheck_AndCommandsRunInOrder()
    {
        using ManualResetEventSlim release = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Wire wire = new() { OnVersion = () => { entered.TrySetResult(); release.Wait(TimeSpan.FromSeconds(5)); } };
        using MaaControllerSession controller = Controller(wire);
        using ServerLogService log = new();
        await using McuSession mcu = new(controller, log);
        using PadSessionManager pad = new(controller, log, mcu.Commands);
        mcu.Connect("fake:flash");
        wire.Writes.Clear();
        Task<DeviceCommandResultDto> flash = mcu.ExecuteAsync(new("flash", Bytes: [1, 2, 3]));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<DeviceCommandResultDto> start = mcu.ExecuteAsync(new("remote-start"));
        Task<DeviceCommandResultDto> stop = mcu.ExecuteAsync(new("remote-stop"));
        Task<DeviceCommandResultDto> clear = mcu.ExecuteAsync(new("clear-flash"));
        try
        {
            Assert.That(start.IsCompleted, Is.False);
            Assert.That(wire.Writes, Is.EqualTo(new[] { "A585" }));
            Assert.That(Assert.Throws<ApiException>(() => mcu.Connect("mock"))!.ErrorCode, Is.EqualTo(ApiErrorCodes.DeviceBusy));
            Assert.That(Assert.Throws<ApiException>(() => mcu.Disconnect())!.StatusCode, Is.EqualTo(409));
            Assert.That(Assert.Throws<ApiException>(() => mcu.AutoConnect())!.ErrorCode, Is.EqualTo(ApiErrorCodes.DeviceBusy));
            Assert.That(Assert.Throws<ControllerOperationException>(() => pad.HandleFrame("""{"type":"reset"}"""))!.ErrorCode, Is.EqualTo("Busy"));
            Assert.That(Assert.Throws<ControllerOperationException>(() => mcu.ReserveScriptInput())!.ErrorCode, Is.EqualTo("Busy"));
        }
        finally { release.Set(); }
        DeviceCommandResultDto[] results = await Task.WhenAll(flash, start, stop, clear).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(results.All(result => result.Ok), Is.True);
        Assert.That(wire.Writes, Is.EqualTo(new[] { "A585", "A50000030082", "010203", "A583", "A584", "A585", "A50000020082", "FFFF" }));
        wire.Version = 0x44;
        wire.Writes.Clear();
        Assert.That(await mcu.ExecuteAsync(new("flash", Bytes: [1])), Is.EqualTo(new DeviceCommandResultDto(false, 0x44)));
        Assert.That(wire.Writes, Is.EqualTo(new[] { "A585" }));
        wire.Version = 0x46;
        wire.Writes.Clear();
        Assert.That(await mcu.ExecuteAsync(new("flash", Bytes: [1, 2, 3])), Is.EqualTo(new DeviceCommandResultDto(true, 0x46)));
        Assert.That(wire.Writes, Is.EqualTo(new[] { "A585", "A50000030082", "010203" }));
    }

    [Test]
    public async Task InputSession_IsExclusive_AndEndReleasesBeforeNextCommand()
    {
        Wire wire = new();
        using MaaControllerSession controller = Controller(wire);
        using ServerLogService log = new();
        await using McuSession mcu = new(controller, log);
        using PadSessionManager pad = new(controller, log, mcu.Commands);
        mcu.Connect("fake:input");
        string id = Guid.NewGuid().ToString("N");
        Assert.That((await mcu.ExecuteAsync(new("input-begin", SessionId: id))).Ok, Is.True);
        Task<DeviceCommandResultDto> click = mcu.ExecuteAsync(new("input-click", SessionId: id, Key: "RIGHT", Duration: 5000));
        await wire.Pressed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<DeviceCommandResultDto> next = mcu.ExecuteAsync(new("remote-stop"));
        try
        {
            Assert.That(next.IsCompleted, Is.False);
            Assert.That(Assert.Throws<ControllerOperationException>(() => pad.HandleFrame("""{"type":"reset"}"""))!.ErrorCode, Is.EqualTo("Busy"));
            Assert.That(Assert.Throws<ApiException>(() => mcu.Connect("mock"))!.ErrorCode, Is.EqualTo(ApiErrorCodes.DeviceBusy));
            Assert.That(Assert.Throws<ControllerOperationException>(() => mcu.ReserveScriptInput())!.ErrorCode, Is.EqualTo("Busy"));
            Assert.That((await mcu.ExecuteAsync(new("input-keepalive", SessionId: id))).Ok, Is.True);
        }
        finally
        {
            await mcu.ExecuteAsync(new("input-end", SessionId: id)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        DeviceCommandResultDto clickResult = await click.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(clickResult.Ok, Is.False);
        Assert.That((await next.WaitAsync(TimeSpan.FromSeconds(2))).Ok, Is.True);
        Assert.That(wire.Writes.TakeLast(2), Is.EqualTo(new[] { "neutral", "A584" }));
        Assert.That(controller.CanAcceptManualInput, Is.True);
    }

    [Test]
    public async Task QueuedInputSession_CanBeEndedBeforeItStarts()
    {
        using ManualResetEventSlim release = new();
        Wire wire = new() { OnVersion = () => release.Wait(TimeSpan.FromSeconds(5)) };
        using MaaControllerSession controller = Controller(wire);
        using ServerLogService log = new();
        await using McuSession mcu = new(controller, log);
        mcu.Connect("fake:queue");
        Task<DeviceCommandResultDto> flash = mcu.ExecuteAsync(new("flash", Bytes: [1, 2, 3]));
        Assert.That(flash.IsCompleted, Is.False);
        string id = Guid.NewGuid().ToString("N");
        Task<DeviceCommandResultDto> begin = mcu.ExecuteAsync(new("input-begin", SessionId: id));
        Task<DeviceCommandResultDto> end = mcu.ExecuteAsync(new("input-end", SessionId: id));
        Assert.That((await end.WaitAsync(TimeSpan.FromSeconds(2))).Ok, Is.True);
        ApiException error = (await Assert.ThrowsAsync<ApiException>(() => begin.WaitAsync(TimeSpan.FromSeconds(2))))!;
        Assert.That(error.ErrorCode, Is.EqualTo(ApiErrorCodes.RunNotFound));
        Assert.That(flash.IsCompleted, Is.False);
        release.Set();
        Assert.That((await flash.WaitAsync(TimeSpan.FromSeconds(5))).Ok, Is.True);
    }

    [Test]
    public async Task StopDuringHandshake_CancelsActualDeviceWaitAndReleasesReservation()
    {
        Wire wire = new() { Stall = true };
        using MaaControllerSession controller = Controller(wire);
        using ServerLogService log = new();
        using FrameHub frames = new();
        await using McuSession mcu = new(controller, log, () => ["fake:stall", "fake:unused"]);
        ScriptRunService scripts = new(controller, frames, log, null, null, mcu.AutoConnectReserved, reserveInput: mcu.ReserveScriptInput);
        ScriptStartResult run = scripts.Start(new(null, "A 50", "test.ecs", null, null));
        await wire.Connecting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(scripts.Stop(run.RunId), Is.True);
        Assert.That(await scripts.WaitForIdleAsync(TimeSpan.FromMilliseconds(900)), Is.True);
        Assert.That(scripts.Snapshot.LastResult?.Outcome, Is.EqualTo("cancelled"));
        Assert.That(mcu.Connect("mock").Connected, Is.True);
    }

    [Test]
    public async Task Busy_UsesHttpConflictAndStableCode()
    {
        string dir = Path.Combine(Path.GetTempPath(), "easycon-busy-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await using ServerRuntime runtime = new(optionsPath: Path.Combine(dir, "options.json"),
            alertConfigPath: Path.Combine(dir, "alert.json"));
        await using ApiHost host = new(runtime, 0);
        await host.StartAsync(default);
        using HttpClient client = new() { BaseAddress = new Uri(host.BaseUrl) };
        client.DefaultRequestHeaders.Authorization = new(ApiAuth.Scheme, ApiAuth.DefaultToken);
        try
        {
            using (HttpResponseMessage missingOwner = await client.PostAsJsonAsync(ApiRoutes.McuCommand, new { op = "get-version" }))
            {
                Assert.That(missingOwner.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                Assert.That((await missingOwner.Content.ReadFromJsonAsync<ApiErrorEnvelope>())!.Error.Code, Is.EqualTo(ApiErrorCodes.OwnerMissing));
            }

            string ownerId = "";
            using (HttpResponseMessage acquired = await client.PostAsync(ApiRoutes.Leases, new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
            {
                Assert.That(acquired.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                ownerId = (await acquired.Content.ReadFromJsonAsync<LeaseDto>())!.OwnerId;
                client.DefaultRequestHeaders.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, ownerId);
            }

            using (HttpResponseMessage disallowedOp = await client.PostAsJsonAsync(ApiRoutes.McuCommand, new { op = "reset" }))
            {
                Assert.That(disallowedOp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That((await disallowedOp.Content.ReadFromJsonAsync<ApiErrorEnvelope>())!.Error.Code, Is.EqualTo(ApiErrorCodes.InvalidRequest));
            }

            McuSession ownerMcu = runtime.GetOwnerMcu(ownerId);
            using (ownerMcu.ReserveScriptInput())
            {
                foreach ((string Path, object Body) in new (string, object)[]
                {
                    (ApiRoutes.McuCommand, new { op = "get-version" }),
                    (ApiRoutes.McuDisconnect, new { }),
                    (ApiRoutes.McuConnect, new { endpoint = "mock" }),
                })
                {
                    using HttpResponseMessage response = await client.PostAsJsonAsync(Path, Body);
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
                    Assert.That((await response.Content.ReadFromJsonAsync<ApiErrorEnvelope>())!.Error.Code, Is.EqualTo(ApiErrorCodes.DeviceBusy));
                }
            }
            ownerMcu.Connect("mock");
            Assert.That((await ownerMcu.ExecuteAsync(new("reset"))).Ok, Is.True);
            Assert.That(runtime.Snapshot(ownerId).Mcu.Connected, Is.True, "owner 自己的快照应看到其已连接的 mock MCU");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

}