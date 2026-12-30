#nullable enable

using EasyCon.Protocol;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace EasyCon.Client;

/// <summary>
/// 与服务端的长连接状态机（Disconnected/Connecting/Connected/Reconnecting/Incompatible/Stopped）
/// 与全部 HTTP/SSE/MJPEG 请求入口，并负责自启 server 进程的停止/重启。事件在后台线程触发，订阅方自行切回 UI 线程。
/// </summary>
public sealed class ConnectedServer : IServerClient
{
    private readonly ServerConnectionOptions _options;
    private readonly string _token;
    private readonly HttpClient _api;
    private readonly HttpClient _stream;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<CancellationTokenSource> _runSources = [];
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    private readonly SemaphoreSlim _leaseGate = new(1, 1);
    private readonly object _gate = new();
    private Task? _loop;
    private CancellationTokenSource? _runCts;
    private Process? _process;
    private ServerSnapshotDto? _snapshot;
    private ServerConnectionState _state = ServerConnectionState.Disconnected;
    private string? _lastError;
    private string? _ownerId;
    private bool _hasAcquiredLeaseInProcess;
    private int _everConnected;
    private bool _disposed;

    public ConnectedServer(ServerConnectionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _token = options.Token ?? ApiAuth.DefaultToken;
        _ownerId = options.OwnerId;
        _api = new HttpClient { BaseAddress = options.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        _stream = new HttpClient { BaseAddress = options.BaseUri, Timeout = Timeout.InfiniteTimeSpan };
        ApplyAuthorization(_api);
        ApplyAuthorization(_stream);
        Snapshots = new SnapshotClient(this);
        Devices = new DeviceClient(this);
        Capture = new CaptureClient(this);
        Recognition = new RecognitionClient(this);
        Scripts = new ScriptRunClient(this);
        Alerts = new AlertClient(this);
        OptionsClient = new ServerOptionsClient(this);
        Pads = new PadClient(this);
        Frames = new FrameStreamAdapter(this);
    }

    public ServerConnectionOptions Options => _options;
    public Uri BaseUri => _options.BaseUri;

    public ServerConnectionState State
    {
        get { lock (_gate) { return _state; } }
    }

    public string? LastError
    {
        get { lock (_gate) { return _lastError; } }
    }

    public ServerSnapshotDto? Snapshot
    {
        get { lock (_gate) { return _snapshot; } }
    }

    public bool IsConnected => State == ServerConnectionState.Connected;

    /// <summary>当前进程内存中的租约 ownerId（首次成功获取租约前为 null 或构造参数中的初始值）。</summary>
    public string? OwnerId => _ownerId;

    public string? CurrentOwnerId => OwnerId;

    public event Action<ServerConnectionState>? StateChanged;
    public event Action<ServerSnapshotDto>? SnapshotChanged;
    public event Action<LogLineDto>? LogReceived;
    public event Action<AlertEventDto>? AlertReceived;
    public event Action<RunRecordDto>? RunReceived;
    public event Action<string?>? OwnerIdChanged;

    public ISnapshotClient Snapshots { get; }
    public IDeviceClient Devices { get; }
    public ICaptureClient Capture { get; }
    public IRecognitionClient Recognition { get; }
    public IScriptRunClient Scripts { get; }
    public IAlertClient Alerts { get; }
    public IServerOptionsClient OptionsClient { get; }
    public IPadClient Pads { get; }
    public IFrameStreamClient Frames { get; }

    /// <summary>启动后台连接循环（立即返回；状态经 <see cref="StateChanged"/> 通知）。</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loop != null && !_loop.IsCompleted) return;
            StartLoopLocked();
        }
    }

    private void StartLoopLocked()
    {
        CancellationTokenSource run = new();
        _runCts = run;
        _runSources.Add(run);
        _loop = Task.Run(() => RunAsync(run.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        bool launched = false;
        int attempt = 0;
        string? lastServerId = null;
        while (!ct.IsCancellationRequested)
        {
            bool everConnected = Volatile.Read(ref _everConnected) != 0;
            RaiseState(everConnected ? ServerConnectionState.Reconnecting : ServerConnectionState.Connecting);
            HealthResponse? health = await TryHealthAsync(ct).ConfigureAwait(false);
            if (health == null && _options.AutoLaunch && !launched)
            {
                launched = true;
                if (ServerLauncher.TryStart(_options, out Process? process, out string? launchError))
                {
                    lock (_gate) { _process = process; }
                    health = await WaitForHealthAsync(ct).ConfigureAwait(false);
                    if (health == null)
                        lock (_gate) { _lastError = "后台服务启动超时"; }
                }
                else
                {
                    lock (_gate) { _lastError = launchError; }
                }
            }
            if (health != null)
            {
                if (!string.Equals(health.Service, "easycon", StringComparison.Ordinal) || health.ApiVersion != 1)
                {
                    RaiseState(ServerConnectionState.Incompatible, $"服务版本不兼容（service={health.Service}, apiVersion={health.ApiVersion}），需要 apiVersion=1");
                    return;
                }
                if (health.SupportsOwner != true)
                {
                    RaiseState(ServerConnectionState.Incompatible, "服务端未启用租约 owner 模式（supportsOwner != true），请升级或重启为支持租约的服务端");
                    return;
                }
                bool serverRestarted = lastServerId != null && !string.Equals(lastServerId, health.ServerId, StringComparison.Ordinal);
                lastServerId = health.ServerId;
                try
                {
                    string? reuse = (!_hasAcquiredLeaseInProcess || serverRestarted || string.IsNullOrEmpty(_ownerId)) ? null : _ownerId;
                    await AcquireLeaseUnderGateAsync(reuse, ct).ConfigureAwait(false);
                    ServerSnapshotDto snapshot = await GetSnapshotAsync(ct).ConfigureAwait(false);
                    PublishSnapshot(snapshot);
                    Interlocked.Exchange(ref _everConnected, 1);
                    RaiseState(ServerConnectionState.Connected);
                    attempt = 0;
                    using (CancellationTokenSource renewCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        Task renewTask = LeaseRenewalLoopAsync(renewCts.Token);
                        try
                        {
                            await ReadEventsAsync(ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            renewCts.Cancel();
                            try { await renewTask.ConfigureAwait(false); } catch (Exception) { }
                        }
                    }
                    if (!ct.IsCancellationRequested)
                        lock (_gate) { _lastError = "事件流已断开"; }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (_gate) { _lastError = ex.Message; }
                }
            }
            if (ct.IsCancellationRequested) break;
            RaiseState(ServerConnectionState.Reconnecting);
            attempt++;
            TimeSpan delay = TimeSpan.FromMilliseconds(Math.Min(5000, 300 * (1 << Math.Min(attempt, 4))));
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task LeaseRenewalLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                string? reuse = OwnerId;
                await AcquireLeaseUnderGateAsync(reuse, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                lock (_gate) { _lastError = $"租约续期失败：{ex.Message}"; }
            }
        }
    }

    private async Task<HealthResponse?> TryHealthAsync(CancellationToken ct)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, ApiRoutes.Health);
            using HttpResponseMessage response = await _api.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<HealthResponse>(text, ApiJson.Options);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>所有出站 HTTP 请求统一带鉴权头；默认头随每次请求发送，SSE 长连接复用连接也不会漏带。</summary>
    private void ApplyAuthorization(HttpClient client)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(ApiAuth.Scheme, _token);
    }

    /// <summary>
    /// 归一化 API 路径为纯路径：http(s) 绝对 URL 取 AbsolutePath，其余剥掉查询串。
    /// 绝对 URI 分支必须限定网络 scheme：Unix 上 Uri.TryCreate 会把 "/api/...?x=1" 解析成
    /// file:// 绝对 URI（? 转义为 %3F 留在路径里），照单全收会让带查询串的路径永远匹配不上端点矩阵。
    /// </summary>
    internal static string NormalizeApiPath(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out Uri? absolute)
            && absolute.Scheme is "http" or "https")
            return absolute.AbsolutePath;
        int queryIndex = path.IndexOf('?');
        return queryIndex >= 0 ? path[..queryIndex] : path;
    }

    /// <summary>判断指定 API 路径（与方法）是否必须携带进程 owner 请求头；共享/只读/租约/音频/关机端点一律不带。</summary>
    internal static bool RequiresOwnerHeader(string path, HttpMethod? method = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string pathOnly = NormalizeApiPath(path);
        HttpMethod verb = method ?? HttpMethod.Get;

        if (string.Equals(pathOnly, ApiRoutes.Events, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.Snapshot, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.Recognize, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.Eval, StringComparison.Ordinal)) return true;
        string mcuPrefix = $"{ApiRoutes.Prefix}/devices/mcu";
        if (string.Equals(pathOnly, mcuPrefix, StringComparison.Ordinal)
            || pathOnly.StartsWith(mcuPrefix + "/", StringComparison.Ordinal)) return true;
        if (string.Equals(pathOnly, ApiRoutes.CaptureSources, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.CaptureConnect, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.CaptureDisconnect, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.CaptureStream, StringComparison.Ordinal)) return true;
        if (string.Equals(pathOnly, ApiRoutes.PadCurrent, StringComparison.Ordinal)
            || string.Equals(pathOnly, ApiRoutes.PadCurrentWs, StringComparison.Ordinal)) return true;
        if (string.Equals(pathOnly, ApiRoutes.AlertsStream, StringComparison.Ordinal)
            || pathOnly.StartsWith(ApiRoutes.AlertsStream + "/", StringComparison.Ordinal)) return true;
        if (verb == HttpMethod.Delete
            && string.Equals(pathOnly, ApiRoutes.LeasesCurrent, StringComparison.Ordinal)) return true;
        if (verb == HttpMethod.Post)
        {
            if (string.Equals(pathOnly, ApiRoutes.Runs, StringComparison.Ordinal)) return true;
            if (string.Equals(pathOnly, ApiRoutes.RunsCurrentStop, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// 在单个请求上设置 Bearer 鉴权头，并按端点矩阵条件附加 owner 头（不修改 DefaultRequestHeaders）。
    /// path 由调用方显式传入（与构造请求所用路径一致），不在此从 RequestUri 反推，避免第二套路径解析。
    /// </summary>
    private void PrepareRequest(HttpRequestMessage request, string path, string? ownerOverride = null)
    {
        request.Headers.Remove(ApiAuth.HeaderName);
        request.Headers.TryAddWithoutValidation(ApiAuth.HeaderName, ApiAuth.BuildHeaderValue(_token));
        request.Headers.Remove(ApiAuth.OwnerHeaderName);
        if (RequiresOwnerHeader(path, request.Method))
        {
            string? owner = ownerOverride ?? _ownerId;
            if (!string.IsNullOrEmpty(owner))
                request.Headers.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, owner);
        }
    }

    /// <summary>为 WebSocket 握手设置 Bearer 鉴权与当前进程 owner 请求头。</summary>
    public void ConfigureOwnerWebSocket(ClientWebSocketOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.SetRequestHeader(ApiAuth.HeaderName, ApiAuth.BuildHeaderValue(_token));
        string? owner = OwnerId;
        if (!string.IsNullOrEmpty(owner))
            options.SetRequestHeader(ApiAuth.OwnerHeaderName, owner);
    }

    /// <summary>把路径或 http(s)/ws(s) URL 转换为指向当前 BaseUri 端口的 WebSocket URI。</summary>
    public Uri BuildWebSocketUri(string pathAndQuery) => ResolveWebSocketUri(pathAndQuery);

    /// <summary>建立带鉴权头的 WebSocket 连接：ClientWebSocket 不继承 HttpClient 默认头，必须显式设置请求头。</summary>
    public async Task ConnectWebSocketAsync(ClientWebSocket socket, Uri uri, CancellationToken ct = default)
    {
        ConfigureOwnerWebSocket(socket.Options);
        await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
    }

    private CancellationTokenSource LinkLifecycle(CancellationToken ct)
    {
        lock (_gate)
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token, _runCts?.Token ?? _disposeCts.Token);
    }

    private async Task<HealthResponse?> WaitForHealthAsync(CancellationToken ct)
    {
        for (int i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
            HealthResponse? health = await TryHealthAsync(ct).ConfigureAwait(false);
            if (health != null) return health;
        }
        return null;
    }

    private async Task ReadEventsAsync(CancellationToken ct)
    {
        using HttpResponseMessage response = await OpenEventStreamAsync(null, ct).ConfigureAwait(false);
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await ConsumeEventStreamAsync(stream, ct).ConfigureAwait(false);
    }

    /// <summary>打开携带 owner 头与鉴权头的 SSE 事件流（调用方负责释放返回的响应）。</summary>
    public async Task<HttpResponseMessage> OpenEventStreamAsync(string? lastEventId = null, CancellationToken ct = default)
    {
        using CancellationTokenSource linked = LinkLifecycle(ct);
        HttpRequestMessage request = new(HttpMethod.Get, ApiRoutes.Events);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(lastEventId))
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        PrepareRequest(request, ApiRoutes.Events);
        HttpResponseMessage response;
        try
        {
            response = await _stream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            request.Dispose();
            throw;
        }
        request.Dispose();
        if (!response.IsSuccessStatusCode)
        {
            HttpStatusCode statusCode = response.StatusCode;
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            response.Dispose();
            throw ServerApiException.FromResponse(statusCode, body);
        }
        return response;
    }

    private async Task ConsumeEventStreamAsync(Stream stream, CancellationToken ct)
    {
        using StreamReader reader = new(stream, Encoding.UTF8);
        string? eventName = null;
        StringBuilder? data = null;
        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null) break;
            if (line.Length == 0)
            {
                if (eventName != null && data != null)
                    DispatchEvent(eventName, data.ToString());
                eventName = null;
                data = null;
                continue;
            }
            if (line[0] == ':') continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line[6..].Trim();
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string payload = line[5..].TrimStart();
                data ??= new StringBuilder();
                if (data.Length > 0) data.Append('\n');
                data.Append(payload);
            }
        }
    }

    private void DispatchEvent(string eventName, string payload)
    {
        switch (eventName)
        {
            case "state":
                {
                    ServerEventEnvelope? envelope = TryDeserialize<ServerEventEnvelope>(payload);
                    if (envelope?.OwnerId is { Length: > 0 } eventOwner && eventOwner != _ownerId)
                        break;
                    ServerSnapshotDto? snapshot = envelope?.Snapshot ?? TryDeserialize<ServerSnapshotDto>(payload);
                    if (snapshot != null) PublishSnapshot(snapshot);
                    break;
                }
            case "log":
                {
                    ServerEventEnvelope? envelope = TryDeserialize<ServerEventEnvelope>(payload);
                    if (envelope?.Lines == null) break;
                    foreach (LogLineDto line in envelope.Lines)
                        RaiseLog(line);
                    break;
                }
            case "alert":
                {
                    ServerEventEnvelope? envelope = TryDeserialize<ServerEventEnvelope>(payload);
                    AlertEventDto? alert = TryDeserialize<AlertEventDto>(payload);
                    if (alert == null && envelope == null) break;
                    string kind = envelope?.AlertKind ?? alert?.Kind ?? "alert";
                    alert ??= new AlertEventDto(kind, envelope?.Message ?? string.Empty);
                    if (envelope != null)
                    {
                        alert = alert with
                        {
                            Kind = kind,
                            Message = alert.Message ?? envelope.Message ?? string.Empty,
                            Channel = alert.Channel ?? envelope.Channel,
                            Name = alert.Name ?? envelope.Name,
                            Provider = alert.Provider ?? envelope.Provider,
                            Ok = alert.Ok ?? envelope.Ok,
                            Detail = alert.Detail ?? envelope.Detail,
                            OccurredAt = alert.OccurredAt ?? envelope.OccurredAt,
                        };
                    }
                    try { AlertReceived?.Invoke(alert); } catch { }
                    break;
                }
            case "run":
                {
                    ServerEventEnvelope? envelope = TryDeserialize<ServerEventEnvelope>(payload);
                    if (envelope?.Run == null) break;
                    try { RunReceived?.Invoke(envelope.Run); } catch { }
                    break;
                }
        }
    }

    private static T? TryDeserialize<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, ApiJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void RaiseLog(LogLineDto line)
    {
        try { LogReceived?.Invoke(line); } catch { }
    }

    private void PublishSnapshot(ServerSnapshotDto snapshot)
    {
        lock (_gate) { _snapshot = snapshot; }
        try { SnapshotChanged?.Invoke(snapshot); } catch { }
    }

    private void RaiseState(ServerConnectionState state, string? error = null)
    {
        lock (_gate)
        {
            _state = state;
            if (error != null)
                _lastError = error;
            else if (state is ServerConnectionState.Connected or ServerConnectionState.Stopped)
                _lastError = null;
        }
        try { StateChanged?.Invoke(state); } catch { }
    }

    // ---------- API：统一 JSON 调用 ----------

    private async Task<HttpResponseMessage> SendRequestAsync(
        HttpMethod method,
        string path,
        byte[]? bodyBytes,
        HttpClient client,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        string? ownerOverride = null,
        bool allowOwnerRefresh = true)
    {
        string pathOnly = NormalizeApiPath(path);
        bool canRefresh = allowOwnerRefresh
            && ownerOverride == null
            && !pathOnly.StartsWith(ApiRoutes.Leases, StringComparison.Ordinal)
            && RequiresOwnerHeader(pathOnly, method);
        string? attemptedOwner = _ownerId;

        for (int attempt = 0; ; attempt++)
        {
            using HttpRequestMessage request = new(method, path);
            if (bodyBytes != null)
            {
                ByteArrayContent content = new(bodyBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Content = content;
            }
            PrepareRequest(request, path, ownerOverride);
            using CancellationTokenSource linked = LinkLifecycle(ct);
            HttpResponseMessage response = await client.SendAsync(request, completionOption, linked.Token).ConfigureAwait(false);
            if (!canRefresh || attempt > 0 || response.StatusCode != HttpStatusCode.Conflict)
                return response;

            string errorBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ApiErrorEnvelope? envelope = TryDeserialize<ApiErrorEnvelope>(errorBody);
            string? code = envelope?.Error?.Code;
            if (code != ApiErrorCodes.OwnerExpired && code != ApiErrorCodes.OwnerMissing)
                return response;
            response.Dispose();
            await RefreshLeaseAfterRejectionAsync(attemptedOwner, ct).ConfigureAwait(false);
            attemptedOwner = _ownerId;
        }
    }

    private async Task RefreshLeaseAfterRejectionAsync(string? staleOwner, CancellationToken ct)
    {
        await _leaseGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 其他并发请求若已刷新过租约，直接复用新 owner，避免重复签发额外租约。
            if (!string.IsNullOrEmpty(_ownerId) && !string.Equals(_ownerId, staleOwner, StringComparison.Ordinal))
                return;
            await AcquireLeaseCoreLockedAsync(null, ct).ConfigureAwait(false);
        }
        finally
        {
            _leaseGate.Release();
        }
    }

    private async Task<LeaseDto> AcquireLeaseUnderGateAsync(string? reuse, CancellationToken ct)
    {
        await _leaseGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await AcquireLeaseCoreLockedAsync(reuse, ct).ConfigureAwait(false);
        }
        finally
        {
            _leaseGate.Release();
        }
    }

    private async Task<LeaseDto> AcquireLeaseCoreLockedAsync(string? reuse, CancellationToken ct)
    {
        LeaseDto lease;
        try
        {
            lease = await PostLeaseAsync(reuse, ct).ConfigureAwait(false);
        }
        catch (ServerApiException ex) when (reuse != null
            && ex.StatusCode == HttpStatusCode.Conflict
            && (string.Equals(ex.Code, ApiErrorCodes.OwnerExpired, StringComparison.Ordinal)
                || string.Equals(ex.Code, ApiErrorCodes.OwnerMissing, StringComparison.Ordinal)))
        {
            lease = await PostLeaseAsync(null, ct).ConfigureAwait(false);
        }

        _ownerId = lease.OwnerId;
        _options.OwnerId = lease.OwnerId;
        _hasAcquiredLeaseInProcess = true;
        try { OwnerIdChanged?.Invoke(lease.OwnerId); } catch (Exception) { }
        Func<string?, CancellationToken, Task>? callback = _options.OwnerIdChanged;
        if (callback != null)
        {
            try { await callback(lease.OwnerId, ct).ConfigureAwait(false); } catch (Exception) { }
        }
        return lease;
    }

    private async Task<LeaseDto> PostLeaseAsync(string? reuse, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new LeaseAcquireRequest(reuse), ApiJson.Options));
        using HttpResponseMessage response = await SendRequestAsync(
            HttpMethod.Post, ApiRoutes.Leases, payload, _api, HttpCompletionOption.ResponseContentRead, ct,
            allowOwnerRefresh: false).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw ServerApiException.FromResponse(response.StatusCode, text);
        return JsonSerializer.Deserialize<LeaseDto>(text, ApiJson.Options)
            ?? throw new ServerApiException("internal", "服务端返回了空租约响应", response.StatusCode);
    }

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? ownerOverride = null)
    {
        byte[]? payload = body != null
            ? Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, ApiJson.Options))
            : null;
        // 烧录、画板及排在它们之后的命令可能超过普通 API 的 30 秒超时。
        HttpClient client = path == ApiRoutes.McuCommand ? _stream : _api;
        using HttpResponseMessage response = await SendRequestAsync(
            method, path, payload, client, HttpCompletionOption.ResponseContentRead, ct, ownerOverride).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw ServerApiException.FromResponse(response.StatusCode, text);
        T? result = JsonSerializer.Deserialize<T>(text, ApiJson.Options);
        if (result == null)
        {
            if (typeof(T) == typeof(OkResponse)) return (T)(object)new OkResponse();
            throw new ServerApiException("internal", "服务端返回了空响应", response.StatusCode);
        }
        return result;
    }

    // ---------- 租约与音频 API ----------

    public async Task<LeaseDto> AcquireLeaseAsync(string? reuse = null, CancellationToken ct = default)
        => await AcquireLeaseUnderGateAsync(reuse, ct).ConfigureAwait(false);

    public Task<LeaseListDto> GetLeasesAsync(CancellationToken ct = default) =>
        SendJsonAsync<LeaseListDto>(HttpMethod.Get, ApiRoutes.Leases, null, ct);

    public async Task ReleaseLeaseAsync(CancellationToken ct = default)
    {
        await SendJsonAsync<OkResponse>(HttpMethod.Delete, ApiRoutes.LeasesCurrent, null, ct).ConfigureAwait(false);
    }

    public Task<AudioDevicesDto> GetAudioDevicesAsync(CancellationToken ct = default) =>
        SendJsonAsync<AudioDevicesDto>(HttpMethod.Get, ApiRoutes.AudioDevices, null, ct);

    public async Task<ServerSnapshotDto> ConnectAudioAsync(AudioConnectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.AudioConnect, request, ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public async Task<ServerSnapshotDto> DisconnectAudioAsync(CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.AudioDisconnect, new OkResponse(), ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public Task<AudioRecognizeResultDto> RecognizeAudioAsync(AudioRecognizeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendJsonAsync<AudioRecognizeResultDto>(HttpMethod.Post, ApiRoutes.AudioRecognize, request, ct);
    }

    public Task<AudioLabelsDto> GetAudioLabelsAsync(CancellationToken ct = default) =>
        SendJsonAsync<AudioLabelsDto>(HttpMethod.Get, ApiRoutes.AudioLabels, null, ct);

    public Task<AlertsStreamDto> OpenAlertsStreamAsync(CancellationToken ct = default) =>
        SendJsonAsync<AlertsStreamDto>(HttpMethod.Post, ApiRoutes.AlertsStream, new OkResponse(), ct);

    public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) =>
        SendJsonAsync<HealthResponse>(HttpMethod.Get, ApiRoutes.Health, null, ct);

    public async Task<ServerSnapshotDto> GetSnapshotAsync(CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Get, ApiRoutes.Snapshot, null, ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public async Task<ServerSnapshotDto> ConnectMcuAsync(string endpoint, CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.McuConnect, new ConnectMcuRequest(endpoint), ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public async Task<ServerSnapshotDto> DisconnectMcuAsync(CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.McuDisconnect, new OkResponse(), ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public Task<DeviceCommandResultDto> McuCommandAsync(DeviceCommandRequest request, CancellationToken ct = default) =>
        SendJsonAsync<DeviceCommandResultDto>(HttpMethod.Post, ApiRoutes.McuCommand, request, ct);

    public Task<OkResponse> SetMcuDebugAsync(bool enabled, CancellationToken ct = default) =>
        SendJsonAsync<OkResponse>(HttpMethod.Put, ApiRoutes.McuDebug, new DebugRequest(enabled), ct);

    private sealed record DebugRequest(bool Enabled);

    public Task<PortsDto> GetMcuPortsAsync(CancellationToken ct = default) =>
        SendJsonAsync<PortsDto>(HttpMethod.Get, ApiRoutes.McuPorts, null, ct);

    public Task<CaptureSourcesDto> GetCaptureSourcesAsync(string? backend = null, CancellationToken ct = default)
    {
        string path = string.IsNullOrWhiteSpace(backend)
            ? ApiRoutes.CaptureSources
            : $"{ApiRoutes.CaptureSources}?backend={Uri.EscapeDataString(backend)}";
        return SendJsonAsync<CaptureSourcesDto>(HttpMethod.Get, path, null, ct);
    }

    public async Task<ServerSnapshotDto> ConnectCaptureAsync(CaptureConnectRequest request, CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.CaptureConnect, request, ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    public async Task<ServerSnapshotDto> DisconnectCaptureAsync(CancellationToken ct = default)
    {
        ServerSnapshotDto snapshot = await SendJsonAsync<ServerSnapshotDto>(HttpMethod.Post, ApiRoutes.CaptureDisconnect, new OkResponse(), ct).ConfigureAwait(false);
        PublishSnapshot(snapshot);
        return snapshot;
    }

    /// <summary>调用服务端识别 API（标签模板匹配 / OCR / 区域裁剪），客户端只传参数与结果。</summary>
    public Task<RecognizeResultDto> RecognizeAsync(RecognizeRequestDto request, CancellationToken ct = default) =>
        SendJsonAsync<RecognizeResultDto>(HttpMethod.Post, ApiRoutes.Recognize, request, ct);

    public Task<RunAcceptedDto> StartRunAsync(ScriptRunRequestDto request, CancellationToken ct = default) =>
        SendJsonAsync<RunAcceptedDto>(HttpMethod.Post, ApiRoutes.Runs, request, ct);

    public Task<ScriptStateDto> StopRunAsync(CancellationToken ct = default) =>
        SendJsonAsync<ScriptStateDto>(HttpMethod.Post, ApiRoutes.RunsCurrentStop, new OkResponse(), ct);

    public Task<ScriptStateDto> GetCurrentRunAsync(CancellationToken ct = default) =>
        SendJsonAsync<ScriptStateDto>(HttpMethod.Get, ApiRoutes.RunsCurrent, null, ct);

    public Task<RunRecordDto> GetRunAsync(string runId, CancellationToken ct = default) =>
        SendJsonAsync<RunRecordDto>(HttpMethod.Get, $"{ApiRoutes.Runs}/{Uri.EscapeDataString(runId)}", null, ct);

    public Task<RunListDto> ListRunsAsync(int limit = 20, CancellationToken ct = default) =>
        SendJsonAsync<RunListDto>(HttpMethod.Get, $"{ApiRoutes.Runs}?limit={limit}", null, ct);

    public Task<EvalResultDto> EvalAsync(EvalRequestDto request, CancellationToken ct = default) =>
        SendJsonAsync<EvalResultDto>(HttpMethod.Post, ApiRoutes.Eval, request, ct);

    public Task<ServerOptionsDto> GetOptionsAsync(CancellationToken ct = default) =>
        SendJsonAsync<ServerOptionsDto>(HttpMethod.Get, ApiRoutes.Options, null, ct);

    public async Task<ServerOptionsDto> PatchOptionsAsync(OptionsPatch patch, CancellationToken ct = default)
    {
        ServerOptionsDto options = await SendJsonAsync<ServerOptionsDto>(HttpMethod.Patch, ApiRoutes.Options, patch, ct).ConfigureAwait(false);
        ServerSnapshotDto? current = Snapshot;
        if (current != null)
            PublishSnapshot(current with { Options = options });
        return options;
    }

    public Task<AlertConfigDto> GetAlertConfigAsync(CancellationToken ct = default) =>
        SendJsonAsync<AlertConfigDto>(HttpMethod.Get, ApiRoutes.AlertsConfig, null, ct);

    public Task<AlertConfigDto> SaveAlertConfigAsync(AlertConfigDto config, CancellationToken ct = default) =>
        SendJsonAsync<AlertConfigDto>(HttpMethod.Put, ApiRoutes.AlertsConfig, config, ct);

    public Task<AlertTestResultDto> TestAlertAsync(AlertTestRequest? request = null, CancellationToken ct = default) =>
        SendJsonAsync<AlertTestResultDto>(HttpMethod.Post, ApiRoutes.AlertsTest, request ?? new AlertTestRequest(), ct);

    public Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest request, CancellationToken ct = default) =>
        SendJsonAsync<AlertQqVerifyResult>(HttpMethod.Post, ApiRoutes.AlertsQqVerify, request, ct);

    public Task<AlertQqBindStatusDto> StartQqBindAsync(AlertQqBindRequest request, CancellationToken ct = default) =>
        SendJsonAsync<AlertQqBindStatusDto>(HttpMethod.Post, ApiRoutes.AlertsQqBind, request, ct);

    public Task<AlertQqBindStatusDto> GetQqBindAsync(string operationId, CancellationToken ct = default) =>
        SendJsonAsync<AlertQqBindStatusDto>(HttpMethod.Get, $"{ApiRoutes.AlertsQqBind}/{Uri.EscapeDataString(operationId)}", null, ct);

    public Task<OkResponse> CancelQqBindAsync(string operationId, CancellationToken ct = default) =>
        SendJsonAsync<OkResponse>(HttpMethod.Post, $"{ApiRoutes.AlertsQqBind}/{Uri.EscapeDataString(operationId)}/cancel", new OkResponse(), ct);

    public Task<PadSessionDto> CreatePadSessionAsync(string? sourceId = null, CancellationToken ct = default) =>
        SendJsonAsync<PadSessionDto>(HttpMethod.Post, ApiRoutes.PadCurrent, new PadSessionRequest(sourceId), ct);

    public Task<OkResponse> DeletePadSessionAsync(CancellationToken ct = default) =>
        SendJsonAsync<OkResponse>(HttpMethod.Delete, ApiRoutes.PadCurrent, null, ct);

    public Uri ResolveWebSocketUri(string wsUrl)
    {
        // 仅接受网络 scheme 的绝对 URI；Linux 上 "/api/..." 会被 Uri.TryCreate 解析成 file:// 绝对路径，
        // 必须排除，否则 ClientWebSocket 抛 "Only Uris starting with 'ws://' or 'wss://' are supported"。
        if (Uri.TryCreate(wsUrl, UriKind.Absolute, out Uri? absolute)
            && absolute.Scheme is "ws" or "wss" or "http" or "https")
        {
            string scheme = absolute.Scheme switch
            {
                "https" => "wss",
                "http" => "ws",
                _ => absolute.Scheme,
            };
            return new Uri($"{scheme}://{absolute.Authority}{absolute.PathAndQuery}");
        }
        string path = wsUrl.StartsWith('/') ? wsUrl : $"/{wsUrl}";
        string baseScheme = _options.BaseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        Uri baseUri = new($"{baseScheme}://{_options.BaseUri.Authority}");
        return new Uri(baseUri, path);
    }

    /// <summary>消费服务端原始帧 WebSocket 流（跳过 JPEG 编解码）；连接断开或取消时返回/抛出。</summary>
    public async Task ReadCaptureRawStreamAsync(Action<RawCaptureFrame> onFrame, CancellationToken ct)
    {
        using CancellationTokenSource linked = LinkLifecycle(ct);
        using ClientWebSocket socket = new();
        await ConnectWebSocketAsync(socket, ResolveWebSocketUri(ApiRoutes.CaptureStream), linked.Token).ConfigureAwait(false);
        byte[] buffer = new byte[RawFrameCodec.HeaderSize + 1920 * 1080 * 4];
        while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            int length = 0;
            WebSocketReceiveResult result;
            do
            {
                if (length == buffer.Length)
                    Array.Resize(ref buffer, buffer.Length * 2);
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), linked.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "capture-stream-end", CancellationToken.None).ConfigureAwait(false); } catch { }
                    return;
                }
                length += result.Count;
            } while (!result.EndOfMessage);
            if (result.MessageType != WebSocketMessageType.Binary)
                continue;
            if (RawFrameCodec.TryParse(new ReadOnlyMemory<byte>(buffer, 0, length), out RawCaptureFrame frame))
                onFrame(frame);
        }
    }

    public Task ReadFramesAsync(Action<FrameLease> onFrame, CancellationToken ct)
        => ReadCaptureRawStreamAsync(frame => onFrame(new FrameLease(frame)), ct);

    private sealed class SnapshotClient(ConnectedServer server) : ISnapshotClient
    {
        public Task<ServerSnapshotDto> GetAsync(CancellationToken ct = default) => server.GetSnapshotAsync(ct);
    }

    private sealed class DeviceClient(ConnectedServer server) : IDeviceClient
    {
        public Task<PortsDto> GetPortsAsync(CancellationToken ct = default) => server.GetMcuPortsAsync(ct);
        public Task<ServerSnapshotDto> ConnectAsync(string endpoint, CancellationToken ct = default) => server.ConnectMcuAsync(endpoint, ct);
        public Task<ServerSnapshotDto> DisconnectAsync(CancellationToken ct = default) => server.DisconnectMcuAsync(ct);
        public Task<DeviceCommandResultDto> CommandAsync(DeviceCommandRequest request, CancellationToken ct = default) => server.McuCommandAsync(request, ct);
        public Task<OkResponse> SetDebugAsync(bool enabled, CancellationToken ct = default) => server.SetMcuDebugAsync(enabled, ct);
    }

    private sealed class CaptureClient(ConnectedServer server) : ICaptureClient
    {
        public Task<CaptureSourcesDto> GetSourcesAsync(string? backend = null, CancellationToken ct = default) => server.GetCaptureSourcesAsync(backend, ct);
        public Task<ServerSnapshotDto> ConnectAsync(CaptureConnectRequest request, CancellationToken ct = default) => server.ConnectCaptureAsync(request, ct);
        public Task<ServerSnapshotDto> DisconnectAsync(CancellationToken ct = default) => server.DisconnectCaptureAsync(ct);
    }

    private sealed class RecognitionClient(ConnectedServer server) : IRecognitionClient
    {
        public Task<RecognizeResultDto> RecognizeAsync(RecognizeRequestDto request, CancellationToken ct = default) => server.RecognizeAsync(request, ct);
    }

    private sealed class ScriptRunClient(ConnectedServer server) : IScriptRunClient
    {
        public Task<RunAcceptedDto> StartAsync(ScriptRunRequestDto request, CancellationToken ct = default) => server.StartRunAsync(request, ct);
        public Task<ScriptStateDto> StopAsync(CancellationToken ct = default) => server.StopRunAsync(ct);
        public Task<ScriptStateDto> GetCurrentAsync(CancellationToken ct = default) => server.GetCurrentRunAsync(ct);
        public Task<RunRecordDto> GetAsync(string runId, CancellationToken ct = default) => server.GetRunAsync(runId, ct);
        public Task<RunListDto> ListAsync(int limit = 20, CancellationToken ct = default) => server.ListRunsAsync(limit, ct);
        public Task<EvalResultDto> EvalAsync(EvalRequestDto request, CancellationToken ct = default) => server.EvalAsync(request, ct);
    }

    private sealed class AlertClient(ConnectedServer server) : IAlertClient
    {
        public Task<AlertConfigDto> GetConfigAsync(CancellationToken ct = default) => server.GetAlertConfigAsync(ct);
        public Task<AlertConfigDto> SaveConfigAsync(AlertConfigDto config, CancellationToken ct = default) => server.SaveAlertConfigAsync(config, ct);
        public Task<AlertTestResultDto> TestAsync(AlertTestRequest? request = null, CancellationToken ct = default) => server.TestAlertAsync(request, ct);
        public Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest request, CancellationToken ct = default) => server.VerifyQqAsync(request, ct);
        public Task<AlertQqBindStatusDto> StartQqBindAsync(AlertQqBindRequest request, CancellationToken ct = default) => server.StartQqBindAsync(request, ct);
        public Task<AlertQqBindStatusDto> GetQqBindAsync(string operationId, CancellationToken ct = default) => server.GetQqBindAsync(operationId, ct);
        public Task<OkResponse> CancelQqBindAsync(string operationId, CancellationToken ct = default) => server.CancelQqBindAsync(operationId, ct);
    }

    private sealed class ServerOptionsClient(ConnectedServer server) : IServerOptionsClient
    {
        public Task<ServerOptionsDto> GetAsync(CancellationToken ct = default) => server.GetOptionsAsync(ct);
        public Task<ServerOptionsDto> PatchAsync(OptionsPatch patch, CancellationToken ct = default) => server.PatchOptionsAsync(patch, ct);
    }

    private sealed class PadClient(ConnectedServer server) : IPadClient
    {
        public Task<PadSessionDto> CreateSessionAsync(string? sourceId = null, CancellationToken ct = default) => server.CreatePadSessionAsync(sourceId, ct);
        public Task<OkResponse> DeleteSessionAsync(CancellationToken ct = default) => server.DeletePadSessionAsync(ct);
        public Task<PadSessionHandle> OpenSessionAsync(string sourceId = "ui", CancellationToken ct = default) => Task.FromResult(new PadSessionHandle(server, sourceId));
        public IPadInputSink CreateSink(string sourceId = "ui") => new PadSessionHandle(server, sourceId);
    }

    private sealed class FrameStreamAdapter(ConnectedServer server) : IFrameStreamClient
    {
        public Task ReadFramesAsync(Action<FrameLease> onFrame, CancellationToken ct) => server.ReadFramesAsync(onFrame, ct);
    }

    /// <summary>停止后台 server 并保持停止状态；此后可用 <see cref="RestartAsync"/> 重新拉起。</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await StopCoreAsync(ct, stopExternalServer: true, finalState: ServerConnectionState.Stopped).ConfigureAwait(false);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>停止当前 server（含本 UI 拉起的进程），再重新连接/拉起一个全新的 server。</summary>
    public async Task RestartAsync(CancellationToken ct = default)
    {
        await _controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_gate)
            {
                _snapshot = null;
                _lastError = null;
            }
            RaiseState(ServerConnectionState.Connecting);
            await StopCoreAsync(ct, stopExternalServer: true, finalState: null).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed) return;
                _everConnected = 0;
                StartLoopLocked();
            }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>停止本 UI 自启的 server 并断开；外部 server 不受影响。</summary>
    public async Task ShutdownAsync()
    {
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopCoreAsync(CancellationToken.None, stopExternalServer: false, finalState: null).ConfigureAwait(false);
            _disposeCts.Cancel();
            _api.Dispose();
            _stream.Dispose();
            lock (_gate)
            {
                foreach (CancellationTokenSource source in _runSources)
                {
                    try { source.Dispose(); } catch (Exception) { }
                }
                _runSources.Clear();
                _runCts = null;
                _state = ServerConnectionState.Disconnected;
            }
            _disposeCts.Dispose();
            try { StateChanged?.Invoke(ServerConnectionState.Disconnected); } catch (Exception) { }
        }
        finally
        {
            _controlGate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct, bool stopExternalServer, ServerConnectionState? finalState)
    {
        await ReleaseOwnLeaseSafeAsync().ConfigureAwait(false);

        CancellationTokenSource? run;
        Task? loop;
        lock (_gate)
        {
            run = _runCts;
            _runCts = null;
            loop = _loop;
            _loop = null;
        }
        run?.Cancel();
        if (loop != null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false); } catch (Exception) { }
        }

        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }
        if (stopExternalServer || process != null)
            await RequestShutdownAsync(ct).ConfigureAwait(false);
        if (process != null)
            await WaitProcessExitAsync(process).ConfigureAwait(false);
        else if (stopExternalServer)
            await WaitForServerDownAsync(ct).ConfigureAwait(false);

        lock (_gate)
        {
            _snapshot = null;
            _everConnected = 0;
        }
        if (finalState is ServerConnectionState state)
            RaiseState(state);
    }

    private async Task ReleaseOwnLeaseSafeAsync()
    {
        string? owner = _ownerId;
        _ownerId = null;
        _options.OwnerId = null;
        if (string.IsNullOrEmpty(owner)) return;
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
            using HttpRequestMessage request = new(HttpMethod.Delete, ApiRoutes.LeasesCurrent);
            request.Headers.TryAddWithoutValidation(ApiAuth.HeaderName, ApiAuth.BuildHeaderValue(_token));
            request.Headers.TryAddWithoutValidation(ApiAuth.OwnerHeaderName, owner);
            using HttpResponseMessage response = await _api.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task RequestShutdownAsync(CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using HttpRequestMessage request = new(HttpMethod.Post, ApiRoutes.Shutdown);
            PrepareRequest(request, ApiRoutes.Shutdown);
            using HttpResponseMessage response = await _stream.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task WaitProcessExitAsync(Process process)
    {
        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
        }
        try { process.Dispose(); } catch (Exception) { }
    }

    private async Task WaitForServerDownAsync(CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Get, ApiRoutes.Health);
                using HttpResponseMessage response = await _api.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return;
            }
            catch (Exception)
            {
                return;
            }
            try { await Task.Delay(100, timeout.Token).ConfigureAwait(false); } catch (Exception) { return; }
        }
    }
}