using EasyCon.Client;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Services;

namespace EasyCon2.Avalonia.Core.Tests;

[TestFixture]
public class RemoteScriptServiceTests
{
    private sealed class FakeLogService : ILogService
    {
        public event Action<string?, string?>? LogAppended { add { } remove { } }
        public List<string> Messages { get; } = [];
        public void AddLog(string message, string? color = null) => Messages.Add(message);
        public void Clear() => Messages.Clear();
        public void Print(string message, bool newline = true) => AddLog(message);
        public void Alert(string message) => AddLog(message);
        public string ReadLine() => "";
        public bool TryReadLine(out string line) { line = ""; return false; }
    }

    private sealed class FakeOptionsClient : IServerOptionsClient
    {
        public ServerOptionsDto Options { get; set; } = new(false, null);
        public int GetCalls;
        public int PatchCalls;
        public List<OptionsPatch> Patches { get; } = [];

        public Task<ServerOptionsDto> GetAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref GetCalls);
            return Task.FromResult(Options);
        }

        public Task<ServerOptionsDto> PatchAsync(OptionsPatch patch, CancellationToken ct = default)
        {
            Interlocked.Increment(ref PatchCalls);
            Patches.Add(patch);
            Options = new ServerOptionsDto(
                patch.HighResolutionTiming ?? Options.HighResolutionTiming,
                patch.OcrProfile ?? Options.OcrProfile);
            return Task.FromResult(Options);
        }
    }

    private sealed class FakeServerClient : IServerClient
    {
        public ServerConnectionOptions Options { get; } = new();
        public Uri BaseUri { get; } = new("http://127.0.0.1:19391/");
        public ServerConnectionState State { get; private set; }
        public string? LastError => null;
        public ServerSnapshotDto? Snapshot { get; private set; }
        public bool IsConnected => State == ServerConnectionState.Connected;

        public event Action<ServerConnectionState>? StateChanged;
        public event Action<ServerSnapshotDto>? SnapshotChanged;
        public event Action<LogLineDto>? LogReceived { add { } remove { } }
        public event Action<AlertEventDto>? AlertReceived { add { } remove { } }
        public event Action<RunRecordDto>? RunReceived { add { } remove { } }

        public FakeOptionsClient FakeOptions { get; } = new();
        public ISnapshotClient Snapshots => null!;
        public IDeviceClient Devices => null!;
        public ICaptureClient Capture => null!;
        public IRecognitionClient Recognition => null!;
        public IScriptRunClient Scripts => null!;
        public IAlertClient Alerts => null!;
        public IServerOptionsClient OptionsClient => FakeOptions;
        public IPadClient Pads => null!;
        public IFrameStreamClient Frames => null!;

        public void Start() { }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSnapshotDto> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Uri ResolveWebSocketUri(string wsUrl) => throw new NotSupportedException();
        public Task ShutdownAsync() => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void SetState(ServerConnectionState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }

        public void SetSnapshot(ServerSnapshotDto snapshot)
        {
            Snapshot = snapshot;
            SnapshotChanged?.Invoke(snapshot);
        }
    }

    private static ServerSnapshotDto Snapshot(bool highResolutionTiming) => new(
        new ServerInfoDto("id", "1.0.0", 1, DateTimeOffset.UtcNow),
        new McuStateDto(false, null, null, null, null, true, 0, null),
        new CaptureStateDto(false, null, null, null, 1920, 1080, 0, null, null),
        new PadStateDto(false, null, 0),
        new ScriptStateDto("idle", null, null, null, false, null),
        new ServerOptionsDto(highResolutionTiming, null));

    private static void WaitUntil(Func<bool> condition, string message, int timeoutMs = 3000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            Thread.Sleep(10);
        }
        Assert.That(condition(), Is.True, message);
    }

    [Test]
    public async Task Constructor_UsesSnapshotOptions_WithoutGetOrPatch()
    {
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.SetSnapshot(Snapshot(highResolutionTiming: true));

        using RemoteScriptService service = new(server, new FakeLogService());
        await service.WaitForPendingOptionsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(service.HighResolutionTiming, Is.True);
            Assert.That(server.FakeOptions.GetCalls, Is.EqualTo(0));
            Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
        });
    }

    [Test]
    public void Constructor_ConnectedWithoutSnapshot_LoadsOptionsViaGet_WithoutPatching()
    {
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.FakeOptions.Options = new ServerOptionsDto(HighResolutionTiming: true, OcrProfile: null);

        using RemoteScriptService service = new(server, new FakeLogService());

        WaitUntil(() => server.FakeOptions.GetCalls > 0 && service.HighResolutionTiming,
            "连接后应通过 GET /options 初始化选项");
        Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
    }

    [Test]
    public void StateChangedToConnected_LoadsOptionsWithoutPatching()
    {
        FakeServerClient server = new();
        using RemoteScriptService service = new(server, new FakeLogService());
        server.FakeOptions.Options = new ServerOptionsDto(HighResolutionTiming: true, OcrProfile: null);

        server.SetState(ServerConnectionState.Connected);

        WaitUntil(() => server.FakeOptions.GetCalls > 0 && service.HighResolutionTiming,
            "状态切到 Connected 后应读取服务端选项");
        Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
    }

    [Test]
    public async Task ExplicitSetterChange_PatchesOptions_AndSameValueDoesNot()
    {
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.SetSnapshot(Snapshot(highResolutionTiming: false));
        using RemoteScriptService service = new(server, new FakeLogService());

        service.HighResolutionTiming = true;
        await service.WaitForPendingOptionsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(1), "显式修改应 PATCH /options");
            Assert.That(server.FakeOptions.Patches[0].HighResolutionTiming, Is.True);
            Assert.That(server.FakeOptions.Patches[0].OcrProfile, Is.Null);
        });

        service.HighResolutionTiming = true;
        await service.WaitForPendingOptionsAsync();
        Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(1), "值未变化不应重复 PATCH");

        service.HighResolutionTiming = false;
        await service.WaitForPendingOptionsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(2), "再次修改应再次 PATCH");
            Assert.That(server.FakeOptions.Patches[1].HighResolutionTiming, Is.False);
        });
    }

    [Test]
    public async Task SnapshotOptionUpdate_DoesNotPatchOptions()
    {
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.SetSnapshot(Snapshot(highResolutionTiming: false));
        using RemoteScriptService service = new(server, new FakeLogService());

        server.SetSnapshot(Snapshot(highResolutionTiming: true));
        await service.WaitForPendingOptionsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(service.HighResolutionTiming, Is.True);
            Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
        });
    }
}