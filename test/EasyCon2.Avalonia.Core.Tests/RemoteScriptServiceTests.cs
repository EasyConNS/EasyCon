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
        public ServerOptionsDto Options { get; set; } = new(null);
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
            Options = new ServerOptionsDto(patch.OcrProfile ?? Options.OcrProfile);
            return Task.FromResult(Options);
        }
    }

    private sealed class FakeServerClient : IServerClient, IScriptRunClient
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
        public IScriptRunClient Scripts => this;
        public bool StopCalled { get; private set; }
        public Task<RunAcceptedDto> StartAsync(ScriptRunRequestDto request, CancellationToken ct = default) =>
            Task.FromResult(new RunAcceptedDto("accepted", "running"));
        Task<ScriptStateDto> IScriptRunClient.StopAsync(CancellationToken ct)
        {
            StopCalled = true;
            return Task.FromResult(Snapshot!.Script);
        }
        public Task<ScriptStateDto> GetCurrentAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RunRecordDto> GetAsync(string runId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<RunListDto> ListAsync(int limit = 20, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<EvalResultDto> EvalAsync(EvalRequestDto request, CancellationToken ct = default) => throw new NotSupportedException();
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
        public Task ConnectWebSocketAsync(System.Net.WebSockets.ClientWebSocket socket, Uri uri, CancellationToken ct = default) => throw new NotSupportedException();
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

    private static ServerSnapshotDto Snapshot() => new(
        new ServerInfoDto("id", "1.0.0", 1, DateTimeOffset.UtcNow),
        new McuStateDto(false, null, null, null, null, true, 0, null),
        new CaptureStateDto(false, null, null, null, 1920, 1080, 0, null, null),
        new PadStateDto(false, null, 0),
        new ScriptStateDto("idle", null, null, null, false, null),
        new ServerOptionsDto(null));

    [Test]
    public void StopBeforeFirstRunningSnapshot_StillIssuesStop()
    {
        FakeServerClient server = new();
        server.SetSnapshot(Snapshot());
        using RemoteScriptService service = new(server, new FakeLogService());
        service.RunFromContent("A 50");
        service.Stop();
        Assert.That(server.StopCalled, Is.True, "快照尚未 running 时仍应凭 accepted 租约发出 stop（运行由服务端按 owner 头推导）");
    }

    [Test]
    public void Constructor_DoesNotReadOrPatchServerOptions()
    {
        // UI 侧不读取也不回写服务端运行选项
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.SetSnapshot(Snapshot());

        using RemoteScriptService service = new(server, new FakeLogService());

        Assert.Multiple(() =>
        {
            Assert.That(server.FakeOptions.GetCalls, Is.EqualTo(0));
            Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
        });
    }

    [Test]
    public void SnapshotUpdate_DoesNotPatchServerOptions()
    {
        FakeServerClient server = new();
        server.SetState(ServerConnectionState.Connected);
        server.SetSnapshot(Snapshot());
        using RemoteScriptService service = new(server, new FakeLogService());

        server.SetSnapshot(Snapshot());

        Assert.That(server.FakeOptions.PatchCalls, Is.EqualTo(0));
    }
}