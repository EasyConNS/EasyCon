using EasyCon.Core.Notifications;
using System.Text;
using System.Text.Json;
using System.Web;

namespace EasyCon.Core.Config;

/// <summary>单个告警通道一次分发的结构化结果（供 SSE、日志与测试接口复用）。</summary>
public sealed record AlertDispatchResult(
    string ChannelId,
    string Name,
    string Provider,
    bool Ok,
    string Message,
    string? Detail = null);

public class AlertDispatcher : IDisposable
{
    private readonly object _sync = new();
    private List<AlertItem> _items = [];
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<QQNotificationSettings, QQNotificationService> _qqFactory;
    private readonly Dictionary<string, QqChannel> _qqChannels = [];
    private bool _disposed;

    public Func<byte[]?>? ImageProvider { get; set; }

    public event EventHandler<string> OnResult;

    /// <summary>逐通道分发结果；Webhook 与 QQ 每条通道每次发送只触发一次。</summary>
    public event EventHandler<AlertDispatchResult>? ChannelDispatched;

    public AlertDispatcher(AlertConfig config, HttpClient? http = null,
        Func<QQNotificationSettings, QQNotificationService>? qqFactory = null)
    {
        _ownsHttp = http == null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(config.timeout) };
        _qqFactory = qqFactory ?? (settings => new QQNotificationService(settings: settings, persistSettings: false));
        UpdateConfiguration(config);
    }

    public void UpdateConfiguration(AlertConfig config)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _items = [.. config.alerts.Select(item => item.Clone())];
            HashSet<string> activeIds = [];
            foreach (AlertItem item in _items.Where(item => item.IsQq))
            {
                if (item.id.Length == 0 || !activeIds.Add(item.id))
                    throw new InvalidOperationException("QQ 推送配置缺少唯一标识。");
                QQNotificationSettings settings = item.qq ?? new();
                settings.enabled = item.enable;
                if (_qqChannels.TryGetValue(item.id, out QqChannel? existing))
                {
                    QQNotificationSettings previous = existing.Service.Settings;
                    if (previous.app_id == settings.app_id && previous.secret == settings.secret)
                    {
                        existing.Name = item.name;
                        existing.Service.Update(next =>
                        {
                            next.enabled = settings.enabled;
                            next.attach_image = settings.attach_image;
                            next.user_enabled = settings.user_enabled;
                            next.group_enabled = settings.group_enabled;
                            next.user_openid = settings.user_openid;
                            next.group_openid = settings.group_openid;
                        }, save: false);
                        continue;
                    }
                    existing.Service.Dispose();
                }
                QQNotificationService service = _qqFactory(settings);
                QqChannel channel = new(item.id, item.name, service);
                service.Result += result => Emit(new AlertDispatchResult(channel.Id, channel.Name, AlertItem.QqProvider, true, result));
                service.Error += result => Emit(new AlertDispatchResult(channel.Id, channel.Name, AlertItem.QqProvider, false, result));
                _qqChannels[item.id] = channel;
            }
            foreach (string id in _qqChannels.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            {
                _qqChannels[id].Service.Dispose();
                _qqChannels.Remove(id);
            }
        }
    }

    public async Task DispatchAsync(string content, string title = "伊机控消息", CancellationToken cancellationToken = default,
        byte[]? image = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<Task> tasks = [];
        lock (_sync)
        {
            if (_disposed)
                return;
            foreach (AlertItem item in _items.Where(item => item.enable))
            {
                if (item.IsQq)
                {
                    QQNotificationService service = _qqChannels[item.id].Service;
                    service.ImageProvider = ImageProvider;
                    tasks.Add(WaitForQqAsync(service.DispatchAsync(content, title, image, cancellationToken)));
                }
                else
                {
                    tasks.Add(SendWebhookAsync(item, content, title, cancellationToken));
                }
            }
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// 测试发送：<paramref name="channel"/> 为空时测试所有已启用通道，否则按 id/provider/name 选择
    /// （显式选择时即使通道未启用也直接测试）。不改变当前配置，不触发全局 ChannelDispatched/OnResult。
    /// </summary>
    public async Task<IReadOnlyList<AlertDispatchResult>> TestAsync(string content, string title = "伊机控消息",
        string? channel = null, CancellationToken cancellationToken = default, byte[]? image = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<AlertItem> selected;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(channel))
            {
                selected = [.. _items.Where(item => item.enable)];
            }
            else
            {
                string key = channel.Trim();
                AlertItem[] byId = [.. _items.Where(item => string.Equals(item.id, key, StringComparison.OrdinalIgnoreCase))];
                AlertItem[] byProvider = byId.Length > 0 ? [] :
                    [.. _items.Where(item => string.Equals(item.provider, key, StringComparison.OrdinalIgnoreCase))];
                AlertItem[] byName = byId.Length > 0 || byProvider.Length > 0 ? [] :
                    [.. _items.Where(item => string.Equals(item.name, key, StringComparison.OrdinalIgnoreCase))];
                selected = [.. byId, .. byProvider, .. byName];
                if (selected.Count == 0) return [];
            }
        }
        Task<AlertDispatchResult>[] tasks = [.. selected.Select(item =>
            SendOneForTestAsync(item, content, title, image, cancellationToken))];
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<AlertDispatchResult> SendOneForTestAsync(AlertItem item, string content, string title,
        byte[]? image, CancellationToken cancellationToken)
    {
        if (!item.IsQq)
            return await SendAsync(item, content, title, cancellationToken).ConfigureAwait(false);

        QQNotificationSettings settings = (item.qq ?? new QQNotificationSettings()).Clone();
        settings.enabled = true;
        QQNotificationService service = _qqFactory(settings);
        AlertDispatchResult? captured = null;
        object gate = new();
        service.Result += result =>
        {
            lock (gate)
                captured = new AlertDispatchResult(item.id, item.name, AlertItem.QqProvider, true, result);
        };
        service.Error += result =>
        {
            lock (gate)
                captured = new AlertDispatchResult(item.id, item.name, AlertItem.QqProvider, false, result);
        };
        try
        {
            service.ImageProvider = ImageProvider;
            await service.DispatchAsync(content, title, image, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            service.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            service.Dispose();
            return new AlertDispatchResult(item.id, item.name, AlertItem.QqProvider, false, "推送失败",
                Redact(ex.Message, settings.secret, item.token));
        }
        AlertDispatchResult? result;
        lock (gate)
            result = captured;
        string lastError = service.LastError;
        service.Dispose();
        if (result != null)
            return result with { Detail = result.Detail == null ? null : Redact(result.Detail, settings.secret, item.token) };
        bool ok = string.IsNullOrWhiteSpace(lastError);
        return new AlertDispatchResult(item.id, item.name, AlertItem.QqProvider, ok,
            ok ? "推送成功" : Redact(lastError, settings.secret, item.token));
    }

    private async Task SendWebhookAsync(AlertItem item, string content, string title, CancellationToken cancellationToken)
    {
        AlertDispatchResult result = await SendAsync(item, content, title, cancellationToken).ConfigureAwait(false);
        Emit(result);
    }

    private async Task WaitForQqAsync(Task dispatch)
    {
        await dispatch.ConfigureAwait(false);
    }

    private async Task<AlertDispatchResult> SendAsync(AlertItem item, string content, string title, CancellationToken cancellationToken)
    {
        try
        {
            var url = ReplaceVariables(item.url, item.token, item.variables, content, title);
            var method = item.method.Equals("POST", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get;

            using var request = new HttpRequestMessage(method, url);

            if (item.headers != null)
            {
                foreach (var (key, value) in item.headers)
                {
                    request.Headers.TryAddWithoutValidation(key, ReplaceVariables(value, item.token, item.variables, content, title));
                }
            }

            if (method == HttpMethod.Post && !string.IsNullOrEmpty(item.body))
            {
                var body = ReplaceVariables(item.body, item.token, item.variables, content, title);
                var contentType = "application/json";

                if (item.headers != null)
                {
                    foreach (var (key, value) in item.headers)
                    {
                        if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        {
                            contentType = ReplaceVariables(value, item.token, item.variables, content, title);
                            break;
                        }
                    }
                }

                request.Content = new StringContent(body, Encoding.UTF8, contentType);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            var respBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
                return new AlertDispatchResult(item.id, item.name, item.provider, true, "推送成功");
            return new AlertDispatchResult(item.id, item.name, item.provider, false, "推送失败",
                Redact($"HTTP {(int)response.StatusCode} - {respBody}", item.token, item.headers?.GetValueOrDefault("Authorization")));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AlertDispatchResult(item.id, item.name, item.provider, false, "推送失败",
                Redact(ex.Message, item.token, item.headers?.GetValueOrDefault("Authorization")));
        }
    }

    private void Emit(AlertDispatchResult result)
    {
        lock (_sync)
        {
            if (_disposed) return;
        }
        string text = FormatResult(result);
        try { OnResult?.Invoke(this, text); } catch { }
        try { ChannelDispatched?.Invoke(this, result); } catch { }
    }

    private static string FormatResult(AlertDispatchResult result) =>
        result.Detail == null
            ? $"[{result.Name}] {result.Message}"
            : $"[{result.Name}] {result.Message}: {result.Detail}";

    private static string Redact(string text, params string?[] secrets)
    {
        foreach (string? secret in secrets)
        {
            if (string.IsNullOrEmpty(secret)) continue;
            text = text.Replace(secret, "***", StringComparison.Ordinal);
        }
        return text;
    }

    private static string ReplaceVariables(string template, string token, Dictionary<string, string> variables, string content, string title)
    {
        var result = template;

        result = result.Replace("{{token}}", token ?? "");
        result = result.Replace("{{content}}", HttpUtility.UrlEncode(content));
        result = result.Replace("{{title}}", HttpUtility.UrlEncode(title));

        if (variables != null)
        {
            foreach (var (key, value) in variables)
            {
                result = result.Replace($"{{{{{key}}}}}", value);
            }
        }

        return result;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (QqChannel channel in _qqChannels.Values)
                channel.Service.Dispose();
            _qqChannels.Clear();
            if (_ownsHttp)
                _http.Dispose();
        }
    }

    private sealed class QqChannel(string id, string name, QQNotificationService service)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public QQNotificationService Service { get; } = service;
    }
}