using EasyCon.Client;
using EasyCon.Core.Config;
using EasyCon.Protocol;
using EasyCon2.Avalonia.QQ;

namespace EasyCon2.Avalonia.Core.Tests;

[TestFixture]
public class QQNotificationViewModelTests
{
    private sealed class FakeAlertClient : IAlertClient
    {
        public int VerifyCalls;
        public TaskCompletionSource<bool> SecondVerifyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<AlertQqVerifyRequest, CancellationToken, Task<AlertQqVerifyResult>>? OnVerify { get; set; }

        public Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest request, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref VerifyCalls) > 1)
            {
                SecondVerifyStarted.TrySetResult(true);
                if (OnVerify != null)
                    return OnVerify(request, ct);
                return WaitForeverAsync(ct);
            }
            return OnVerify?.Invoke(request, ct) ?? Task.FromResult(new AlertQqVerifyResult(true));
        }

        private static async Task<AlertQqVerifyResult> WaitForeverAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new AlertQqVerifyResult(true);
        }

        public Task<AlertConfigDto> GetConfigAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertConfigDto> SaveConfigAsync(AlertConfigDto config, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertTestResultDto> TestAsync(AlertTestRequest? request = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertQqBindStatusDto> StartQqBindAsync(AlertQqBindRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertQqBindStatusDto> GetQqBindAsync(string operationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OkResponse> CancelQqBindAsync(string operationId, CancellationToken ct = default) =>
            Task.FromResult(new OkResponse(true));
    }

    private static QQNotificationViewModel CreateViewModel(FakeAlertClient alerts, QQNotificationSettings settings) =>
        new(settings, alerts, "qq", () => new AlertChannelDto(
            Id: "qq", Provider: "qq", Name: "qq bot", Enable: settings.enabled,
            Qq: new AlertQqSettingsDto(AppId: settings.app_id, Secret: settings.secret)));

    [Test]
    public async Task CancelingReverificationSynchronizesStatusAndDisablesBindingCommands()
    {
        FakeAlertClient alerts = new();
        QQNotificationSettings settings = new()
        {
            app_id = "app",
            secret = "secret",
            user_openid = "user",
        };
        using QQNotificationViewModel model = CreateViewModel(alerts, settings);
        await model.VerifyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(model.Verified && model.GetSettings().verified, Is.True);

        Task verification = model.VerifyCommand.ExecuteAsync(null);
        await alerts.SecondVerifyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(model.IsBusy, Is.True);
        model.CancelCommand.Execute(null);
        await verification.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(model.Verified, Is.EqualTo(model.GetSettings().verified).And.False);
            Assert.That(model.VerificationDisplay, Is.EqualTo("尚未验证凭据"));
            Assert.That(model.IsBusy, Is.False);
            Assert.That(model.BindUserCommand.CanExecute(null), Is.False);
            Assert.That(model.BindGroupCommand.CanExecute(null), Is.False);
            Assert.That(model.SendTestCommand.CanExecute(null), Is.False);
            Assert.That(model.VerifyCommand.CanExecute(null), Is.True);
            Assert.That(model.AppId, Is.EqualTo("app"));
            Assert.That(model.Secret, Is.EqualTo("secret"));
        });
    }

    [Test]
    public void ChangingCredentialsInvalidatesVerificationAndUpdatesBindingCommands()
    {
        FakeAlertClient alerts = new();
        QQNotificationSettings settings = new()
        {
            app_id = "app",
            secret = "secret",
            verified = true,
            user_openid = "user",
            enabled = true,
        };
        using QQNotificationViewModel model = CreateViewModel(alerts, settings);
        List<string?> changed = [];
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        Assert.That(model.BindUserCommand.CanExecute(null), Is.True);
        model.AppId = "other-app";
        Assert.Multiple(() =>
        {
            Assert.That(model.Verified, Is.False);
            Assert.That(model.Enabled, Is.False);
            Assert.That(model.UserOpenId, Is.Empty);
            Assert.That(model.BindUserCommand.CanExecute(null), Is.False);
            Assert.That(changed, Does.Contain(nameof(model.CanBind)));
        });
    }

    [Test]
    public void BusyStateDisablesSetupCommandsAndRefreshesCountdown()
    {
        FakeAlertClient alerts = new();
        QQNotificationSettings settings = new()
        {
            app_id = "app",
            secret = "secret",
            verified = true,
        };
        using QQNotificationViewModel model = CreateViewModel(alerts, settings);
        List<string?> changed = [];
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        model.IsBusy = true;
        model.BindingCode = "123456";
        model.BindingSeconds = 59;
        Assert.Multiple(() =>
        {
            Assert.That(model.VerifyCommand.CanExecute(null), Is.False);
            Assert.That(model.SendTestCommand.CanExecute(null), Is.False);
            Assert.That(model.SaveCommand.CanExecute(null), Is.False);
            Assert.That(model.CancelCommand.CanExecute(null), Is.True);
            Assert.That(model.HasBindingCode, Is.True);
            Assert.That(model.BindingCountdownDisplay, Does.Contain("59"));
            Assert.That(changed, Does.Contain(nameof(model.CanEdit)));
            Assert.That(changed, Does.Contain(nameof(model.HasBindingCode)));
            Assert.That(changed, Does.Contain(nameof(model.BindingCountdownDisplay)));
        });
    }
}