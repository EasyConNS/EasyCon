#nullable enable

using EasyCon.Core.Config;
using EasyCon.Core.Notifications;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using System.Text.Json;

namespace EasyCon.Server;

/// <summary>
/// 服务端告警出口：持有 <see cref="AlertConfig"/> 与 <see cref="AlertDispatcher"/>，读取/校验/持久化
/// server <c>alert.json</c>，分发 QQ/Webhook，并把逐通道结果以 SSE <c>alert</c> 事件与日志公开。
/// </summary>
public sealed class ServerAlertService : IAlertService, IDisposable
{
    private readonly ServerLogService _log;
    // ChannelDispatched 是共享 dispatcher 的异步回调，不能在回执到达时再猜测当前窗口。
    private readonly AsyncLocal<ServerLogService?> _dispatchLog = new();
    internal string? CurrentOwnerId => _dispatchLog.Value?.OwnerId;
    private readonly string _configPath;
    private readonly HttpClient? _http;
    private readonly Func<QQNotificationSettings, QQNotificationService>? _qqFactory;
    private readonly Func<byte[]?>? _imageProvider;
    private readonly object _gate = new();
    private readonly object _pendingGate = new();
    private readonly HashSet<Task> _pending = [];
    private readonly object _qqBindGate = new();
    private readonly Dictionary<string, QqBindOperation> _qqBindOperations = new();
    private readonly CancellationTokenSource _shutdown = new();
    private AlertConfig _config;
    private AlertDispatcher _dispatcher;
    private volatile bool _disposed;

    /// <summary>逐通道告警分发结果（任意线程触发；订阅方自行处理线程切换）。</summary>
    public event Action<AlertEventDto>? AlertDispatched;

    public ServerAlertService(ServerLogService log, Func<byte[]?>? imageProvider = null,
        string? configPath = null, HttpClient? http = null,
        Func<QQNotificationSettings, QQNotificationService>? qqFactory = null)
    {
        _log = log;
        _imageProvider = imageProvider;
        _configPath = configPath ?? AppPaths.AlertConfig;
        _http = http;
        _qqFactory = qqFactory;
        _config = ConfigManager.LoadAlert(_configPath);
        if (_config.load_error.Length > 0)
            _log.AddLog($"[告警] {_config.load_error}", "Red");
        _dispatcher = BuildDispatcher(_config);
    }

    public AlertConfigDto GetConfig()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return ToDto(_config);
        }
    }

    public AlertConfigDto SaveConfig(AlertConfigDto dto, ServerLogService? log = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (dto == null)
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, "告警配置不能为空");
            AlertConfig incoming;
            try
            {
                incoming = FromDto(dto);
                Validate(incoming);
            }
            catch (Exception ex) when (ex is not ApiException)
            {
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
            }
            AlertConfig saved;
            try
            {
                ConfigManager.SaveAlert(incoming, _configPath);
                saved = ConfigManager.LoadAlert(_configPath);
            }
            catch (InvalidOperationException ex)
            {
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ApiException(500, ApiErrorCodes.Internal, $"保存告警配置失败: {ex.Message}");
            }
            if (saved.load_error.Length > 0)
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, saved.load_error);
            AlertDispatcher next;
            try
            {
                next = BuildDispatcher(saved);
            }
            catch (Exception ex)
            {
                throw new ApiException(400, ApiErrorCodes.InvalidRequest, ex.Message);
            }
            AlertDispatcher previous = _dispatcher;
            _dispatcher = next;
            _config = saved;
            previous.ChannelDispatched -= OnChannelDispatched;
            previous.Dispose();
            (log ?? _log).AddLog("推送配置已更新");
            return ToDto(saved);
        }
    }

    public async Task<AlertTestResultDto> TestAsync(AlertTestRequest? request, CancellationToken ct = default, ServerLogService? log = null)
    {
        log ??= _log;
        _dispatchLog.Value = log;
        request ??= new AlertTestRequest();
        string title = string.IsNullOrWhiteSpace(request.Title) ? "伊机控消息" : request.Title.Trim();
        string message = string.IsNullOrWhiteSpace(request.Message) ? "测试通知：请确认已收到这条消息。" : request.Message;
        AlertDispatcher? draftDispatcher = null;
        AlertDispatcher dispatcher;
        string? channel = request.Channel;
        if (request.ChannelConfig != null)
        {
            AlertItem item = FromChannel(request.ChannelConfig);
            if (item.IsQq && string.IsNullOrWhiteSpace(item.id))
                item.id = "draft";
            AlertConfig draftConfig = new()
            {
                schema_version = 1,
                timeout = _config.timeout > 0 ? _config.timeout : 10,
                alerts = [item],
            };
            draftDispatcher = BuildDispatcher(draftConfig);
            dispatcher = draftDispatcher;
            channel = item.id;
        }
        else
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                dispatcher = _dispatcher;
            }
        }
        IReadOnlyList<AlertDispatchResult> results;
        try
        {
            results = await dispatcher.TestAsync(message, title, channel, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw new ApiException(409, ApiErrorCodes.NotConnected, "服务正在关闭，无法测试告警");
        }
        catch (Exception ex)
        {
            throw new ApiException(500, ApiErrorCodes.Internal, ex.Message);
        }
        finally
        {
            if (draftDispatcher != null)
            {
                draftDispatcher.ChannelDispatched -= OnChannelDispatched;
                draftDispatcher.Dispose();
            }
        }
        if (!string.IsNullOrWhiteSpace(channel) && results.Count == 0)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, $"找不到告警通道: {request.Channel}");
        foreach (AlertDispatchResult result in results)
        {
            string text = FormatResult(result);
            log.AddLog($"[告警测试] {text}", result.Ok ? null : "Red");
            Publish(new AlertEventDto("alert", result.Message, result.ChannelId, result.Name, result.Provider,
                result.Ok, result.Detail, DateTimeOffset.UtcNow, log.OwnerId));
        }
        IReadOnlyList<AlertChannelResultDto> channelResults =
            [.. results.Select(r => new AlertChannelResultDto(r.ChannelId, r.Name, r.Provider, r.Ok, r.Message, r.Detail))];
        bool allOk = channelResults.Count > 0 && channelResults.All(r => r.Ok);
        string? detail = channelResults.Count == 0 ? "没有已启用的告警通道" : null;
        return new AlertTestResultDto(allOk, channelResults, detail);
    }

    public async Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest? request, CancellationToken ct = default)
    {
        if (request == null)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体不能为空");
        (string appId, string secret) = ResolveQqCredentials(request.ChannelId, request.AppId, request.Secret);
        using QQNotificationClient client = new(_http);
        try
        {
            client.Configure(appId, secret);
            await client.VerifyCredentialsAsync(ct).ConfigureAwait(false);
            return new AlertQqVerifyResult(true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, RedactSecret(ex.Message, secret));
        }
    }

    public AlertQqBindStatusDto StartQqBind(AlertQqBindRequest? request)
    {
        if (request == null)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请求体不能为空");
        QQNotificationTargetKind kind = ParseTargetKind(request.TargetKind);
        (string appId, string secret) = ResolveQqCredentials(request.ChannelId, request.AppId, request.Secret);
        string id = Guid.NewGuid().ToString("N");
        CancellationTokenSource cts = new();
        QQNotificationClient client = new(_http);
        QqBindOperation op = new(id, kind == QQNotificationTargetKind.User ? "user" : "group", client, cts);
        lock (_qqBindGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PruneQqOperations();
            _qqBindOperations[id] = op;
        }
        op.Task = Task.Run(() => RunQqBindAsync(op, appId, secret, kind), CancellationToken.None);
        return op.Snapshot();
    }

    public AlertQqBindStatusDto GetQqBind(string id)
    {
        lock (_qqBindGate)
        {
            return TryGetQqOperation(id, out QqBindOperation? op)
                ? op.Snapshot()
                : throw new ApiException(404, ApiErrorCodes.InvalidRequest, $"找不到 QQ 绑定操作: {id}");
        }
    }

    public void CancelQqBind(string id)
    {
        QqBindOperation? op;
        lock (_qqBindGate)
        {
            if (!_qqBindOperations.TryGetValue(id, out op))
                return;
        }
        op.Cancel();
    }

    internal Task? QqBindTask(string id)
    {
        lock (_qqBindGate)
            return TryGetQqOperation(id, out QqBindOperation? op) ? op.Task : null;
    }

    private async Task RunQqBindAsync(QqBindOperation op, string appId, string secret, QQNotificationTargetKind kind)
    {
        try
        {
            op.Client.Configure(appId, secret);
            op.SetMessage("正在连接 QQ 网关…");
            string openId = await op.Client.BindAsync(kind, code =>
            {
                op.SetCode(code.Code, code.Seconds);
            }, op.Cts.Token).ConfigureAwait(false);
            op.Succeed(openId, kind == QQNotificationTargetKind.User ? "QQ 私聊绑定成功。" : "QQ 群聊绑定成功。");
        }
        catch (OperationCanceledException)
        {
            op.CancelByUser();
        }
        catch (Exception ex)
        {
            op.Fail(RedactSecret(ex.Message, secret));
        }
        finally
        {
            op.Client.Dispose();
            op.Cts.Dispose();
        }
    }

    private (string AppId, string Secret) ResolveQqCredentials(string? channelId, string? appId, string? secret)
    {
        string trimmedAppId = appId?.Trim() ?? "";
        string trimmedSecret = secret?.Trim() ?? "";
        if (trimmedSecret.Length == 0 && !string.IsNullOrWhiteSpace(channelId))
        {
            lock (_gate)
            {
                AlertItem? existing = _config.alerts.FirstOrDefault(item => item.IsQq
                    && string.Equals(item.id, channelId, StringComparison.Ordinal)
                    && item.qq != null
                    && string.Equals(item.qq.app_id, trimmedAppId, StringComparison.Ordinal));
                if (existing?.qq is { secret.Length: > 0 } existingQq)
                    trimmedSecret = existingQq.secret;
            }
        }
        if (trimmedAppId.Length == 0 || trimmedSecret.Length == 0)
            throw new ApiException(400, ApiErrorCodes.InvalidRequest, "请填写 QQ AppID 和 AppSecret");
        return (trimmedAppId, trimmedSecret);
    }

    private static QQNotificationTargetKind ParseTargetKind(string? kind)
    {
        return kind?.Trim().ToLowerInvariant() switch
        {
            "user" => QQNotificationTargetKind.User,
            "group" => QQNotificationTargetKind.Group,
            _ => throw new ApiException(400, ApiErrorCodes.InvalidRequest, "QQ 绑定目标必须是 user 或 group"),
        };
    }

    private void PruneQqOperations()
    {
        if (_qqBindOperations.Count < 16)
            return;
        foreach (QqBindOperation op in _qqBindOperations.Values.Where(op => op.IsFinished).OrderBy(op => op.CreatedAt).ToArray())
        {
            _qqBindOperations.Remove(op.Id);
            if (_qqBindOperations.Count < 8)
                break;
        }
    }

    private bool TryGetQqOperation(string id, out QqBindOperation? op)
    {
        lock (_qqBindGate)
            return _qqBindOperations.TryGetValue(id, out op);
    }

    private static string RedactSecret(string message, string secret)
    {
        if (secret.Length > 0)
            message = message.Replace(secret, "[已隐藏]", StringComparison.Ordinal);
        return message.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    public void Dispatch(string content, string title = "伊机控消息", byte[]? image = null)
    {
        _log.Alert(content);
        DispatchAsyncInBackground(_log, content, title, image);
    }

    // ConsoleIoAdapter 已经通过实例的 IO 写过 ALERT，此处只负责分发。
    internal IAlertService ForOwner(ServerLogService log) => new InstanceAlerts(this, log);

    private sealed class InstanceAlerts(ServerAlertService alerts, ServerLogService log) : IAlertService
    {
        public void Dispatch(string content, string title = "伊机控消息", byte[]? image = null) =>
            alerts.DispatchAsyncInBackground(log, content, title, image);
    }

    private void DispatchAsyncInBackground(ServerLogService log, string content, string title, byte[]? image)
    {
        AlertDispatcher dispatcher;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed) return;
            dispatcher = _dispatcher;
            token = _shutdown.Token;
        }
        Task task = Task.Run(async () =>
        {
            _dispatchLog.Value = log;
            try
            {
                await dispatcher.DispatchAsync(content, title, token, image).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    log.AddLog($"[告警] 推送失败: {ex.Message}", "Red");
            }
        }, CancellationToken.None);
        Track(task);
    }

    private void Track(Task task)
    {
        lock (_pendingGate)
            _pending.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_pendingGate)
                _pending.Remove(completed);
        }, TaskScheduler.Default);
    }

    private AlertDispatcher BuildDispatcher(AlertConfig config)
    {
        AlertDispatcher dispatcher = _http == null && _qqFactory == null
            ? new AlertDispatcher(config)
            : new AlertDispatcher(config, _http, _qqFactory);
        dispatcher.ImageProvider = _imageProvider;
        dispatcher.ChannelDispatched += OnChannelDispatched;
        return dispatcher;
    }

    private void OnChannelDispatched(object? sender, AlertDispatchResult result)
    {
        if (_disposed) return;
        string text = FormatResult(result);
        ServerLogService log = _dispatchLog.Value ?? _log;
        log.AddLog($"[告警] {text}", result.Ok ? null : "Red");
        Publish(new AlertEventDto("alert", result.Message, result.ChannelId, result.Name, result.Provider,
            result.Ok, result.Detail, DateTimeOffset.UtcNow, log.OwnerId));
    }

    private void Publish(AlertEventDto alert)
    {
        try { AlertDispatched?.Invoke(alert); } catch { }
    }

    private static string FormatResult(AlertDispatchResult result) =>
        result.Detail == null
            ? $"[{result.Name}] {result.Message}"
            : $"[{result.Name}] {result.Message}: {result.Detail}";

    private AlertConfig FromDto(AlertConfigDto dto)
    {
        List<AlertItem> items = [];
        foreach (AlertChannelDto? channel in dto.Alerts ?? [])
        {
            if (channel == null)
                throw new InvalidOperationException("告警通道不能为空");
            items.Add(FromChannel(channel));
        }
        return new AlertConfig
        {
            schema_version = 1,
            timeout = dto.Timeout,
            alerts = items,
        };
    }

    private AlertItem FromChannel(AlertChannelDto channel)
    {
        string provider = string.IsNullOrWhiteSpace(channel.Provider)
            ? AlertItem.WebhookProvider
            : channel.Provider.Trim().ToLowerInvariant();
        AlertItem item = new()
        {
            id = channel.Id?.Trim() ?? "",
            provider = provider,
            name = channel.Name?.Trim() ?? "",
            enable = channel.Enable,
            method = string.IsNullOrWhiteSpace(channel.Method) ? "GET" : channel.Method.Trim().ToUpperInvariant(),
            url = channel.Url ?? "",
            token = channel.Token ?? "",
            body = channel.Body ?? "",
            headers = channel.Headers == null
                ? null
                : new Dictionary<string, string>(channel.Headers, StringComparer.Ordinal),
            variables = channel.Variables == null
                ? null
                : new Dictionary<string, string>(channel.Variables, StringComparer.Ordinal),
        };
        if (provider == AlertItem.QqProvider)
        {
            AlertQqSettingsDto qq = channel.Qq ?? new AlertQqSettingsDto();
            QQNotificationSettings settings = new()
            {
                app_id = qq.AppId?.Trim() ?? "",
                secret = qq.Secret?.Trim() ?? "",
                protected_secret = qq.ProtectedSecret ?? "",
                remember_secret = qq.RememberSecret,
                user_openid = qq.UserOpenId?.Trim() ?? "",
                group_openid = qq.GroupOpenId?.Trim() ?? "",
                user_enabled = qq.UserEnabled,
                group_enabled = qq.GroupEnabled,
                attach_image = qq.AttachImage,
                enabled = channel.Enable,
                verified = qq.Verified,
                has_secret = qq.HasSecret,
                load_error = qq.LoadError ?? "",
            };
            // 配置读取不回传明文 secret；编辑其他字段后原样保存时沿用当前会话中已解密的密钥。
            if (settings.secret.Length == 0 && qq.HasSecret)
            {
                AlertItem? existing = _config.alerts.FirstOrDefault(i => i.IsQq && i.id == item.id && i.qq != null
                    && string.Equals(i.qq.app_id, settings.app_id, StringComparison.Ordinal)
                    && (settings.protected_secret.Length == 0
                        || string.Equals(i.qq.protected_secret, settings.protected_secret, StringComparison.Ordinal)));
                if (existing?.qq is { secret.Length: > 0 } existingQq)
                {
                    settings.secret = existingQq.secret;
                    if (existingQq.verified || settings.verified)
                        settings.verified = true;
                }
            }
            item.qq = settings;
        }
        return item;
    }

    private static void Validate(AlertConfig config)
    {
        if (config.timeout <= 0)
            throw new InvalidOperationException("timeout 必须大于 0");
        HashSet<string> ids = [];
        foreach (AlertItem item in config.alerts)
        {
            if (string.IsNullOrWhiteSpace(item.name))
                throw new InvalidOperationException("推送名称不能为空");
            if (item.provider is not (AlertItem.WebhookProvider or AlertItem.QqProvider))
                throw new InvalidOperationException($"未知的推送类型: {item.provider}");
            if (!string.IsNullOrWhiteSpace(item.id) && !ids.Add(item.id))
                throw new InvalidOperationException($"重复的告警通道 id: {item.id}");
            if (item.provider == AlertItem.WebhookProvider)
            {
                if (item.method is not ("GET" or "POST" or "PUT" or "HEAD" or "OPTIONS"))
                    throw new InvalidOperationException($"推送“{item.name}”的方法无效: {item.method}");
                if (string.IsNullOrWhiteSpace(item.url))
                    throw new InvalidOperationException($"推送“{item.name}”的 URL 不能为空");
                continue;
            }
            QQNotificationSettings settings = item.qq ?? new QQNotificationSettings();
            if (item.enable && !settings.IsReady())
                throw new InvalidOperationException($"推送“{item.name}”已启用但 QQ 凭据或接收方未配置完整");
        }
    }

    private static AlertConfigDto ToDto(AlertConfig config) => new(
        config.schema_version > 0 ? config.schema_version : 1,
        config.timeout > 0 ? config.timeout : 10,
        [.. config.alerts.Select(ToChannelDto)],
        string.IsNullOrEmpty(config.load_error) ? null : config.load_error);

    private static AlertChannelDto ToChannelDto(AlertItem item)
    {
        AlertQqSettingsDto? qq = null;
        if (item.IsQq)
        {
            QQNotificationSettings s = item.qq ?? new QQNotificationSettings();
            qq = new AlertQqSettingsDto(
                AppId: s.app_id,
                Secret: null,
                ProtectedSecret: s.protected_secret,
                RememberSecret: s.remember_secret,
                UserOpenId: s.user_openid,
                GroupOpenId: s.group_openid,
                UserEnabled: s.user_enabled,
                GroupEnabled: s.group_enabled,
                AttachImage: s.attach_image,
                Enabled: item.enable,
                Verified: s.verified,
                HasSecret: s.secret.Length > 0,
                LoadError: string.IsNullOrEmpty(s.load_error) ? null : s.load_error);
        }
        return new AlertChannelDto(
            Id: item.id,
            Provider: item.provider,
            Name: item.name,
            Enable: item.enable,
            Method: item.method,
            Url: item.url,
            Token: item.token,
            Headers: item.headers == null ? null : new Dictionary<string, string>(item.headers),
            Body: item.body,
            Variables: item.variables == null ? null : new Dictionary<string, string>(item.variables),
            Qq: qq);
    }

    public void Dispose()
    {
        AlertDispatcher dispatcher;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            dispatcher = _dispatcher;
            _shutdown.Cancel();
        }
        dispatcher.ChannelDispatched -= OnChannelDispatched;
        dispatcher.Dispose();
        QqBindOperation[] operations;
        lock (_qqBindGate)
        {
            operations = [.. _qqBindOperations.Values];
            _qqBindOperations.Clear();
        }
        foreach (QqBindOperation op in operations)
        {
            try { op.Cancel(); } catch { }
        }
        Task[] pending;
        lock (_pendingGate)
            pending = [.. _pending];
        try { Task.WaitAll(pending, TimeSpan.FromSeconds(2)); } catch { }
        _shutdown.Dispose();
    }
    private sealed class QqBindOperation
    {
        private readonly object _sync = new();
        private string _state = "running";
        private string? _code;
        private int _seconds;
        private string? _openId;
        private string? _message;
        private string? _error;

        public QqBindOperation(string id, string targetKind, QQNotificationClient client, CancellationTokenSource cts)
        {
            Id = id;
            TargetKind = targetKind;
            Client = client;
            Cts = cts;
            CreatedAt = DateTimeOffset.UtcNow;
        }

        public string Id { get; }
        public string TargetKind { get; }
        public QQNotificationClient Client { get; }
        public CancellationTokenSource Cts { get; }
        public DateTimeOffset CreatedAt { get; }
        public Task? Task { get; set; }

        public bool IsFinished
        {
            get { lock (_sync) return _state != "running"; }
        }

        public void Cancel()
        {
            try { Cts.Cancel(); } catch { }
        }

        public void SetMessage(string message)
        {
            lock (_sync) _message = message;
        }

        public void SetCode(string code, int seconds)
        {
            lock (_sync)
            {
                _code = code;
                _seconds = seconds;
                _message = $"请发送当前绑定码：{code}（60 秒后自动更新）";
            }
        }

        public void Succeed(string openId, string message)
        {
            lock (_sync)
            {
                _state = "succeeded";
                _openId = openId;
                _message = message;
                _code = null;
                _seconds = 0;
            }
        }

        public void CancelByUser()
        {
            lock (_sync)
            {
                _state = "cancelled";
                _message = "绑定已取消。";
                _code = null;
                _seconds = 0;
            }
        }

        public void Fail(string error)
        {
            lock (_sync)
            {
                _state = "failed";
                _error = error;
                _code = null;
                _seconds = 0;
            }
        }

        public AlertQqBindStatusDto Snapshot()
        {
            lock (_sync)
                return new AlertQqBindStatusDto(Id, TargetKind, _state, _code, _seconds, _openId, _message, _error);
        }
    }

}