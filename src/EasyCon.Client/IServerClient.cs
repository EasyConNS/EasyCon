#nullable enable

using EasyCon.Protocol;
using System.Net.WebSockets;

namespace EasyCon.Client;

/// <summary>
/// 服务端客户端聚合视图：连接状态、快照缓存与事件，以及按领域拆分的子客户端接口。
/// UI 只依赖本接口与子客户端接口，不直接依赖 HTTP/WS 实现。
/// </summary>
public interface IServerClient : IAsyncDisposable
{
    ServerConnectionOptions Options { get; }
    Uri BaseUri { get; }
    ServerConnectionState State { get; }
    string? LastError { get; }
    ServerSnapshotDto? Snapshot { get; }
    bool IsConnected { get; }

    event Action<ServerConnectionState>? StateChanged;
    event Action<ServerSnapshotDto>? SnapshotChanged;
    event Action<LogLineDto>? LogReceived;
    event Action<AlertEventDto>? AlertReceived;
    event Action<RunRecordDto>? RunReceived;

    ISnapshotClient Snapshots { get; }
    IDeviceClient Devices { get; }
    ICaptureClient Capture { get; }
    IRecognitionClient Recognition { get; }
    IScriptRunClient Scripts { get; }
    IAlertClient Alerts { get; }
    IServerOptionsClient OptionsClient { get; }
    IPadClient Pads { get; }
    IFrameStreamClient Frames { get; }

    void Start();
    Task StopAsync(CancellationToken ct = default);
    Task RestartAsync(CancellationToken ct = default);
    Task<HealthResponse> GetHealthAsync(CancellationToken ct = default);
    Task<ServerSnapshotDto> GetSnapshotAsync(CancellationToken ct = default);
    Uri ResolveWebSocketUri(string wsUrl);
    Task ConnectWebSocketAsync(ClientWebSocket socket, Uri uri, CancellationToken ct = default);
    Task ShutdownAsync();

    /// <summary>当前进程内存中的租约 ownerId（尚未获取租约时为 null）。</summary>
    string? CurrentOwnerId => null;

    /// <summary>进程内租约 ownerId 变更时触发（事件参数为新 ownerId，可能为 null）。</summary>
    event Action<string?>? OwnerIdChanged { add { } remove { } }

    Task<LeaseDto> AcquireLeaseAsync(string? reuse = null, CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<LeaseListDto> GetLeasesAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task ReleaseLeaseAsync(string ownerId, CancellationToken ct = default) =>
        throw new NotSupportedException();

    Task<AudioDevicesDto> GetAudioDevicesAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<ServerSnapshotDto> ConnectAudioAsync(AudioConnectRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<ServerSnapshotDto> DisconnectAudioAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<AudioRecognizeResultDto> RecognizeAudioAsync(AudioRecognizeRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<AudioLabelsDto> GetAudioLabelsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>申请告警分发 WebSocket 流地址（携带 owner 头，由服务端按 owner 隔离）。</summary>
    Task<AlertsStreamDto> OpenAlertsStreamAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>打开携带 owner 头与鉴权头的 SSE 事件流（调用方负责释放返回的响应）。</summary>
    Task<HttpResponseMessage> OpenEventStreamAsync(string? lastEventId = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>把 <c>/api/v1/...</c> 路径或 ws/http(s) URL 解析为 WebSocket URI。</summary>
    Uri BuildWebSocketUri(string pathAndQuery) => ResolveWebSocketUri(pathAndQuery);

    /// <summary>为 WebSocket 握手设置 Bearer 鉴权与当前进程 owner 请求头。</summary>
    void ConfigureOwnerWebSocket(ClientWebSocketOptions options) { }
}

public interface ISnapshotClient
{
    Task<ServerSnapshotDto> GetAsync(CancellationToken ct = default);
}

public interface IDeviceClient
{
    Task<PortsDto> GetPortsAsync(CancellationToken ct = default);
    Task<ServerSnapshotDto> ConnectAsync(string endpoint, CancellationToken ct = default);
    Task<ServerSnapshotDto> DisconnectAsync(CancellationToken ct = default);
    Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken ct = default);
    Task<OkResponse> SetDebugAsync(bool enabled, CancellationToken ct = default);
}

public interface ICaptureClient
{
    Task<CaptureSourcesDto> GetSourcesAsync(string? backend = null, CancellationToken ct = default);
    Task<ServerSnapshotDto> ConnectAsync(CaptureConnectRequest request, CancellationToken ct = default);
    Task<ServerSnapshotDto> DisconnectAsync(CancellationToken ct = default);
}

public interface IRecognitionClient
{
    Task<RecognizeResultDto> RecognizeAsync(RecognizeRequestDto request, CancellationToken ct = default);
}

public interface IScriptRunClient
{
    Task<RunAcceptedDto> StartAsync(ScriptRunRequestDto request, CancellationToken ct = default);
    Task<ScriptStateDto> StopAsync(string runId, CancellationToken ct = default);
    Task<ScriptStateDto> GetCurrentAsync(CancellationToken ct = default);
    Task<RunRecordDto> GetAsync(string runId, CancellationToken ct = default);
    Task<RunListDto> ListAsync(int limit = 20, CancellationToken ct = default);
    Task<EvalResultDto> EvalAsync(EvalRequestDto request, CancellationToken ct = default);
}

public interface IAlertClient
{
    Task<AlertConfigDto> GetConfigAsync(CancellationToken ct = default);
    Task<AlertConfigDto> SaveConfigAsync(AlertConfigDto config, CancellationToken ct = default);
    Task<AlertTestResultDto> TestAsync(AlertTestRequest? request = null, CancellationToken ct = default);
    Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest request, CancellationToken ct = default);
    Task<AlertQqBindStatusDto> StartQqBindAsync(AlertQqBindRequest request, CancellationToken ct = default);
    Task<AlertQqBindStatusDto> GetQqBindAsync(string operationId, CancellationToken ct = default);
    Task<OkResponse> CancelQqBindAsync(string operationId, CancellationToken ct = default);
}

public interface IServerOptionsClient
{
    Task<ServerOptionsDto> GetAsync(CancellationToken ct = default);
    Task<ServerOptionsDto> PatchAsync(OptionsPatch patch, CancellationToken ct = default);
}

public interface IPadClient
{
    Task<PadSessionDto> CreateSessionAsync(string? sourceId = null, CancellationToken ct = default);
    Task<OkResponse> DeleteSessionAsync(string sessionId, CancellationToken ct = default);
    Task<PadSessionHandle> OpenSessionAsync(string sourceId = "ui", CancellationToken ct = default);
    IPadInputSink CreateSink(string sourceId = "ui");
}

public interface IFrameStreamClient
{
    Task ReadFramesAsync(Action<FrameLease> onFrame, CancellationToken ct);
}