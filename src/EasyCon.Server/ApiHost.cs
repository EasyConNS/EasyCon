#nullable enable

using EasyCon.Capture;
using EasyCon.Core.LLM.Agent.Mcp;
using EasyCon.Core.LLM.Agent.Tools;
using EasyCon.Core.Scripting;
using EasyCon.Protocol;
using OpenCvSharp;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace EasyCon.Server;

/// <summary>
/// v1 HTTP 宿主：loopback HttpListener，承载 REST（/api/v1）、SSE（/api/v1/events）、
/// 采集帧流（/api/v1/capture/stream：仅 WebSocket 升级且按 owner 会话提供原始像素）、pad WebSocket（/api/v1/pad/sessions/{id}/ws）、
/// 告警 WebSocket（/api/v1/alerts/stream/{id}/ws）、音频流（/api/v1/audio/stream）与同端口 MCP（/mcp）。
/// 所有错误统一为 <see cref="ApiErrorEnvelope"/>。
/// </summary>
public sealed class ApiHost : IAsyncDisposable
{
    private const long MaxBodyBytes = 4 * 1024 * 1024;
    private const string RootPageHtml = """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>伊机控</title>
          <style>
            body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: #0f172a; color: #e2e8f0; font-family: system-ui, -apple-system, "Segoe UI", sans-serif; }
            main { text-align: center; padding: 32px; }
            h1 { margin: 0 0 12px; font-size: 28px; font-weight: 600; }
            p { margin: 0; color: #94a3b8; }
          </style>
        </head>
        <body>
          <main>
            <h1>伊机控运行中</h1>
            <p>EasyCon 后台服务正在运行。</p>
          </main>
        </body>
        </html>
        """;
    private readonly ServerRuntime _runtime;
    private int _port;
    private readonly McpEndpoint _mcp;
    private readonly ApiAuthGate _auth;
    private readonly Action? _shutdownRequested;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public string BaseUrl => $"http://127.0.0.1:{_port}";
    public int Port => _port;

    /// <param name="token">请求鉴权 token；为空时用写死的 <see cref="ApiAuth.DefaultToken"/>（不读环境变量）。</param>
    /// <param name="protectedPathPrefixes">纳入鉴权的路径前缀；为空时用 <see cref="ApiAuthGate.DefaultProtectedPathPrefixes"/>。</param>
    /// <param name="mcpRequiresAuth">/mcp 是否纳入鉴权；默认不校验。</param>
    public ApiHost(
        ServerRuntime runtime,
        int port,
        bool mcpAllowDangerous = false,
        Action? shutdownRequested = null,
        string? token = null,
        IReadOnlyList<string>? protectedPathPrefixes = null,
        bool mcpRequiresAuth = ApiAuthGate.McpRequiresAuthByDefault)
    {
        _runtime = runtime;
        _port = port;
        _shutdownRequested = shutdownRequested;
        _auth = new ApiAuthGate(token ?? ApiAuth.DefaultToken, protectedPathPrefixes, mcpRequiresAuth);
        ToolRegistry registry = ServerMcp.BuildRegistry(runtime);
        _mcp = McpServerHost.CreateHttpEndpoint(registry, "easycon-server", runtime.Info.Version, mcpAllowDangerous);
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (_port == 0)
        {
            _port = FindFreePort();
        }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new HttpListener();
        // HttpListener 按前缀主机名匹配请求的 Host 头：只注册 127.0.0.1 时，
        // http://localhost:port 的请求会因 Host=localhost 不匹配而返回 404。
        // 同时注册 localhost 前缀（并绑定 IPv6 回环），两种写法都可用，仍仅限回环。
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private static int FindFreePort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        HttpListener listener = _listener!;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (HttpListenerException) when (ct.IsCancellationRequested) { return; }
            catch (HttpListenerException) { continue; }
            _ = Task.Run(() => HandleSafeAsync(ctx, ct), CancellationToken.None);
        }
    }

    private async Task HandleSafeAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        bool closeResponse = true;
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            string method = ctx.Request.HttpMethod;
            // 鉴权闸门：在任何路由/端点处理之前统一校验（SSE 与 WebSocket 握手同样适用）。
            if (_auth.RequiresAuth(path) && !_auth.IsAuthorized(ctx.Request.Headers[ApiAuth.HeaderName]))
            {
                try { ctx.Response.Headers["WWW-Authenticate"] = ApiAuth.Scheme; } catch { }
                WriteError(ctx, 401, ApiErrorCodes.Unauthorized, "缺少或无效的鉴权头");
                return;
            }
            if (path == ApiRoutes.Mcp || path.StartsWith(ApiRoutes.Mcp + "/", StringComparison.Ordinal))
            {
                closeResponse = false;
                await _mcp.HandleAsync(ctx, ct).ConfigureAwait(false);
                return;
            }

            // owner 租约闸门：Bearer 鉴权之后、SSE/WS 提前分支之前统一校验。
            string ownerHeader = ctx.Request.Headers[ApiAuth.OwnerHeaderName] ?? "";
            string? ownerId = null;
            if (method == "DELETE" && IsLeaseItemPath(path, out string? pathOwner))
            {
                if (ownerHeader.Length > 0)
                {
                    if (!TryRequireActiveOwner(ctx, ownerHeader, out ownerId))
                        return;
                    if (!string.Equals(ownerId, pathOwner, StringComparison.Ordinal))
                    {
                        WriteError(ctx, 403, ApiErrorCodes.OwnerMismatch, "只能释放与当前 owner 请求头一致的租约");
                        return;
                    }
                }
            }
            else if (_auth.RequiresOwner(path, method))
            {
                if (!TryRequireActiveOwner(ctx, ownerHeader, out ownerId))
                    return;
            }
            else if (method == "POST" && IsRunStopPath(path) && !string.IsNullOrWhiteSpace(ownerHeader))
            {
                if (!TryRequireActiveOwner(ctx, ownerHeader, out ownerId))
                    return;
                string? runOwner = _runtime.Scripts.Snapshot.OwnerId;
                if (!string.IsNullOrEmpty(runOwner) && !string.Equals(runOwner, ownerId, StringComparison.Ordinal))
                {
                    WriteError(ctx, 403, ApiErrorCodes.OwnerMismatch, "脚本由其他 owner 运行中，当前 owner 无权停止");
                    return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(ownerHeader) && _runtime.Leases.Touch(ownerHeader))
            {
                ownerId = ownerHeader;
            }

            if (path == ApiRoutes.Events)
            {
                await HandleSseAsync(ctx, ownerId, ct).ConfigureAwait(false);
                return;
            }
            if (path == ApiRoutes.CaptureStream)
            {
                if (!_runtime.TryGetOwnerCaptureSession(ownerId!, out CaptureSession ownerCapture))
                    throw new ApiException(409, ApiErrorCodes.NotConnected, "当前 owner 未连接采集设备，无法拉取视频流");
                if (ctx.Request.IsWebSocketRequest)
                    await HandleCaptureRawWebSocketAsync(ctx, ownerCapture, ct).ConfigureAwait(false);
                else
                    WriteJson(ctx, 200, new { ok = true, message = "capture/stream 仅通过 WebSocket 升级提供当前 owner 的原始帧流。" });
                return;
            }
            if (path == ApiRoutes.AudioStream)
            {
                await HandleAudioStreamAsync(ctx, ct).ConfigureAwait(false);
                return;
            }
            string padPrefix = ApiRoutes.PadSessions + "/";
            if (path.StartsWith(padPrefix, StringComparison.Ordinal) && path.EndsWith("/ws", StringComparison.Ordinal))
            {
                await HandlePadWebSocketAsync(ctx, path, ownerId!, ct).ConfigureAwait(false);
                return;
            }
            if (ApiRoutes.IsAlertsStreamWsPath(path, out string alertsStreamId))
            {
                await HandleAlertsStreamWebSocketAsync(ctx, alertsStreamId, ownerId!, ct).ConfigureAwait(false);
                return;
            }
            await DispatchAsync(ctx, path, ownerId, ct).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            WriteError(ctx, ex.StatusCode, ex.ErrorCode, ex.Message, ex.Details);
        }
        catch (JsonException)
        {
            WriteError(ctx, 400, ApiErrorCodes.InvalidRequest, "请求 JSON 无效");
        }
        catch (OperationCanceledException)
        {
            // 请求被取消/服务关闭
        }
        catch (Exception ex)
        {
            _runtime.Log.AddLog($"[Server] {ctx.Request.HttpMethod} {ctx.Request.Url?.AbsolutePath}: {ex.Message}");
            try { WriteError(ctx, 500, ApiErrorCodes.Internal, ex.Message); } catch { }
        }
        finally
        {
            if (closeResponse)
            {
                try { ctx.Response.Close(); } catch { }
            }
        }
    }

    private static bool IsLeaseItemPath(string path, out string? ownerId)
    {
        string prefix = ApiRoutes.Leases + "/";
        if (path.StartsWith(prefix, StringComparison.Ordinal))
        {
            string tail = path[prefix.Length..];
            if (tail.Length > 0 && !tail.Contains('/'))
            {
                ownerId = Uri.UnescapeDataString(tail);
                return true;
            }
        }
        ownerId = null;
        return false;
    }

    private static bool IsRunStopPath(string path)
    {
        string prefix = ApiRoutes.Runs + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal)
            && path.EndsWith("/stop", StringComparison.Ordinal)
            && path.Length > prefix.Length + "/stop".Length;
    }

    private bool TryRequireActiveOwner(HttpListenerContext ctx, string ownerHeader, out string? ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerHeader))
        {
            WriteError(ctx, 409, ApiErrorCodes.OwnerMissing, $"缺少 {ApiAuth.OwnerHeaderName} 请求头，请先获取 owner 租约");
            ownerId = null;
            return false;
        }
        if (!_runtime.Leases.Touch(ownerHeader))
        {
            WriteError(ctx, 409, ApiErrorCodes.OwnerExpired, "owner 租约不存在或已过期，请重新获取租约");
            ownerId = null;
            return false;
        }
        ownerId = ownerHeader;
        return true;
    }

    private async Task DispatchAsync(HttpListenerContext ctx, string path, string? ownerId, CancellationToken ct)
    {
        string method = ctx.Request.HttpMethod;
        if (method == "GET" && path == "/")
        {
            WriteHtml(ctx, 200, RootPageHtml);
            return;
        }
        if (method == "GET" && path == ApiRoutes.Health)
        {
            ServerInfoDto info = _runtime.Info;
            WriteJson(ctx, 200, new HealthResponse(true, "easycon", info.Version, info.ApiVersion, info.Id, info.StartedAt, SupportsOwner: true));
            return;
        }
        if (method == "POST" && path == ApiRoutes.Leases)
        {
            string body = await ReadBodyAsync(ctx, ct).ConfigureAwait(false);
            LeaseAcquireRequest request = string.IsNullOrWhiteSpace(body)
                ? new LeaseAcquireRequest()
                : JsonSerializer.Deserialize<LeaseAcquireRequest>(body, ApiJson.Options) ?? new LeaseAcquireRequest();
            if (!_runtime.Leases.TryAcquire(request.Reuse, out LeaseDto lease, out string? errorCode))
            {
                WriteError(ctx, 409, errorCode ?? ApiErrorCodes.OwnerExpired, "指定的 owner 租约不存在或已过期");
                return;
            }
            WriteJson(ctx, 200, _runtime.GetLease(lease.OwnerId) ?? lease);
            return;
        }
        if (method == "GET" && path == ApiRoutes.Leases)
        {
            WriteJson(ctx, 200, new LeaseListDto(_runtime.ActiveLeases()));
            return;
        }
        if (method == "DELETE" && IsLeaseItemPath(path, out string? releaseOwner))
        {
            _runtime.Leases.Release(releaseOwner!);
            WriteJson(ctx, 200, new OkResponse());
            return;
        }
        if (method == "GET" && path == ApiRoutes.Snapshot)
        {
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "GET" && path == ApiRoutes.McuPorts)
        {
            WriteJson(ctx, 200, new PortsDto(_runtime.GetOwnerMcu(ownerId!).GetPorts()));
            return;
        }
        if (method == "POST" && path == ApiRoutes.McuConnect)
        {
            ConnectMcuRequest request = await ReadJsonAsync<ConnectMcuRequest>(ctx, ct).ConfigureAwait(false);
            _runtime.ConnectMcuForOwner(ownerId!, request, ct);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.McuDisconnect)
        {
            _runtime.DisconnectMcuForOwner(ownerId!);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.McuCommand)
        {
            DeviceCommandRequest request = await ReadJsonAsync<DeviceCommandRequest>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 200, await _runtime.ExecuteMcuCommandForOwner(ownerId!, request, ct).ConfigureAwait(false));
            return;
        }
        if (method == "PUT" && path == ApiRoutes.McuDebug)
        {
            using JsonDocument document = await ReadJsonDocumentAsync(ctx, ct).ConfigureAwait(false);
            bool enabled = document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("enabled", out JsonElement value)
                && value.ValueKind == JsonValueKind.True;
            _runtime.GetOwnerMcu(ownerId!).SetDebug(enabled);
            WriteJson(ctx, 200, new OkResponse());
            return;
        }
        if (method == "GET" && path == ApiRoutes.CaptureSources)
        {
            string? backend = ctx.Request.QueryString["backend"];
            WriteJson(ctx, 200, new CaptureSourcesDto(_runtime.GetCaptureSources(ownerId!, string.IsNullOrWhiteSpace(backend) ? null : backend)));
            return;
        }
        if (method == "POST" && path == ApiRoutes.CaptureConnect)
        {
            CaptureConnectRequest request = await ReadJsonAsync<CaptureConnectRequest>(ctx, ct).ConfigureAwait(false);
            _runtime.ConnectCaptureForOwner(ownerId!, request);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.CaptureDisconnect)
        {
            _runtime.DisconnectCaptureForOwner(ownerId!);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.Recognize)
        {
            RecognizeRequestDto request = await ReadJsonAsync<RecognizeRequestDto>(ctx, ct).ConfigureAwait(false);
            RecognizeResultDto result = await _runtime.Recognition.RecognizeAsync(request, _runtime.GetOwnerCaptureHub(ownerId), ct).ConfigureAwait(false);
            WriteJson(ctx, 200, result);
            return;
        }
        if (method == "POST" && path == ApiRoutes.Eval)
        {
            EvalRequestDto request = await ReadJsonAsync<EvalRequestDto>(ctx, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(request.Code))
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, "缺少 code");
            ToolResult result = await EvalEcsRuntime.ExecuteAsync(
                request.Code,
                _runtime.GetOwnerCaptureSource(ownerId),
                _runtime.Recognition.GetOcr(),
                ct).ConfigureAwait(false);
            WriteJson(ctx, 200, new EvalResultDto(result.Status == ToolResultStatus.Success, result.Content));
            return;
        }
        if (method == "POST" && path == ApiRoutes.Runs)
        {
            ScriptRunRequestDto request = await ReadJsonAsync<ScriptRunRequestDto>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 202, _runtime.StartRun(request, ownerId));
            return;
        }
        if (method == "GET" && path == ApiRoutes.RunsCurrent)
        {
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId).Script);
            return;
        }
        if (method == "GET" && path == ApiRoutes.Runs)
        {
            int limit = 20;
            string? limitText = ctx.Request.QueryString["limit"];
            if (!string.IsNullOrWhiteSpace(limitText) && int.TryParse(limitText, out int parsed) && parsed > 0)
                limit = Math.Min(parsed, 200);
            RunRecordDto[] runs = [.. _runtime.GetRuns().Runs.Reverse().Take(limit)];
            WriteJson(ctx, 200, new RunListDto(runs));
            return;
        }
        if (path.StartsWith(ApiRoutes.Runs + "/", StringComparison.Ordinal))
        {
            string tail = path[(ApiRoutes.Runs.Length + 1)..];
            if (method == "POST" && tail.EndsWith("/stop", StringComparison.Ordinal))
            {
                string runId = tail[..^"/stop".Length];
                if (string.IsNullOrEmpty(runId)) throw new ApiException(404, ApiErrorCodes.RunNotFound, "找不到指定的运行");
                if (!string.IsNullOrEmpty(ownerId))
                {
                    string? runOwner = _runtime.Scripts.Snapshot.OwnerId;
                    if (!string.IsNullOrEmpty(runOwner) && runOwner != ownerId)
                        throw new ApiException(403, ApiErrorCodes.OwnerMismatch, "脚本由其他 owner 运行中，当前 owner 无权停止");
                }
                string? current = _runtime.Scripts.Snapshot.RunId;
                if (current == runId)
                {
                    _runtime.StopRun(runId);
                    WriteJson(ctx, 200, _runtime.Snapshot(ownerId).Script);
                    return;
                }
                bool known = _runtime.GetRuns().Runs.Any(run => run.RunId == runId);
                if (!known) throw new ApiException(404, ApiErrorCodes.RunNotFound, $"找不到运行: {runId}");
                WriteJson(ctx, 200, _runtime.Snapshot(ownerId).Script);
                return;
            }
            if (method == "GET" && tail.Length > 0 && !tail.Contains('/'))
            {
                RunRecordDto? record = _runtime.GetRuns().Runs.LastOrDefault(run => run.RunId == tail);
                if (record == null) throw new ApiException(404, ApiErrorCodes.RunNotFound, $"找不到运行: {tail}");
                WriteJson(ctx, 200, record);
                return;
            }
        }
        if (method == "GET" && path == ApiRoutes.Options)
        {
            WriteJson(ctx, 200, _runtime.Options());
            return;
        }
        if (method == "PATCH" && path == ApiRoutes.Options)
        {
            using JsonDocument document = await ReadJsonDocumentAsync(ctx, ct).ConfigureAwait(false);
            ValidateOptionFields(document.RootElement);
            OptionsPatch patch = document.RootElement.Deserialize<OptionsPatch>(ApiJson.Options) ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体必须是 JSON 对象");
            WriteJson(ctx, 200, _runtime.PatchOptions(patch));
            return;
        }
        if (method == "GET" && path == ApiRoutes.AlertsConfig)
        {
            WriteJson(ctx, 200, _runtime.Alerts.GetConfig());
            return;
        }
        if (method == "PUT" && path == ApiRoutes.AlertsConfig)
        {
            AlertConfigDto request = await ReadJsonAsync<AlertConfigDto>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 200, _runtime.Alerts.SaveConfig(request));
            return;
        }
        if (method == "POST" && path == ApiRoutes.AlertsTest)
        {
            string body = await ReadBodyAsync(ctx, ct).ConfigureAwait(false);
            AlertTestRequest request = new();
            if (!string.IsNullOrWhiteSpace(body))
                request = JsonSerializer.Deserialize<AlertTestRequest>(body, ApiJson.Options) ?? new AlertTestRequest();
            WriteJson(ctx, 200, await _runtime.Alerts.TestAsync(request, ct).ConfigureAwait(false));
            return;
        }
        if (method == "POST" && path == ApiRoutes.AlertsQqVerify)
        {
            AlertQqVerifyRequest request = await ReadJsonAsync<AlertQqVerifyRequest>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 200, await _runtime.Alerts.VerifyQqAsync(request, ct).ConfigureAwait(false));
            return;
        }
        if (method == "POST" && path == ApiRoutes.AlertsQqBind)
        {
            AlertQqBindRequest request = await ReadJsonAsync<AlertQqBindRequest>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 200, _runtime.Alerts.StartQqBind(request));
            return;
        }
        if (path.StartsWith(ApiRoutes.AlertsQqBind + "/", StringComparison.Ordinal))
        {
            string tail = path[(ApiRoutes.AlertsQqBind.Length + 1)..];
            if (method == "GET" && tail.Length > 0 && !tail.Contains('/'))
            {
                WriteJson(ctx, 200, _runtime.Alerts.GetQqBind(tail));
                return;
            }
            if (method == "POST" && tail.EndsWith("/cancel", StringComparison.Ordinal))
            {
                string id = tail[..^"/cancel".Length];
                if (id.Length == 0) throw new ApiException(404, ApiErrorCodes.InvalidRequest, "找不到 QQ 绑定操作");
                _runtime.Alerts.CancelQqBind(id);
                WriteJson(ctx, 200, new OkResponse());
                return;
            }
        }
        if (method == "GET" && path == ApiRoutes.AudioDevices)
        {
            WriteJson(ctx, 200, _runtime.Audio.GetDevices());
            return;
        }
        if (method == "POST" && path == ApiRoutes.AudioConnect)
        {
            AudioConnectRequest request = await ReadJsonAsync<AudioConnectRequest>(ctx, ct).ConfigureAwait(false);
            _runtime.Audio.Connect(request.DeviceId, request.SampleRate, ct);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.AudioDisconnect)
        {
            await _runtime.Audio.DisconnectAsync(ct).ConfigureAwait(false);
            WriteJson(ctx, 200, _runtime.Snapshot(ownerId));
            return;
        }
        if (method == "POST" && path == ApiRoutes.AudioRecognize)
        {
            AudioRecognizeRequest request = await ReadJsonAsync<AudioRecognizeRequest>(ctx, ct).ConfigureAwait(false);
            WriteJson(ctx, 200, await _runtime.Audio.RecognizeAsync(request, ct).ConfigureAwait(false));
            return;
        }
        if (method == "GET" && path == ApiRoutes.AudioLabels)
        {
            WriteJson(ctx, 200, _runtime.Audio.GetLabels());
            return;
        }
        if (method == "POST" && path == ApiRoutes.AlertsStream)
        {
            WriteJson(ctx, 200, _runtime.CreateAlertsStream(ownerId!, _port));
            return;
        }
        if (method == "POST" && path == ApiRoutes.PadSessions)
        {
            PadSessionRequest? request = null;
            string body = await ReadBodyAsync(ctx, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
                request = JsonSerializer.Deserialize<PadSessionRequest>(body, ApiJson.Options);
            WriteJson(ctx, 200, _runtime.Pad.Create(request, ownerId!));
            return;
        }
        if (path.StartsWith(ApiRoutes.PadSessions + "/", StringComparison.Ordinal))
        {
            string tail = path[(ApiRoutes.PadSessions.Length + 1)..];
            if (tail.EndsWith("/ws", StringComparison.Ordinal)) return;
            if (method == "DELETE" && tail.Length > 0 && !tail.Contains('/'))
            {
                if (_runtime.Pad.TryGetOwner(tail, out string sessionOwner)
                    && !string.IsNullOrEmpty(sessionOwner) && sessionOwner != ownerId)
                    throw new ApiException(403, ApiErrorCodes.OwnerMismatch, "该手柄会话属于其他 owner");
                _runtime.Pad.Remove(tail);
                WriteJson(ctx, 200, new OkResponse());
                return;
            }
        }
        if (method == "POST" && path == ApiRoutes.Shutdown)
        {
            WriteJson(ctx, 200, new OkResponse());
            _shutdownRequested?.Invoke();
            return;
        }
        throw new ApiException(404, ApiErrorCodes.InvalidRequest, $"未知路由: {method} {path}");
    }

    private static void ValidateOptionFields(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体必须是 JSON 对象");
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Name.Equals("ocrProfile", StringComparison.OrdinalIgnoreCase))
                continue;
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"未知字段: {property.Name}");
        }
    }

    private async Task HandleSseAsync(HttpListenerContext ctx, string? ownerId, CancellationToken ct)
    {
        long? lastEventId = null;
        string? header = ctx.Request.Headers["Last-Event-ID"];
        if (!string.IsNullOrWhiteSpace(header) && long.TryParse(header, out long parsedHeader))
            lastEventId = parsedHeader;
        else if (!string.IsNullOrWhiteSpace(ctx.Request.QueryString["lastEventId"]) && long.TryParse(ctx.Request.QueryString["lastEventId"], out long parsedQuery))
            lastEventId = parsedQuery;

        SseSubscription subscription = _runtime.Events.OpenSse(lastEventId, ownerId);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            ctx.Response.KeepAlive = true;
            ctx.Response.SendChunked = true;
            Stream output = ctx.Response.OutputStream;
            if (subscription.NeedsSnapshot)
            {
                string snapshotJson = JsonSerializer.Serialize(new ServerEventEnvelope("state", Snapshot: _runtime.Snapshot(ownerId), OwnerId: string.IsNullOrEmpty(ownerId) ? null : ownerId), ApiJson.Options);
                await WriteFrameAsync(output, $"event: state\ndata: {snapshotJson}\n\n", linked.Token).ConfigureAwait(false);
            }
            foreach (string frame in subscription.Replay)
                await WriteFrameAsync(output, frame, linked.Token).ConfigureAwait(false);
            while (!linked.Token.IsCancellationRequested)
            {
                string frame = await subscription.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
                await WriteFrameAsync(output, frame, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        catch (IOException) { }
        catch (HttpListenerException) { }
        finally
        {
            _runtime.Events.Unsubscribe(subscription.Id);
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static async Task WriteFrameAsync(Stream output, string frame, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(frame);
        await output.WriteAsync(bytes, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 原始帧 WebSocket 流：仅服务当前 owner 已连接的 <paramref name="ownerSession"/>，
    /// 服务端统一归一化为 BGR3 后直接拷贝 Mat 像素（跳过 JPEG 编解码），按帧去重、~30fps 节流。线格式见 <see cref="RawFrameCodec"/>。
    /// </summary>
    private async Task HandleCaptureRawWebSocketAsync(HttpListenerContext ctx, CaptureSession ownerSession, CancellationToken ct)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        HttpListenerWebSocketContext wsContext = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
        WebSocket socket = wsContext.WebSocket;
        long lastFrameKey = long.MinValue;
        byte[]? buffer = null;
        try
        {
            while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                bool wrote = false;
                using (FrameLease? lease = ownerSession.Frames.AcquireLatest())
                {
                    if (lease != null && !lease.Mat.Empty())
                    {
                        long key = lease.Metadata.SourceEpoch * 1_000_000L + lease.Metadata.FrameId;
                        if (key != lastFrameKey)
                        {
                            lastFrameKey = key;
                            using Mat? converted = lease.Mat.Channels() == 3 ? null : ToBgr(lease.Mat);
                            Mat mat = converted ?? lease.Mat;
                            int width = mat.Width;
                            int height = mat.Height;
                            int channels = mat.Channels();
                            int rowBytes = width * channels;
                            int pixelBytes = rowBytes * height;
                            int total = RawFrameCodec.HeaderSize + pixelBytes;
                            if (buffer == null || buffer.Length != total)
                                buffer = new byte[total];
                            RawFrameCodec.WriteHeader(buffer, width, height, channels, pixelBytes,
                                lease.Metadata.FrameId, lease.Metadata.SourceEpoch);
                            long step = mat.Step();
                            for (int y = 0; y < height; y++)
                                Marshal.Copy(IntPtr.Add(mat.Data, (int)(y * step)), buffer,
                                    RawFrameCodec.HeaderSize + y * rowBytes, rowBytes);
                            await socket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Binary,
                                endOfMessage: true, linked.Token).ConfigureAwait(false);
                            wrote = true;
                        }
                    }
                }
                await Task.Delay(wrote ? 33 : 10, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "capture-stream-end", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static Mat ToBgr(Mat source)
    {
        Mat bgr = new();
        Cv2.CvtColor(source, bgr, source.Channels() == 4 ? ColorConversionCodes.BGRA2BGR : ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    private async Task HandlePadWebSocketAsync(HttpListenerContext ctx, string path, string ownerId, CancellationToken ct)
    {
        string id = Uri.UnescapeDataString(path[(ApiRoutes.PadSessions.Length + 1)..^"/ws".Length]);
        if (!_runtime.Pad.TryGetOwner(id, out string sessionOwner))
        {
            WriteError(ctx, 404, ApiErrorCodes.PadSessionNotFound, $"找不到手柄会话: {id}");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        if (!string.IsNullOrEmpty(sessionOwner) && !string.Equals(sessionOwner, ownerId, StringComparison.Ordinal))
        {
            WriteError(ctx, 403, ApiErrorCodes.OwnerMismatch, "该手柄会话属于其他 owner");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        if (!ctx.Request.IsWebSocketRequest)
        {
            WriteError(ctx, 400, ApiErrorCodes.InvalidRequest, "pad 会话需要 WebSocket 升级请求");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            HttpListenerWebSocketContext wsContext = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            await _runtime.Pad.HandleSocketAsync(id, wsContext.WebSocket, linked.Token, ownerId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task HandleAlertsStreamWebSocketAsync(HttpListenerContext ctx, string streamId, string ownerId, CancellationToken ct)
    {
        if (!_runtime.TryGetAlertsStreamOwner(streamId, out string boundOwner))
        {
            WriteError(ctx, 404, ApiErrorCodes.InvalidRequest, $"找不到告警流: {streamId}");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        if (!string.Equals(boundOwner, ownerId, StringComparison.Ordinal))
        {
            WriteError(ctx, 403, ApiErrorCodes.OwnerMismatch, "告警流属于其他 owner");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        if (!ctx.Request.IsWebSocketRequest)
        {
            WriteError(ctx, 400, ApiErrorCodes.InvalidRequest, "告警流需要 WebSocket 升级请求");
            try { ctx.Response.Close(); } catch { }
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            HttpListenerWebSocketContext wsContext = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            await _runtime.HandleAlertsStreamWebSocketAsync(streamId, wsContext.WebSocket, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task HandleAudioStreamAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        if (!ctx.Request.IsWebSocketRequest)
        {
            WriteJson(ctx, 200, new { ok = true, message = "Use WebSocket upgrade for raw PCM16 LE stream (AudioFrameCodec 64-byte header)." });
            return;
        }
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        HttpListenerWebSocketContext wsContext = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
        WebSocket socket = wsContext.WebSocket;
        System.Threading.Channels.Channel<byte[]> channel = System.Threading.Channels.Channel.CreateBounded<byte[]>(
            new System.Threading.Channels.BoundedChannelOptions(64)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        long sequence = 0;
        void OnChunk(byte[] pcm, int sampleRate, int channels, long timestampNs)
        {
            if (pcm.Length == 0) return;
            int safeChannels = Math.Max(1, channels);
            byte[] packet = new byte[AudioFrameCodec.HeaderSize + pcm.Length];
            AudioFrameCodec.WriteHeader(packet, sampleRate, safeChannels, 16, pcm.Length / (2 * safeChannels),
                pcm.Length, timestampNs, Interlocked.Increment(ref sequence));
            pcm.CopyTo(packet, AudioFrameCodec.HeaderSize);
            channel.Writer.TryWrite(packet);
        }

        _runtime.Audio.Pcm16Available += OnChunk;
        try
        {
            while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                byte[] packet = await channel.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
                await socket.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary,
                    endOfMessage: true, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        finally
        {
            _runtime.Audio.Pcm16Available -= OnChunk;
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "audio-stream-end", CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
            try { ctx.Response.Close(); } catch { }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        if (ctx.Request.ContentLength64 > MaxBodyBytes)
            throw new ApiException(413, ApiErrorCodes.InvalidRequest, "请求体过大");
        using StreamReader reader = new(ctx.Request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonDocumentAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        string body = await ReadBodyAsync(ctx, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体不能为空");
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求 JSON 无效");
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpListenerContext ctx, CancellationToken ct) where T : class
    {
        string body = await ReadBodyAsync(ctx, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体不能为空");
        T? value;
        try
        {
            value = JsonSerializer.Deserialize<T>(body, ApiJson.Options);
        }
        catch (JsonException)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求 JSON 无效");
        }
        return value ?? throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体必须是 JSON 对象");
    }

    private static void WriteHtml(HttpListenerContext ctx, int status, string html)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
    }

    private static void WriteJson(HttpListenerContext ctx, int status, object value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, ApiJson.Options);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
    }

    private static void WriteError(HttpListenerContext ctx, int status, string code, string message, IReadOnlyDictionary<string, object?>? details = null)
    {
        WriteJson(ctx, status, new ApiErrorEnvelope(new ApiError(code, message, details)));
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts?.Cancel(); } catch { }
        if (_listener is { IsListening: true })
        {
            try { _listener.Stop(); } catch { }
        }
        try { _listener?.Close(); } catch { }
        if (_acceptLoop != null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}