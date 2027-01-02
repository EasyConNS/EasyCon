using EasyCon.Capture.Audio;
using EasyCon.Client;
using EasyCon.Protocol;
using EasyCon2.Avalonia.AudioLabels;
using EasyCon2.Avalonia.Connection;
using EasyCon2.Avalonia.Models;
using EasyCon2.Avalonia.Services;
using System.Buffers.Binary;
using System.Net.WebSockets;

namespace EasyCon2.Avalonia.Core.Tests;

[TestFixture]
public class OwnerLeaseRemoteGuiTests
{
    private string _directory = null!;
    private string _labelPath = null!;
    private AudioClip _sound = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "easycon-owner-gui-tests-" + Guid.NewGuid().ToString("N"));
        byte[] pcm = new byte[8000];
        for (int frame = 0; frame < pcm.Length / 2; frame++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(frame * 2), (short)(20000 * Math.Sin(frame * 2 * Math.PI * 700 / 8000)));
        _sound = new AudioClip(new AudioFormat(8000, 1, 16, "pcm"), pcm);
        _labelPath = AudioLabelStore.Save(_directory, "测试音效", _sound);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_directory, true); } catch (IOException) { }
    }

    [Test]
    public void RemotePadCommandChannel_OnlyServerHttpWhitelistUsesHttp()
    {
        string[] httpOps =
        [
            "get-version", "unpair", "change-amiibo-index", "change-controller-mode",
            "change-controller-color", "save-amiibo", "record",
        ];
        foreach (string op in httpOps)
            Assert.That(RemotePadCommandChannel.UsesHttp(new DeviceCommandRequest(op)), Is.True, op);

        string[] wsOps =
        [
            "flash", "clear-flash", "reset", "remote-start", "remote-stop",
            "start-record", "stop-record", "pause-record", "get-record-script",
            "input-begin", "input-press", "input-release", "input-click",
            "input-stick", "input-set-stick", "input-end", "input-keepalive",
        ];
        foreach (string op in wsOps)
            Assert.That(RemotePadCommandChannel.UsesHttp(new DeviceCommandRequest(op)), Is.False, op);
    }

    [Test]
    public async Task RemoteDeviceService_SharesSinglePadConnectionAcrossInputCommandsAndDrawing()
    {
        await using ConnectedServer server = new(new ServerConnectionOptions { AutoLaunch = false });
        using RemoteDeviceService service = new(server, new DrawingBoardTestKit.RecordingLog());

        RemoteControllerSession session = (RemoteControllerSession)service.GetDevice();
        Assert.That(service.SharedPad, Is.SameAs(service.Commands.Pad));
        Assert.That(service.SharedPad, Is.SameAs(session.InputPad));
    }

    [Test]
    public async Task RemoteAudioCaptureSource_RefreshDevices_DelegatesToServerAudioDevicesEndpoint()
    {
        StubServerClient server = new();
        server.AudioDevicesResult = new AudioDevicesDto(
        [
            new AudioDeviceDto("mic-1", "虚拟麦克风"),
            new AudioDeviceDto("mic-2", "线路输入"),
        ]);
        using RemoteAudioCaptureSource source = new(server);

        IReadOnlyList<AudioDeviceInfo> refreshed = await source.RefreshDevicesAsync();

        Assert.That(server.GetAudioDevicesCalls, Is.GreaterThanOrEqualTo(1));
        Assert.That(refreshed, Has.Count.EqualTo(2));
        Assert.That(refreshed[0].Id, Is.EqualTo("mic-1"));
        Assert.That(refreshed[0].Name, Is.EqualTo("虚拟麦克风"));
        Assert.That(source.GetAvailableDevices(), Has.Count.EqualTo(2));
        Assert.That(source.ServerClient, Is.SameAs(server));
    }

    [Test]
    public async Task AudioMatchTestViewModel_RemoteSource_RecognizesOnServerWithoutLocalPcmSubscription()
    {
        StubServerClient server = new()
        {
            RecognizeResult = new AudioRecognizeResultDto(93, "测试音效", 5, 0.5),
        };
        StubRemoteAudioSource source = new(server);
        using AudioMatchTestViewModel vm = new(source, new LabelDialogs(_labelPath), SynchronousUiDispatcher.Instance);

        await vm.OpenCommand.ExecuteAsync(null);
        Assert.That(vm.HasTemplate, Is.True);

        Task listening = vm.StartCommand.ExecuteAsync(null);
        try
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline && (vm.Hits.Count == 0 || server.LastRecognizeRequest == null))
                await Task.Delay(50);

            Assert.That(listening.IsCompleted, Is.False);
            Assert.That(server.RecognizeCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(vm.Score, Is.EqualTo(93));
            Assert.That(vm.Hits.Count, Is.GreaterThanOrEqualTo(1));
            Assert.That(source.SubscriberCount, Is.Zero, "远程识别模式不得订阅本地 PCM 做本地匹配");

            AudioRecognizeRequest? last = server.LastRecognizeRequest;
            Assert.That(last, Is.Not.Null);
            Assert.That(last!.Mode, Is.EqualTo("template"));
            Assert.That(last.LabelName, Is.EqualTo("测试音效"));
            Assert.That(last.TemplatePcm, Is.Not.Null);
            Assert.That(last.TemplatePcm!.Length, Is.EqualTo(_sound.Pcm.Length));
            Assert.That(last.TemplateSampleRate, Is.EqualTo(_sound.Format.SampleRate));
            Assert.That(last.Threshold, Is.EqualTo(vm.Threshold));

            vm.StopCommand.Execute(null);
            await listening.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(vm.IsListening, Is.False);
        }
        finally
        {
            vm.Dispose();
            await listening.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private sealed class StubRemoteAudioSource(IServerClient client) : IRemoteAudioCaptureSource
    {
        private Action<AudioChunk>? _data;

        public IServerClient ServerClient => client;
        public bool IsSupported => true;
        public AudioCaptureState State { get; } = new(AudioCaptureStatus.Connected, Format: new AudioFormat(48000, 2, 16, "pcm"));
        public int SubscriberCount => _data?.GetInvocationList().Length ?? 0;

        public event Action<AudioChunk>? DataAvailable { add => _data += value; remove => _data -= value; }
        public event Action<AudioCaptureState>? StateChanged { add { } remove { } }
        public event Action<AudioLevel>? LevelChanged { add { } remove { } }

        public IReadOnlyList<AudioDeviceInfo> GetAvailableDevices() => [];
        public bool TryConnect(string deviceId, CancellationToken cancellationToken = default) => true;
        public async Task<IReadOnlyList<AudioDeviceInfo>> RefreshDevicesAsync(CancellationToken cancellationToken = default)
        {
            AudioDevicesDto dto = await client.GetAudioDevicesAsync(cancellationToken);
            return dto.Devices.Select(d => new AudioDeviceInfo(d.DeviceId, d.Name, "server")).ToArray();
        }
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<bool> DisconnectIfConnectingAsync() => Task.FromResult(false);
        public void Dispose() { }
    }

    private sealed class StubServerClient : IServerClient
    {
        public AudioDevicesDto AudioDevicesResult { get; set; } = new([]);
        public AudioRecognizeResultDto RecognizeResult { get; set; } = new(0);
        public int GetAudioDevicesCalls { get; private set; }
        public int RecognizeCount { get; private set; }
        public AudioRecognizeRequest? LastRecognizeRequest { get; private set; }

        public ServerConnectionOptions Options { get; } = new();
        public Uri BaseUri => Options.BaseUri;
        public ServerConnectionState State => ServerConnectionState.Connected;
        public string? LastError => null;
        public ServerSnapshotDto? Snapshot => null;
        public bool IsConnected => true;

        public event Action<ServerConnectionState>? StateChanged { add { } remove { } }
        public event Action<ServerSnapshotDto>? SnapshotChanged { add { } remove { } }
        public event Action<LogLineDto>? LogReceived { add { } remove { } }
        public event Action<AlertEventDto>? AlertReceived { add { } remove { } }
        public event Action<RunRecordDto>? RunReceived { add { } remove { } }

        public ISnapshotClient Snapshots => throw new NotSupportedException();
        public IDeviceClient Devices => throw new NotSupportedException();
        public ICaptureClient Capture => throw new NotSupportedException();
        public IRecognitionClient Recognition => throw new NotSupportedException();
        public IScriptRunClient Scripts => throw new NotSupportedException();
        public IAlertClient Alerts => throw new NotSupportedException();
        public IServerOptionsClient OptionsClient => throw new NotSupportedException();
        public IPadClient Pads => throw new NotSupportedException();
        public IFrameStreamClient Frames => throw new NotSupportedException();

        public void Start() { }
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RestartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ServerSnapshotDto> GetSnapshotAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Uri ResolveWebSocketUri(string wsUrl) => new(new Uri("ws://127.0.0.1:19391"), wsUrl.TrimStart('/'));
        public Task ConnectWebSocketAsync(ClientWebSocket socket, Uri uri, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ShutdownAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<AudioDevicesDto> GetAudioDevicesAsync(CancellationToken ct = default)
        {
            GetAudioDevicesCalls++;
            return Task.FromResult(AudioDevicesResult);
        }

        public Task<AudioRecognizeResultDto> RecognizeAudioAsync(AudioRecognizeRequest request, CancellationToken ct = default)
        {
            RecognizeCount++;
            LastRecognizeRequest = request;
            return Task.FromResult(RecognizeResult);
        }
    }

    private sealed class LabelDialogs(string path) : IDialogService
    {
        public Task<IReadOnlyList<string>> OpenFilesAsync(string title, IReadOnlyList<FileDialogFilter>? filters = null, string? suggestedStartPath = null) =>
            Task.FromResult<IReadOnlyList<string>>([path]);
        public Task<string?> OpenFolderAsync(string title, string? suggestedStartPath = null) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string defaultExtension, IReadOnlyList<FileDialogFilter>? filters = null, string? suggestedFileName = null) => Task.FromResult<string?>(null);
        public Task<DialogColor?> PickColorAsync(DialogColor current) => Task.FromResult<DialogColor?>(null);
        public Task<string[]?> ShowScriptArgsDialogAsync() => Task.FromResult<string[]?>(null);
        public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(false);
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
    }
}