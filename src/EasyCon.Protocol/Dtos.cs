#nullable enable

using System.Text.Json.Serialization;

namespace EasyCon.Protocol;

public sealed record ApiError(string Code, string Message, IReadOnlyDictionary<string, object?>? Details = null);

public sealed record ApiErrorEnvelope(ApiError Error);

public sealed record OkResponse(bool Ok = true);

public sealed record HealthResponse(bool Ok, string Service, string ServiceVersion, int ApiVersion, string ServerId, DateTimeOffset StartedAt, bool SupportsOwner = false);

public sealed record ServerInfoDto(string Id, string Version, int ApiVersion, DateTimeOffset StartedAt, bool SupportsOwner = false);

public sealed record McuStateDto(
    bool Connected,
    string? Endpoint,
    string? FirmwareName,
    string? FirmwareVersion,
    bool? ConsoleConnected,
    bool SupportsLegacyCommands,
    long ConnectionEpoch,
    string? LastError,
    McuFlashProgressDto? FlashProgress = null);

public sealed record McuFlashProgressDto(string? Owner, int Percent, string? LastError = null);

public sealed record CaptureStateDto(
    bool Connected,
    string? SourceId,
    string? SourceName,
    string? Backend,
    int Width,
    int Height,
    long SourceEpoch,
    string? LastError,
    CaptureNormalizationDto? Normalization = null);

public sealed record PadStateDto(bool Connected, string? SourceId, int Clients);

public sealed record LeaseDto(
    string OwnerId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    long TtlMs,
    IReadOnlyList<string>? HeldDevices = null,
    IReadOnlyList<string>? HeldPadSessions = null);

public sealed record LeaseListDto(IReadOnlyList<LeaseDto> Active);

public sealed record LeaseAcquireRequest(string? Reuse = null);

public sealed record ScriptLastResultDto(string RunId, string Outcome, string? ErrorCode, long ElapsedMs, string Cleanup, string? DiagnosticPath);

public sealed record ScriptStateDto(
    string State,
    string? RunId,
    string? Name,
    DateTimeOffset? StartedAt,
    bool StopRequested,
    ScriptLastResultDto? LastResult,
    string? OwnerId = null);

public sealed record ServerOptionsDto(string? OcrProfile);

public sealed record ServerSnapshotDto(
    ServerInfoDto Server,
    McuStateDto Mcu,
    CaptureStateDto Capture,
    PadStateDto Pad,
    ScriptStateDto Script,
    ServerOptionsDto Options,
    LeaseListDto? Leases = null,
    AudioStateDto? Audio = null);

public sealed record AudioStateDto(
    bool Connected,
    string? SourceId = null,
    double Level = 0,
    string? DeviceName = null,
    string? Status = null,
    string? Error = null);

public sealed record LogLineDto(string Level, string Text, string? Color);

public sealed record LogEventDto(string? RunId, IReadOnlyList<LogLineDto> Lines);

/// <summary>告警分发结果通知（SSE <c>alert</c> 事件载荷）。</summary>
public sealed record AlertEventDto(
    string Kind,
    string Message,
    string? Channel = null,
    string? Name = null,
    string? Provider = null,
    bool? Ok = null,
    string? Detail = null,
    DateTimeOffset? OccurredAt = null,
    string? OwnerId = null);

/// <summary>SSE 事件信封；Kind: state / log / run / alert。未用字段为 null 且不序列化。</summary>
public sealed record ServerEventEnvelope(
    string Kind,
    ServerSnapshotDto? Snapshot = null,
    string? RunId = null,
    IReadOnlyList<LogLineDto>? Lines = null,
    RunRecordDto? Run = null,
    string? Message = null,
    string? AlertKind = null,
    string? Channel = null,
    string? Name = null,
    string? Provider = null,
    bool? Ok = null,
    string? Detail = null,
    DateTimeOffset? OccurredAt = null,
    string? OwnerId = null);

public sealed record ScriptRunRequestDto(
    string SourceKind,
    string? ProjectPath,
    string? ScriptPath,
    string? EntryName,
    string? Content,
    string[]? Args);

public sealed record RunAcceptedDto(string RunId, string State);

public sealed record RunRecordDto(
    string RunId,
    string? Name,
    string? Source,
    string SourceKind,
    string Status,
    string? ErrorCode,
    string? ErrorNode,
    long ElapsedMs,
    string Cleanup,
    string? DiagnosticPath,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

public sealed record RunListDto(IReadOnlyList<RunRecordDto> Runs);

public sealed record PortsDto(IReadOnlyList<string> Ports);

public sealed record ConnectMcuRequest(string Endpoint);

public sealed record DeviceCommandRequest(
    string Op,
    string? Text = null,
    int? Index = null,
    int? Value = null,
    byte[]? Bytes = null,
    string? Mode = null,
    string? SessionId = null,
    string? Key = null,
    int? Duration = null,
    int? X = null,
    int? Y = null);

public sealed record DeviceCommandResultDto(bool Ok, int? Value = null, string? Text = null);

public static class McuProtocol
{
    /// <summary>离线烧录协议要求的最低固件版本；更高版本按向后兼容处理。</summary>
    public const byte FlashVersion = 0x45;
}

public sealed record CaptureSourceDto(string SourceId, string Name, string Backend, string DisplayKey);

public sealed record CaptureSourcesDto(IReadOnlyList<CaptureSourceDto> Sources);

public sealed record CaptureCropDto(int X, int Y, int Width, int Height);

public sealed record CaptureNormalizationDto(CaptureCropDto? Crop = null, int Rotation = 0, string? Interpolation = null);

public sealed record CaptureConnectRequest(string SourceId, string? Backend, CaptureNormalizationDto? Normalization = null);

public sealed record PadSessionRequest(string? SourceId);

public sealed record PadSessionDto(string SessionId, string WsUrl);

public sealed record AlertsStreamDto(string WsUrl);

public sealed record AudioDeviceDto(string DeviceId, string Name);

public sealed record AudioDevicesDto(IReadOnlyList<AudioDeviceDto> Devices);

public sealed record AudioConnectRequest(string DeviceId, int? SampleRate = null);

public sealed record AudioRecognizeRequest(string Mode, string? LabelName = null, double? SampleSeconds = null,
    byte[]? TemplatePcm = null, int? TemplateSampleRate = null, int? Threshold = null);

public sealed record AudioRecognizeResultDto(int Score, string? LabelName = null, int FrameCount = 0, double SampleSeconds = 0);

public sealed record AudioLabelItemDto(string Name, string MetadataPath);

public sealed record AudioLabelsDto(IReadOnlyList<AudioLabelItemDto> Labels);

/// <summary>识别 ROI（相对源图像坐标；Width/Height &lt;= 0 表示取到边界）。</summary>
public sealed record RecognizeRoiDto(int X, int Y, int Width, int Height);

/// <summary>
/// 服务端识别请求。type: template-match（标签模板匹配）| ocr（文字识别）| crop（区域裁剪）。
/// 不传 imageBase64 时直接取服务端最新帧，客户端无需上传全分辨率画面。
/// </summary>
public sealed record RecognizeRequestDto(
    string Type,
    string? LabelJson = null,
    string? LabelName = null,
    string? ImageBase64 = null,
    RecognizeRoiDto? Roi = null,
    string? Language = null,
    bool IncludeRoiPng = false);

/// <summary>识别结果；各字段按 type 填充，未用字段为 null 且不序列化。</summary>
public sealed record RecognizeResultDto(
    string Type,
    double? Match = null,
    int? MatchInteger = null,
    int[]? Box = null,
    string? Route = null,
    string? Text = null,
    int? Confidence = null,
    string? RoiPng = null,
    long? FrameId = null,
    long? SourceEpoch = null,
    string? Backend = null);

public sealed record OptionsPatch(string? OcrProfile);

public sealed record PadReportDto(int Button, int Hat, int Lx, int Ly, int Rx, int Ry);

/// <summary>pad WebSocket 帧。Type: key / direction / hat / report / reset / cmd / keepalive。</summary>
public sealed record PadFrameDto(
    string Type,
    int? KeyCode = null,
    bool? Down = null,
    string? Side = null,
    string? Direction = null,
    PadReportDto? Report = null,
    string? OwnerId = null,
    string? Cmd = null,
    int? ChunkSeq = null,
    byte[]? Bytes = null,
    string? SessionId = null,
    string? Key = null,
    int? Duration = null,
    int? TotalChunks = null,
    int? X = null,
    int? Y = null);

/// <summary>pad WebSocket 下行命令/错误回执（非手柄输入帧）。</summary>
public sealed record PadCommandResultDto(
    string Type,
    string? Cmd = null,
    string? Message = null,
    bool? Ok = null,
    string? SessionId = null,
    int? Value = null);

/// <summary>告警配置（server 所有）；字段名与 server <c>alert.json</c> 一致。</summary>
public sealed record AlertConfigDto(
    [property: JsonPropertyName("schema_version")] int SchemaVersion = 1,
    [property: JsonPropertyName("timeout")] int Timeout = 10,
    [property: JsonPropertyName("alerts")] IReadOnlyList<AlertChannelDto>? Alerts = null,
    [property: JsonPropertyName("load_error")] string? LoadError = null);

/// <summary>单个告警通道（webhook / qq）。QQ 明文 secret 仅在保存请求中可提供，读取时不回传。</summary>
public sealed record AlertChannelDto(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("provider")] string? Provider = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("enable")] bool Enable = false,
    [property: JsonPropertyName("method")] string? Method = null,
    [property: JsonPropertyName("url")] string? Url = null,
    [property: JsonPropertyName("token")] string? Token = null,
    [property: JsonPropertyName("headers")] Dictionary<string, string>? Headers = null,
    [property: JsonPropertyName("body")] string? Body = null,
    [property: JsonPropertyName("variables")] Dictionary<string, string>? Variables = null,
    [property: JsonPropertyName("qq")] AlertQqSettingsDto? Qq = null);

/// <summary>QQ 告警通道设置（敏感明文字段不回传）。</summary>
public sealed record AlertQqSettingsDto(
    [property: JsonPropertyName("app_id")] string? AppId = null,
    [property: JsonPropertyName("secret")] string? Secret = null,
    [property: JsonPropertyName("protected_secret")] string? ProtectedSecret = null,
    [property: JsonPropertyName("remember_secret")] bool RememberSecret = false,
    [property: JsonPropertyName("user_openid")] string? UserOpenId = null,
    [property: JsonPropertyName("group_openid")] string? GroupOpenId = null,
    [property: JsonPropertyName("user_enabled")] bool UserEnabled = true,
    [property: JsonPropertyName("group_enabled")] bool GroupEnabled = false,
    [property: JsonPropertyName("attach_image")] bool AttachImage = true,
    [property: JsonPropertyName("enabled")] bool Enabled = false,
    [property: JsonPropertyName("verified")] bool Verified = false,
    [property: JsonPropertyName("hasSecret")] bool HasSecret = false,
    [property: JsonPropertyName("load_error")] string? LoadError = null);

/// <summary>告警测试发送请求；channel 为空表示测试所有已启用通道；ChannelConfig 非空时测试未保存的草稿通道。</summary>
public sealed record AlertTestRequest(
    string? Message = null,
    string? Title = null,
    string? Channel = null,
    AlertChannelDto? ChannelConfig = null);

/// <summary>QQ 机器人凭据验证请求（草稿配置，不持久化）；Secret 为空时可凭 ChannelId 使用 server 已保存的密钥。</summary>
public sealed record AlertQqVerifyRequest(string AppId, string Secret, string? ChannelId = null);

public sealed record AlertQqVerifyResult(bool Verified);

/// <summary>QQ 绑定请求；TargetKind 为 user | group；Secret 为空时可凭 ChannelId 使用 server 已保存的密钥。</summary>
public sealed record AlertQqBindRequest(string AppId, string Secret, string TargetKind, string? ChannelId = null);

/// <summary>QQ 绑定操作状态；State 为 running | succeeded | failed | cancelled。</summary>
public sealed record AlertQqBindStatusDto(
    string OperationId,
    string TargetKind,
    string State,
    string? Code = null,
    int Seconds = 0,
    string? OpenId = null,
    string? Message = null,
    string? Error = null);

public sealed record AlertChannelResultDto(
    string Channel,
    string Name,
    string Provider,
    bool Ok,
    string Message,
    string? Detail = null);

public sealed record AlertTestResultDto(
    bool Ok,
    IReadOnlyList<AlertChannelResultDto> Results,
    string? Detail = null);

/// <summary>服务端 ECS 片段求值请求（供 AI eval_ecs 工具使用；能力由 server 装配，无 Pad）。</summary>
public sealed record EvalRequestDto(string Code);

/// <summary>服务端 ECS 片段求值结果；Text 为 PRINT 输出或错误文案。</summary>
public sealed record EvalResultDto(bool Ok, string Text);