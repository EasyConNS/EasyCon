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