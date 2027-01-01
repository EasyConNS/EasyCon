#nullable enable
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyCon.Server;
using EasyDevice;
using EasyDevice.Connection;
using EasyScript;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace EasyCon.Tests.Server;

[TestFixture]
[NonParallelizable]
public sealed class PadOwnerSessionTests
{
    private sealed class FakeController : IControllerSession
    {
        public readonly ConcurrentQueue<string> Calls = new();
        public bool ManualBusy { get; set; }
        public bool InputConnected => true;
        public string? InputEndpoint => "fake";
        public long InputEpoch => 1;
        public long ConnectionEpoch => 1;
        public bool ControllerConnected => true;
        public bool CanAcceptManualInput => !ManualBusy;
        public bool IsConnected() => true;
        public event LogHandler Log { add { } remove { } }
        public event BytesTransferedHandler BytesSent { add { } remove { } }
        public event BytesTransferedHandler BytesReceived { add { } remove { } }
        public event StatusChangedHandler StatusChanged { add { } remove { } }
        public ControllerConnectResult TryConnect(string port, CancellationToken token = default) => ControllerConnectResult.Success;
        public void Disconnect() { }
        public ControllerRunLease BeginRun(string runId, CancellationToken token, long? expectedConnectionEpoch = null) => throw new NotSupportedException();
        public IPadInput CreatePad(DelayType timing, ControllerRunLease? run = null) => throw new NotSupportedException();
        public void Down(ECKey key) => Calls.Enqueue($"down:{key.Name}");
        public void Up(ECKey key) => Calls.Enqueue($"up:{key.Name}");
        public void LeftDirection(DirectionKey key, bool down) => Calls.Enqueue($"ld:{key}:{down}");
        public void RightDirection(DirectionKey key, bool down) => Calls.Enqueue($"rd:{key}:{down}");
        public void HatDirection(DirectionKey key, bool down) => Calls.Enqueue($"hat:{key}:{down}");
        public void ApplyReport(SwitchReport report) => Calls.Enqueue("report");
        public void Reset() => Calls.Enqueue("reset");
        public void ResetAndWait() => Calls.Enqueue("reset-and-wait");
        public bool Flash(byte[] bytes) => true;
        public bool RemoteStart() => true;
        public bool RemoteStop() => true;
        public int GetVersion() => 0x45;
        public bool UnPair() => true;
        public bool ChangeAmiiboIndex(byte index) => true;
        public bool ChangeControllerMode(byte mode) => true;
        public bool ChangeControllerColor(byte[] color) => true;
        public bool SaveAmiibo(byte index, byte[] data) => true;
        public void StartRecord() { }
        public void StopRecord() { }
        public void PauseRecord() { }
        public string GetRecordScript() => "";
        public SwitchReport GetReport() => new();
        public void Dispose() { }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<string> _sent = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _abort = new();
        private WebSocketState _state = WebSocketState.Open;
        private string? _closeStatusDescription;

        public WebSocketCloseStatus? LastCloseStatus { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => LastCloseStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public void EnqueueText(string text) => _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async Task<string> ReadSentAsync(TimeSpan timeout)
        {
            using CancellationTokenSource cts = new(timeout);
            return await _sent.Reader.ReadAsync(cts.Token).AsTask();
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
            try
            {
                byte[] data = await _incoming.Reader.ReadAsync(linked.Token).AsTask();
                int count = Math.Min(buffer.Count, data.Length);
                Array.Copy(data, 0, buffer.Array!, buffer.Offset, count);
                return new WebSocketReceiveResult(count, WebSocketMessageType.Text, true);
            }
            catch (ChannelClosedException)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, "closed");
            }
            catch (OperationCanceledException) when (_abort.IsCancellationRequested)
            {
                throw new WebSocketException("aborted");
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _sent.Writer.TryWrite(Encoding.UTF8.GetString(buffer.AsSpan()));
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            LastCloseStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            _incoming.Writer.TryComplete();
            _abort.Cancel();
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _incoming.Writer.TryComplete();
            _abort.Cancel();
        }

        public override void Dispose() => Abort();
    }

    private sealed class BridgeHarness
    {
        public readonly List<string> TouchedOwners = new();
        public readonly List<DeviceCommandRequest> Commands = new();
        public readonly List<McuFlashProgressDto> Progress = new();
        public string? ScriptOwner;
        public bool ThrowBusyOnBegin;
        public DeviceCommandResultDto? FlashResponse;
        public Func<string, bool> TouchLeaseImpl = _ => true;

        public PadOwnerBridge Create()
        {
            return new PadOwnerBridge(
                TouchLease: owner =>
                {
                    lock (TouchedOwners) TouchedOwners.Add(owner);
                    return TouchLeaseImpl(owner);
                },
                ExecuteCommandAsync: (owner, request, token) =>
                {
                    lock (Commands)
                    {
                        Commands.Add(request);
                        if (request.Op == "input-begin" && ThrowBusyOnBegin)
                            return Task.FromException<DeviceCommandResultDto>(new ApiException(409, ApiErrorCodes.DeviceBusy, "input busy"));
                        if (request.Op == "flash" && FlashResponse is { } flashResponse)
                            return Task.FromResult(flashResponse);
                        return Task.FromResult(new DeviceCommandResultDto(true, Text: request.Op == "record" ? "REC" : null));
                    }
                },
                GetScriptOwnerId: _ => ScriptOwner,
                FlashProgressChanged: (owner, dto) =>
                {
                    lock (Progress) Progress.Add(dto with { Owner = owner });
                });
        }

        public int CommandCount
        {
            get { lock (Commands) return Commands.Count; }
        }

        public DeviceCommandRequest CommandAt(int index)
        {
            lock (Commands) return Commands[index];
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.That(condition(), Is.True, "条件在超时前未满足");
    }

    [Test]
    public async Task Create_QueryAndRemoveByOwner_TrackPerOwnerState()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        using PadSessionManager pad = new(controller, log, commands);

        PadSessionDto first = pad.Create(new PadSessionRequest("src-a"), "owner-a");
        PadSessionDto second = pad.Create(null, "owner-a");
        PadSessionDto third = pad.Create(null, "owner-b");
        // 每租约单例：同 owner 重复创建返回同一会话；WsUrl 为固定 current 路径（不含会话 ID）。
        Assert.That(second.SessionId, Is.EqualTo(first.SessionId));
        Assert.That(third.SessionId, Is.Not.EqualTo(first.SessionId));
        Assert.That(first.WsUrl, Is.EqualTo(ApiRoutes.PadCurrentWs));
        Assert.That(pad.TryGetOwner(first.SessionId, out string owner), Is.True);
        Assert.That(owner, Is.EqualTo("owner-a"));
        Assert.That(pad.TryGetOwner("missing", out string missingOwner), Is.False);
        Assert.That(missingOwner, Is.EqualTo(""));
        Assert.That(pad.TryGetIdForOwner("owner-a", out string resolvedId), Is.True);
        Assert.That(resolvedId, Is.EqualTo(first.SessionId));
        Assert.That(pad.TryGetIdForOwner("owner-c", out string noneId), Is.False);
        Assert.That(noneId, Is.EqualTo(""));
        Assert.That(pad.GetSessionIdsForOwner("owner-a"), Is.EquivalentTo(new[] { first.SessionId }));

        PadStateDto stateA = pad.State("owner-a");
        Assert.That(stateA.Clients, Is.EqualTo(1));
        Assert.That(pad.State("owner-b").Clients, Is.EqualTo(1));
        Assert.That(pad.State("owner-c").Clients, Is.Zero);
        Assert.That(pad.State("owner-c").Connected, Is.False);

        Assert.That(pad.RemoveByOwner("owner-a"), Is.EqualTo(1));
        Assert.That(pad.Contains(first.SessionId), Is.False);
        Assert.That(pad.Contains(third.SessionId), Is.True);
        Assert.That(pad.Remove("missing"), Is.False);
    }

    [Test]
    public async Task HandleSocketAsync_RejectsMismatchedExpectedOwnerWithPolicyViolation()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        using PadSessionManager pad = new(controller, log, commands);
        string id = pad.Create(null, "owner-a").SessionId;
        using FakeWebSocket socket = new();

        await pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-b");

        Assert.That(socket.LastCloseStatus, Is.EqualTo(WebSocketCloseStatus.PolicyViolation));
        Assert.That(pad.Contains(id), Is.True);
    }

    [Test]
    public void HandleFrame_SyncBusyStillThrows_AndReleaseWorks()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        McuCommandQueue commands = new();
        using PadSessionManager pad = new(controller, log, commands);
        controller.ManualBusy = true;
        Assert.That(Assert.Throws<ControllerOperationException>(() => pad.HandleFrame("""{"type":"reset"}"""))!.ErrorCode, Is.EqualTo("Busy"));
        controller.ManualBusy = false;
        pad.HandleFrame("""{"type":"reset"}""");
        Assert.That(controller.Calls, Does.Contain("reset"));
    }

    [Test]
    public async Task SocketLoop_EnforcesOwnerMatch_TouchesLease_AndRemovesCleanly()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        BridgeHarness bridge = new();
        using PadSessionManager pad = new(controller, log, commands, bridge.Create());
        string id = pad.Create(null, "owner-a").SessionId;
        FakeWebSocket socket = new();
        Task loop = pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-a");

        socket.EnqueueText("""{"type":"keepalive","ownerId":"owner-a"}""");
        socket.EnqueueText("""{"type":"key","keyCode":3,"down":true,"ownerId":"owner-b"}""");
        string mismatch = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(mismatch))
        {
            Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetString(), Is.EqualTo(ApiErrorCodes.DeviceBusy));
        }
        Assert.That(controller.Calls, Does.Not.Contain("down:"));

        socket.EnqueueText("""{"type":"key","keyCode":3,"down":true,"ownerId":"owner-a"}""");
        await WaitUntilAsync(() => controller.Calls.Any(c => c.StartsWith("down:")), TimeSpan.FromSeconds(5));
        Assert.That(bridge.TouchedOwners, Does.Contain("owner-a"));

        Assert.That(pad.Remove(id), Is.True);
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(pad.Contains(id), Is.False);
    }

    [Test]
    public async Task SocketLoop_FlashChunks_OrderCheckedProgressAndRetryWork()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        BridgeHarness bridge = new();
        using PadSessionManager pad = new(controller, log, commands, bridge.Create());
        string id = pad.Create(null, "owner-a").SessionId;
        using FakeWebSocket socket = new();
        Task loop = pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-a");

        byte[] part0 = Enumerable.Repeat((byte)1, 4096).ToArray();
        byte[] part1 = Enumerable.Repeat((byte)2, 100).ToArray();

        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", ChunkSeq: 1, Bytes: part1, TotalChunks: 2), ApiJson.Options));
        string errorText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument errorDoc = JsonDocument.Parse(errorText))
        {
            Assert.That(errorDoc.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
            Assert.That(errorDoc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("flash"));
        }
        await WaitUntilAsync(() => { lock (bridge.Progress) return bridge.Progress.Any(p => p.Percent == 0 && p.LastError != null); }, TimeSpan.FromSeconds(5));

        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", ChunkSeq: 0, Bytes: part0, TotalChunks: 2), ApiJson.Options));
        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", ChunkSeq: 1, Bytes: part1, TotalChunks: 2), ApiJson.Options));
        string resultText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument resultDoc = JsonDocument.Parse(resultText))
        {
            Assert.That(resultDoc.RootElement.GetProperty("type").GetString(), Is.EqualTo("result"));
            Assert.That(resultDoc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("flash"));
            Assert.That(resultDoc.RootElement.GetProperty("ok").GetBoolean(), Is.True);
        }
        Assert.That(bridge.CommandCount, Is.EqualTo(1));
        Assert.That(bridge.CommandAt(0).Op, Is.EqualTo("flash"));
        Assert.That(bridge.CommandAt(0).Bytes, Is.EqualTo(part0.Concat(part1).ToArray()));
        await WaitUntilAsync(() => { lock (bridge.Progress) return bridge.Progress.Any(p => p.Percent == 100); }, TimeSpan.FromSeconds(5));

        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", Bytes: new byte[] { 7, 8 }), ApiJson.Options));
        await WaitUntilAsync(() => bridge.CommandCount == 2, TimeSpan.FromSeconds(5));
        Assert.That(bridge.CommandAt(1).Bytes, Is.EqualTo(new byte[] { 7, 8 }));

        pad.Remove(id);
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task SocketLoop_FlashResult_PropagatesDeviceVersionValue()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        BridgeHarness bridge = new() { FlashResponse = new DeviceCommandResultDto(false, 0x44) };
        using PadSessionManager pad = new(controller, log, commands, bridge.Create());
        string id = pad.Create(null, "owner-a").SessionId;
        using FakeWebSocket socket = new();
        Task loop = pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-a");

        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", Bytes: new byte[] { 1, 2 }), ApiJson.Options));
        string errorText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(errorText))
        {
            JsonElement root = doc.RootElement;
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("error"));
            Assert.That(root.GetProperty("cmd").GetString(), Is.EqualTo("flash"));
            Assert.That(root.GetProperty("ok").GetBoolean(), Is.False);
            Assert.That(root.GetProperty("value").GetInt32(), Is.EqualTo(0x44));
        }

        bridge.FlashResponse = new DeviceCommandResultDto(true, 0x45);
        socket.EnqueueText(JsonSerializer.Serialize(new PadFrameDto("cmd", Cmd: "flash", Bytes: new byte[] { 3, 4 }), ApiJson.Options));
        string okText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(okText))
        {
            JsonElement root = doc.RootElement;
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("result"));
            Assert.That(root.GetProperty("cmd").GetString(), Is.EqualTo("flash"));
            Assert.That(root.GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("value").GetInt32(), Is.EqualTo(0x45));
        }

        pad.Remove(id);
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task SocketLoop_ScriptOwnedByOtherOwner_BlocksCmdInputBeginAndManualKey()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        BridgeHarness bridge = new() { ScriptOwner = "owner-b" };
        using PadSessionManager pad = new(controller, log, commands, bridge.Create());
        string id = pad.Create(null, "owner-a").SessionId;
        using FakeWebSocket socket = new();
        Task loop = pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-a");

        socket.EnqueueText("""{"type":"cmd","cmd":"remote-start"}""");
        string cmdError = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(cmdError))
        {
            Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
            Assert.That(doc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("remote-start"));
            Assert.That(doc.RootElement.GetProperty("message").GetString(), Does.StartWith("device-busy"));
        }

        socket.EnqueueText("""{"type":"cmd","cmd":"input-begin"}""");
        string beginError = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(beginError))
        {
            Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
            Assert.That(doc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("input-begin"));
        }

        socket.EnqueueText("""{"type":"key","keyCode":3,"down":true}""");
        string keyError = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(keyError))
        {
            JsonElement error = doc.RootElement.GetProperty("error");
            Assert.That(error.GetProperty("code").GetString(), Is.EqualTo(ApiErrorCodes.DeviceBusy));
            Assert.That(error.GetProperty("details").GetProperty("heldBy").GetString(), Is.EqualTo("owner-b"));
        }
        Assert.That(bridge.CommandCount, Is.EqualTo(0));
        Assert.That(controller.Calls, Is.Empty);

        pad.Remove(id);
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task SocketLoop_InputBegin_SendsAckWithInputSessionId_AndBusyError()
    {
        using FakeController controller = new();
        using ServerLogService log = new();
        await using McuCommandQueue commands = new();
        BridgeHarness bridge = new();
        using PadSessionManager pad = new(controller, log, commands, bridge.Create());
        string id = pad.Create(null, "owner-a").SessionId;
        using FakeWebSocket socket = new();
        Task loop = pad.HandleSocketAsync(id, socket, CancellationToken.None, "owner-a");

        socket.EnqueueText("""{"type":"cmd","cmd":"input-begin"}""");
        string okText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        string? ackSessionId;
        using (JsonDocument doc = JsonDocument.Parse(okText))
        {
            Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("result"));
            Assert.That(doc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("input-begin"));
            ackSessionId = doc.RootElement.GetProperty("sessionId").GetString();
        }
        Assert.That(ackSessionId, Has.Length.EqualTo(32));
        Assert.That(bridge.CommandAt(0).SessionId, Is.EqualTo(ackSessionId));

        bridge.ThrowBusyOnBegin = true;
        socket.EnqueueText("""{"type":"cmd","cmd":"input-begin"}""");
        string busyText = await socket.ReadSentAsync(TimeSpan.FromSeconds(5));
        using (JsonDocument doc = JsonDocument.Parse(busyText))
        {
            Assert.That(doc.RootElement.GetProperty("type").GetString(), Is.EqualTo("error"));
            Assert.That(doc.RootElement.GetProperty("cmd").GetString(), Is.EqualTo("input-begin"));
            Assert.That(doc.RootElement.GetProperty("message").GetString(), Does.StartWith("device-busy"));
        }

        pad.Remove(id);
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }
}