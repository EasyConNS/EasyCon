using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Client;
using EasyCon.Core.Config;
using EasyCon.Protocol;

namespace EasyCon2.Avalonia.QQ;

/// <summary>
/// QQ 通道草稿编辑：验证凭据/绑定接收方/发送测试经 server 执行，结果仅回填当前编辑项，
/// 点击全局保存前不写入 server alert.json。
/// </summary>
public partial class QQNotificationViewModel : ObservableObject, IDisposable
{
    private readonly IAlertClient _alerts;
    private readonly string _channelId;
    private readonly Func<AlertChannelDto> _buildChannel;
    private string _protectedSecret = "";
    private bool _hasSavedSecret;
    private bool _suppressChanges;
    private bool _disposed;
    private CancellationTokenSource? _operationCts;
    private string? _bindOperationId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanVerify))]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand))]
    private string _appId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanVerify))]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand))]
    private string _secret = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRememberSecret))]
    private bool _rememberSecret;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UserOpenIdDisplay))]
    private string _userOpenId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupOpenIdDisplay))]
    private string _groupOpenId = "";

    [ObservableProperty] private bool _userEnabled = true;
    [ObservableProperty] private bool _groupEnabled;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _attachImage = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanBind), nameof(VerificationDisplay))]
    [NotifyCanExecuteChangedFor(nameof(BindUserCommand), nameof(BindGroupCommand), nameof(SendTestCommand))]
    private bool _verified;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanVerify), nameof(CanBind), nameof(CanRememberSecret))]
    [NotifyCanExecuteChangedFor(nameof(VerifyCommand), nameof(BindUserCommand), nameof(BindGroupCommand),
        nameof(SendTestCommand), nameof(SaveCommand), nameof(CancelCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBindingCode))]
    private string _bindingCode = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BindingCountdownDisplay))]
    private int _bindingSeconds;

    [ObservableProperty] private string _feedback = "";
    [ObservableProperty] private bool _feedbackIsError;

    public QQNotificationViewModel(QQNotificationSettings settings, IAlertClient alerts, string channelId,
        Func<AlertChannelDto> buildChannel)
    {
        _alerts = alerts;
        _channelId = channelId;
        _buildChannel = buildChannel;
        Load(settings);
        if (!string.IsNullOrWhiteSpace(settings.load_error))
            ShowError(settings.load_error);
    }

    public string BindingCountdownDisplay => BindingSeconds > 0 ? $"剩余 {BindingSeconds} 秒" : "正在更新绑定码…";
    public string VerificationDisplay => Verified ? "凭据已验证" : "尚未验证凭据";
    public string UserOpenIdDisplay => UserOpenId.Length > 0 ? "OpenID：" + UserOpenId : "尚未绑定私聊";
    public string GroupOpenIdDisplay => GroupOpenId.Length > 0 ? "OpenID：" + GroupOpenId : "尚未绑定群聊";
    public bool HasBindingCode => BindingCode.Length > 0;
    public bool CanEdit => !IsBusy;
    public bool CanVerify => CanEdit && !string.IsNullOrWhiteSpace(AppId) && (!string.IsNullOrWhiteSpace(Secret) || _hasSavedSecret);
    public bool CanBind => Verified && CanEdit;
    public bool CanRememberSecret => CanEdit && (OperatingSystem.IsWindows() || RememberSecret);

    public bool IsReadyForEnable
    {
        get
        {
            QQNotificationSettings settings = GetSettings();
            if (string.IsNullOrWhiteSpace(settings.secret) && !_hasSavedSecret)
                return false;
            if (string.IsNullOrWhiteSpace(settings.secret))
                settings.secret = "server-stored";
            return settings.IsReady();
        }
    }

    partial void OnAppIdChanged(string value)
    {
        if (_suppressChanges)
            return;
        _protectedSecret = "";
        _hasSavedSecret = false;
        Verified = false;
        Enabled = false;
        UserOpenId = "";
        GroupOpenId = "";
    }

    partial void OnSecretChanged(string value)
    {
        if (_suppressChanges)
            return;
        _protectedSecret = "";
        _hasSavedSecret = value.Length > 0;
        Verified = false;
        Enabled = false;
    }

    partial void OnRememberSecretChanged(bool value)
    {
        if (_suppressChanges)
            return;
        if (!value)
            _protectedSecret = "";
    }

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private async Task VerifyAsync()
    {
        if (!BeginOperation(out CancellationTokenSource cts))
            return;
        try
        {
            IsBusy = true;
            Verified = false;
            AlertQqVerifyResult result = await _alerts.VerifyQqAsync(
                new AlertQqVerifyRequest(AppId.Trim(), EffectiveSecret(), _channelId), cts.Token);
            Verified = result.Verified;
            ShowMessage("凭据验证成功，可以继续绑定接收方。");
        }
        catch (OperationCanceledException)
        {
            Verified = false;
            ShowMessage("操作已取消。");
        }
        catch (Exception ex)
        {
            Verified = false;
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            EndOperation();
        }
    }

    [RelayCommand(CanExecute = nameof(CanBind))]
    private async Task BindUserAsync() => await BindAsync(QQNotificationTargetKind.User);

    [RelayCommand(CanExecute = nameof(CanBind))]
    private async Task BindGroupAsync() => await BindAsync(QQNotificationTargetKind.Group);

    [RelayCommand(CanExecute = nameof(CanBind))]
    private async Task SendTestAsync()
    {
        try
        {
            IsBusy = true;
            AlertChannelDto draft = _buildChannel();
            AlertTestResultDto result = await _alerts.TestAsync(new AlertTestRequest(Channel: draft.Id, ChannelConfig: draft));
            if (result.Ok)
            {
                ShowMessage("图文测试发送成功，请在 QQ 中确认文字和图片均已收到。");
            }
            else
            {
                string detail = result.Detail
                    ?? string.Join("；", result.Results.Where(r => !r.Ok).Select(r =>
                        string.IsNullOrWhiteSpace(r.Detail) ? $"{r.Name}: {r.Message}" : $"{r.Name}: {r.Message} ({r.Detail})"));
                ShowError("图文测试发送失败：" + (detail.Length > 0 ? detail : "请检查 QQ 配置。"));
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage("操作已取消。已提交的消息请在 QQ 中核对。");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private void Save()
    {
        try
        {
            ShowMessage("QQ 通知配置已保存。");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel()
    {
        _operationCts?.Cancel();
        if (_bindOperationId is { Length: > 0 } operationId)
        {
            _ = _alerts.CancelQqBindAsync(operationId).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private async Task BindAsync(QQNotificationTargetKind kind)
    {
        if (!BeginOperation(out CancellationTokenSource cts))
            return;
        try
        {
            IsBusy = true;
            BindingCode = "";
            BindingSeconds = 0;
            string target = kind == QQNotificationTargetKind.User ? "user" : "group";
            AlertQqBindStatusDto status = await _alerts.StartQqBindAsync(
                new AlertQqBindRequest(AppId.Trim(), EffectiveSecret(), target, _channelId), cts.Token);
            _bindOperationId = status.OperationId;
            ApplyBindingStatus(status);
            while (status.State == "running")
            {
                await Task.Delay(250, cts.Token);
                status = await _alerts.GetQqBindAsync(status.OperationId, cts.Token);
                ApplyBindingStatus(status);
            }
            if (status.State == "succeeded")
            {
                if (kind == QQNotificationTargetKind.User)
                {
                    UserOpenId = status.OpenId ?? UserOpenId;
                    UserEnabled = true;
                }
                else
                {
                    GroupOpenId = status.OpenId ?? GroupOpenId;
                    GroupEnabled = true;
                }
                ShowMessage(kind == QQNotificationTargetKind.User ? "QQ 私聊绑定成功。" : "QQ 群聊绑定成功。");
            }
            else if (status.State == "cancelled")
            {
                ShowMessage("绑定已取消。");
            }
            else
            {
                ShowError(status.Error ?? status.Message ?? "QQ 绑定失败。");
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage("绑定已取消。");
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            IsBusy = false;
            BindingCode = "";
            BindingSeconds = 0;
            _bindOperationId = null;
            EndOperation();
        }
    }

    private bool BeginOperation(out CancellationTokenSource cts)
    {
        if (_disposed)
        {
            cts = new CancellationTokenSource();
            cts.Dispose();
            return false;
        }
        cts = new CancellationTokenSource();
        _operationCts = cts;
        return true;
    }

    private void EndOperation()
    {
        _operationCts?.Dispose();
        _operationCts = null;
    }

    private string EffectiveSecret()
    {
        return Secret.Trim();
    }

    private void ApplyBindingStatus(AlertQqBindStatusDto status)
    {
        if (status.State != "running")
            return;
        BindingCode = status.Code ?? "";
        BindingSeconds = status.Seconds;
        if (!string.IsNullOrWhiteSpace(status.Message))
            ShowMessage(status.Message);
    }

    public QQNotificationSettings GetSettings() => new()
    {
        app_id = AppId.Trim(),
        secret = Secret.Trim(),
        protected_secret = _protectedSecret,
        remember_secret = RememberSecret,
        user_openid = UserOpenId.Trim(),
        group_openid = GroupOpenId.Trim(),
        user_enabled = UserEnabled,
        group_enabled = GroupEnabled,
        enabled = Enabled,
        attach_image = AttachImage,
        verified = Verified,
        has_secret = _hasSavedSecret || Secret.Trim().Length > 0,
    };

    private void Load(QQNotificationSettings settings)
    {
        if (_disposed)
            return;
        _suppressChanges = true;
        try
        {
            _protectedSecret = settings.protected_secret;
            _hasSavedSecret = settings.has_secret || settings.secret.Length > 0;
            AppId = settings.app_id;
            Secret = settings.secret;
            RememberSecret = settings.remember_secret;
            UserOpenId = settings.user_openid;
            GroupOpenId = settings.group_openid;
            UserEnabled = settings.user_enabled;
            GroupEnabled = settings.group_enabled;
            Enabled = settings.enabled;
            AttachImage = settings.attach_image;
            Verified = settings.verified;
        }
        finally
        {
            _suppressChanges = false;
        }
    }

    private void ShowMessage(string message)
    {
        Feedback = message;
        FeedbackIsError = false;
    }

    private void ShowError(string message)
    {
        Feedback = message;
        FeedbackIsError = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _operationCts?.Cancel();
        _operationCts?.Dispose();
        _operationCts = null;
    }
}