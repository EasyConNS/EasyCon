#nullable enable

namespace EasyCon.Protocol;

/// <summary>v1 API 路由常量；客户端与服务端共用，改路径先改 docs/ServerArchitecture.md。</summary>
public static class ApiRoutes
{
    public const string Prefix = "/api/v1";
    public const string Health = "/api/v1/health";
    public const string Snapshot = "/api/v1/snapshot";
    public const string Events = "/api/v1/events";
    public const string McuPorts = "/api/v1/devices/mcu/ports";
    public const string McuConnect = "/api/v1/devices/mcu/connect";
    public const string McuDisconnect = "/api/v1/devices/mcu/disconnect";
    public const string McuCommand = "/api/v1/devices/mcu/command";
    public const string McuDebug = "/api/v1/devices/mcu/debug";
    public const string CaptureSources = "/api/v1/capture/sources";
    public const string CaptureConnect = "/api/v1/capture/connect";
    public const string CaptureDisconnect = "/api/v1/capture/disconnect";
    public const string CaptureStream = "/api/v1/capture/stream";
    public const string Recognize = "/api/v1/recognize";
    public const string Eval = "/api/v1/eval";
    public const string Runs = "/api/v1/runs";
    public const string RunsCurrent = "/api/v1/runs/current";
    public const string Options = "/api/v1/options";
    public const string AlertsConfig = "/api/v1/alerts/config";
    public const string AlertsTest = "/api/v1/alerts/test";
    public const string AlertsQqVerify = "/api/v1/alerts/qq/verify";
    public const string AlertsQqBind = "/api/v1/alerts/qq/bind";
    public const string PadSessions = "/api/v1/pad/sessions";
    public const string Leases = "/api/v1/leases";
    public const string AudioDevices = "/api/v1/audio/devices";
    public const string AudioConnect = "/api/v1/audio/connect";
    public const string AudioDisconnect = "/api/v1/audio/disconnect";
    public const string AudioStream = "/api/v1/audio/stream";
    public const string AudioRecognize = "/api/v1/audio/recognize";
    public const string AudioLabels = "/api/v1/audio/labels";
    public const string AlertsStream = "/api/v1/alerts/stream";
    public const string Shutdown = "/api/v1/shutdown";
    public const string Mcp = "/mcp";

    public static string LeasePath(string ownerId) => $"{Leases}/{Uri.EscapeDataString(ownerId)}";

    public static string PadSessionPath(string sessionId) => $"{PadSessions}/{Uri.EscapeDataString(sessionId)}";

    public static string PadSessionWsPath(string sessionId) => $"{PadSessions}/{Uri.EscapeDataString(sessionId)}/ws";

    public static string AlertsStreamWsPath(string streamId) => $"{AlertsStream}/{Uri.EscapeDataString(streamId)}/ws";

    public static bool IsPadSessionWsPath(string path, out string sessionId)
    {
        sessionId = string.Empty;
        if (!path.StartsWith(PadSessions + "/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
            return false;
        string middle = path[(PadSessions.Length + 1)..^3];
        if (middle.Length == 0 || middle.Contains('/'))
            return false;
        sessionId = Uri.UnescapeDataString(middle);
        return true;
    }

    public static bool IsAlertsStreamWsPath(string path, out string streamId)
    {
        streamId = string.Empty;
        if (!path.StartsWith(AlertsStream + "/", StringComparison.OrdinalIgnoreCase) ||
            !path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
            return false;
        string middle = path[(AlertsStream.Length + 1)..^3];
        if (middle.Length == 0 || middle.Contains('/'))
            return false;
        streamId = Uri.UnescapeDataString(middle);
        return true;
    }
}

/// <summary>稳定错误码（程序逻辑只用 code；message 是 UI 展示文案）。</summary>
public static class ApiErrorCodes
{
    public const string InvalidRequest = "invalid-request";
    public const string InvalidSource = "invalid-source";
    public const string SourceBoth = "source-both";
    public const string RunBusy = "run-busy";
    public const string RunNotFound = "run-not-found";
    public const string PadSessionNotFound = "session-not-found";
    public const string DeviceBusy = "device-busy";
    public const string NotConnected = "not-connected";
    public const string CapabilityMissing = "capability-missing";
    public const string CaptureBusy = "capture-busy";
    public const string CaptureNotFound = "capture-not-found";
    public const string AudioBusy = "audio-busy";
    public const string AudioNotFound = "audio-not-found";
    public const string OwnerMissing = "owner-missing";
    public const string OwnerExpired = "owner-expired";
    public const string OwnerMismatch = "owner-mismatch";
    public const string Unsupported = "unsupported";
    public const string Unauthorized = "unauthorized";
    public const string Internal = "internal";
}

/// <summary>协议 JSON 选项：camelCase、UTF-8、ISO-8601 UTC。</summary>
public static class ApiJson
{
    public static System.Text.Json.JsonSerializerOptions Options { get; } = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}