using EasyCon.Core.Config;
using EasyCon.Protocol;
using AlertConfigType = EasyCon.Core.Config.AlertConfig;

namespace EasyCon2.Avalonia.AlertConfig;

/// <summary>UI 告警编辑模型（<see cref="AlertConfig"/>）与协议 DTO 的显式映射。</summary>
public static class AlertDtoMapper
{
    public static AlertConfigType FromDto(AlertConfigDto dto)
    {
        return new AlertConfigType
        {
            schema_version = dto.SchemaVersion,
            timeout = dto.Timeout,
            alerts = [.. (dto.Alerts ?? []).Select(FromChannelDto)],
            load_error = dto.LoadError ?? "",
        };
    }

    public static AlertConfigDto ToDto(AlertConfigType config)
    {
        return new AlertConfigDto(
            SchemaVersion: config.schema_version > 0 ? config.schema_version : 1,
            Timeout: config.timeout,
            Alerts: [.. config.alerts.Select(ToChannelDto)],
            LoadError: string.IsNullOrEmpty(config.load_error) ? null : config.load_error);
    }

    public static AlertItem FromChannelDto(AlertChannelDto dto)
    {
        AlertItem item = new()
        {
            id = dto.Id ?? "",
            provider = string.IsNullOrWhiteSpace(dto.Provider) ? AlertItem.WebhookProvider : dto.Provider,
            name = dto.Name ?? "",
            enable = dto.Enable,
            method = string.IsNullOrWhiteSpace(dto.Method) ? "GET" : dto.Method,
            url = dto.Url ?? "",
            token = dto.Token ?? "",
            body = dto.Body ?? "",
            headers = dto.Headers == null ? null : new Dictionary<string, string>(dto.Headers, StringComparer.Ordinal),
            variables = dto.Variables == null ? null : new Dictionary<string, string>(dto.Variables, StringComparer.Ordinal),
        };
        if (item.IsQq)
        {
            AlertQqSettingsDto qq = dto.Qq ?? new AlertQqSettingsDto();
            item.qq = new QQNotificationSettings
            {
                app_id = qq.AppId ?? "",
                secret = qq.Secret ?? "",
                protected_secret = qq.ProtectedSecret ?? "",
                remember_secret = qq.RememberSecret,
                user_openid = qq.UserOpenId ?? "",
                group_openid = qq.GroupOpenId ?? "",
                user_enabled = qq.UserEnabled,
                group_enabled = qq.GroupEnabled,
                attach_image = qq.AttachImage,
                enabled = qq.Enabled,
                verified = qq.Verified,
                has_secret = qq.HasSecret,
                load_error = qq.LoadError ?? "",
            };
        }
        return item;
    }

    public static AlertChannelDto ToChannelDto(AlertItem item)
    {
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
            Qq: item.IsQq ? ToQqDto(item.qq ?? new QQNotificationSettings(), item.enable) : null);
    }

    public static AlertQqSettingsDto ToQqDto(QQNotificationSettings settings, bool enabled)
    {
        return new AlertQqSettingsDto(
            AppId: settings.app_id,
            Secret: settings.secret,
            ProtectedSecret: settings.protected_secret,
            RememberSecret: settings.remember_secret,
            UserOpenId: settings.user_openid,
            GroupOpenId: settings.group_openid,
            UserEnabled: settings.user_enabled,
            GroupEnabled: settings.group_enabled,
            AttachImage: settings.attach_image,
            Enabled: enabled,
            Verified: settings.verified,
            HasSecret: settings.secret.Length > 0 || settings.has_secret,
            LoadError: string.IsNullOrEmpty(settings.load_error) ? null : settings.load_error);
    }
}