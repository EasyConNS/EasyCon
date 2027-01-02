using EasyCon.Client;
using EasyCon.Core.Config;
using EasyCon.Protocol;
using EasyCon2.Avalonia.AlertConfig;
using EasyCon2.Avalonia.QQ;
using AlertConfigType = EasyCon.Core.Config.AlertConfig;

namespace EasyCon2.Avalonia.Core.Tests;

[TestFixture]
public class AlertConfigViewModelTests
{
    private sealed class FakeAlertClient : IAlertClient
    {
        public AlertConfigDto? Stored { get; set; }
        public Exception? SaveError { get; set; }
        public int SaveCalls { get; private set; }

        public Task<AlertConfigDto> GetConfigAsync(CancellationToken ct = default) =>
            Task.FromResult(Stored ?? AlertDtoMapper.ToDto(ConfigManager.CreateDefaultAlert()));

        public Task<AlertConfigDto> SaveConfigAsync(AlertConfigDto config, CancellationToken ct = default)
        {
            if (SaveError != null)
                throw SaveError;
            SaveCalls++;
            Stored = config;
            return Task.FromResult(config);
        }

        public Task<AlertTestResultDto> TestAsync(AlertTestRequest? request = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertQqVerifyResult> VerifyQqAsync(AlertQqVerifyRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertQqBindStatusDto> StartQqBindAsync(AlertQqBindRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AlertQqBindStatusDto> GetQqBindAsync(string operationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OkResponse> CancelQqBindAsync(string operationId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    [TestCase(0)]
    [TestCase(-10)]
    public async Task SavingInvalidTimeoutUsesTheExistingDefault(int timeout)
    {
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(new AlertConfigType { timeout = timeout });

        Assert.That(await model.SaveAsync(), Is.True);
        Assert.That(client.Stored!.Timeout, Is.EqualTo(10));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SavingWebhookChangePreservesUnreadableCiphertextUnlessExplicitlyForgotten(bool forgetSecret)
    {
        const string ciphertext = "synthetic-unreadable-ciphertext";
        AlertConfigType original = ConfigManager.CreateDefaultAlert();
        AlertItem qq = original.alerts.Single(item => item.IsQq);
        qq.qq = new QQNotificationSettings
        {
            app_id = "app",
            user_openid = "user",
            remember_secret = true,
            protected_secret = ciphertext,
            load_error = "无法解密密文",
        };
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(original);
        QQNotificationViewModel qqModel = model.VisibleItems.Single(item => item.IsQq).Qq!;
        Assert.That(qqModel.CanRememberSecret, Is.True, "允许取消导入配置的记住密钥状态。");
        if (forgetSecret)
            qqModel.RememberSecret = false;
        model.VisibleItems[0].Token = "updated-webhook-token";
        Assert.That(await model.SaveAsync(), Is.True);

        AlertChannelDto savedQq = client.Stored!.Alerts![3];
        Assert.Multiple(() =>
        {
            Assert.That(savedQq.Qq!.ProtectedSecret, Is.EqualTo(forgetSecret ? "" : ciphertext));
            Assert.That(savedQq.Qq.RememberSecret, Is.EqualTo(!forgetSecret));
            Assert.That(client.Stored.Alerts![0].Token, Is.EqualTo("updated-webhook-token"));
        });
    }

    [Test]
    public async Task LoadedNullQqFields_CanBeDisplayedEditedAndSaved()
    {
        FakeAlertClient client = new()
        {
            Stored = new AlertConfigDto(1, 10,
            [
                new AlertChannelDto(Id: "qq-id", Provider: "qq", Name: "qq bot",
                    Qq: new AlertQqSettingsDto(AppId: null, ProtectedSecret: null, RememberSecret: true,
                        UserOpenId: null, GroupOpenId: null)),
            ]),
        };
        using AlertConfigViewModel model = new(client);
        await model.LoadAsync();
        QQNotificationViewModel qq = model.VisibleItems.Single().Qq!;
        Assert.Multiple(() =>
        {
            Assert.That(model.HasError, Is.False);
            Assert.That(qq.AppId, Is.Empty);
            Assert.That(qq.UserOpenIdDisplay, Is.EqualTo("尚未绑定私聊"));
            Assert.That(qq.GroupOpenIdDisplay, Is.EqualTo("尚未绑定群聊"));
        });
        qq.AppId = "edited-app";
        qq.UserOpenId = "edited-user";
        Assert.That(await model.SaveAsync(), Is.True);
        AlertChannelDto saved = client.Stored!.Alerts!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(saved.Id, Is.EqualTo("qq-id"));
            Assert.That(saved.Qq!.AppId, Is.EqualTo("edited-app"));
            Assert.That(saved.Qq.UserOpenId, Is.EqualTo("edited-user"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EditingCredentialsClearsPreviousCiphertext(bool changeAppId)
    {
        AlertItem original = AlertItem.CreateQq();
        original.qq = new QQNotificationSettings
        {
            app_id = "app",
            secret = changeAppId ? "" : "previous-secret",
            protected_secret = "previous-ciphertext",
            remember_secret = true,
        };
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(new AlertConfigType { alerts = [original] });
        QQNotificationViewModel qq = model.VisibleItems.Single().Qq!;
        if (changeAppId)
            qq.AppId = "other-app";
        else
            qq.Secret = "";
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(client.Stored!.Alerts!.Single().Qq!.ProtectedSecret, Is.Empty);
            Assert.That(original.qq.protected_secret, Is.EqualTo("previous-ciphertext"));
        });
    }

    [Test]
    public async Task QqEditsAndDeletion_AreAppliedOnlyByGlobalSave()
    {
        AlertConfigType original = ConfigManager.CreateDefaultAlert();
        AlertItem originalQq = original.alerts.Single(item => item.IsQq);
        originalQq.qq = new QQNotificationSettings { app_id = "app", secret = "secret", user_openid = "user" };
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(original);
        AlertItemViewModel qq = model.VisibleItems.Single(item => item.IsQq);
        qq.Enable = true;
        qq.Qq!.AttachImage = false;
        qq.Name = "我的 QQ";
        Assert.Multiple(() =>
        {
            Assert.That(client.Stored, Is.Null);
            Assert.That(originalQq.enable, Is.False);
            Assert.That(originalQq.name, Is.EqualTo("qq bot"));
            Assert.That(originalQq.qq.attach_image, Is.True);
        });
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(client.SaveCalls, Is.EqualTo(1));
            Assert.That(client.Stored!.Alerts!.Count, Is.EqualTo(4));
            AlertChannelDto savedQq = client.Stored.Alerts!.Single(item => item.Provider == AlertItem.QqProvider);
            Assert.That(savedQq.Enable, Is.True);
            Assert.That(savedQq.Qq!.AttachImage, Is.False);
            Assert.That(client.Stored.Timeout, Is.EqualTo(original.timeout));
        });

        qq.DeleteCommand.Execute(null);
        Assert.That(client.Stored!.Alerts!.Any(item => item.Provider == AlertItem.QqProvider), Is.True);
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.That(client.Stored.Alerts!.Any(item => item.Provider == AlertItem.QqProvider), Is.False);
    }

    [Test]
    public void DiscardingEditor_DoesNotApplyEditsOrDeleteOriginalItems()
    {
        AlertConfigType original = ConfigManager.CreateDefaultAlert();
        FakeAlertClient client = new();
        using (AlertConfigViewModel model = new(client))
        {
            model.Load(original);
            AlertItemViewModel qq = model.VisibleItems.Single(item => item.IsQq);
            qq.Qq!.AppId = "unsaved-app";
            qq.Qq.Secret = "unsaved-secret";
            model.VisibleItems[0].Token = "unsaved-token";
            qq.DeleteCommand.Execute(null);
        }
        Assert.Multiple(() =>
        {
            Assert.That(client.SaveCalls, Is.Zero);
            Assert.That(original.alerts.Count, Is.EqualTo(4));
            Assert.That(original.alerts[0].token, Is.Empty);
            Assert.That(original.alerts.Single(item => item.IsQq).qq!.app_id, Is.Empty);
        });
    }

    [Test]
    public async Task AddingQq_UsesSameListAndRequiresAllSelectedRecipientsBeforeEnabling()
    {
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(new AlertConfigType { timeout = 12 });
        model.AddItemCommand.Execute("qq");
        AlertItemViewModel qq = model.VisibleItems.Single();
        Assert.That(qq.IsExpanded && qq.IsQq && qq.Qq!.AttachImage, Is.True);
        Assert.That(await model.SaveAsync(), Is.True, "禁用的 QQ 配置不要求 URL、凭据或绑定。");
        qq.Qq!.AppId = "app";
        qq.Qq.Secret = "secret";
        qq.Qq.UserOpenId = "user";
        qq.Qq.GroupEnabled = true;
        qq.Enable = true;
        Assert.That(await model.SaveAsync(), Is.False);
        Assert.That(model.ErrorMessage, Does.Contain("所有勾选的接收方"));
        qq.Qq.GroupOpenId = "group";
        Assert.That(await model.SaveAsync(), Is.True);
        AlertConfigDto saved = client.Stored!;
        Assert.Multiple(() =>
        {
            Assert.That(saved.Alerts!.Single().Qq!.UserEnabled, Is.True);
            Assert.That(saved.Alerts!.Single().Qq!.GroupEnabled, Is.True);
            Assert.That(saved.Alerts!.Single().Qq!.GroupOpenId, Is.EqualTo("group"));
            Assert.That(saved.Alerts!.Single().Id, Is.Not.Empty);
            Assert.That(saved.Timeout, Is.EqualTo(12));
        });
    }

    [Test]
    public void BusyQq_DisablesGlobalSaveAndCredentialChangesClearTheSharedSwitch()
    {
        AlertItem qqItem = AlertItem.CreateQq();
        qqItem.enable = true;
        qqItem.qq = new QQNotificationSettings { app_id = "app", secret = "secret", user_openid = "user" };
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(new AlertConfigType { alerts = [qqItem] });
        AlertItemViewModel qq = model.VisibleItems.Single();
        List<string?> changed = [];
        model.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        qq.Qq!.IsBusy = true;
        Assert.Multiple(() =>
        {
            Assert.That(model.CanSave, Is.False);
            Assert.That(qq.CanEdit, Is.False);
            Assert.That(model.SaveAsync().GetAwaiter().GetResult(), Is.False);
            Assert.That(client.SaveCalls, Is.Zero);
            Assert.That(changed, Does.Contain(nameof(model.CanSave)));
        });
        qq.Qq.IsBusy = false;
        qq.Qq.Secret = "other-secret";
        Assert.Multiple(() =>
        {
            Assert.That(model.CanSave, Is.True);
            Assert.That(qq.Enable, Is.False);
            Assert.That(qq.Qq.Enabled, Is.False);
        });
    }

    [Test]
    public async Task MigratedSixthQq_CanBeShownEditedDisabledAndDeletedWithoutLosingExistingItems()
    {
        AlertItem qqItem = AlertItem.CreateQq();
        qqItem.enable = true;
        qqItem.qq = new QQNotificationSettings { app_id = "app", secret = "secret", user_openid = "user" };
        AlertConfigType original = new()
        {
            schema_version = 1,
            alerts = Enumerable.Range(0, 5).Select(i => new AlertItem
            {
                name = "已有推送-" + i,
                url = "https://example.com/notify",
                token = "token-" + i,
            }).Append(qqItem).ToList(),
        };
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(original);
        Assert.Multiple(() =>
        {
            Assert.That(model.HiddenCount, Is.EqualTo(1));
            Assert.That(model.ShowAllItemsCommand.CanExecute(null), Is.True);
        });
        model.ShowAllItemsCommand.Execute(null);
        AlertItemViewModel qq = model.VisibleItems.Single(item => item.IsQq);
        Assert.Multiple(() =>
        {
            Assert.That(model.VisibleItems.Count, Is.EqualTo(6));
            Assert.That(model.HasHiddenItems, Is.False);
            Assert.That(model.ShowAllItemsCommand.CanExecute(null), Is.False);
            Assert.That(model.CanAdd, Is.False);
            Assert.That(qq.Enable, Is.True);
        });
        qq.Enable = false;
        qq.Name = "已迁入的 QQ";
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(client.Stored!.Alerts!.Count, Is.EqualTo(6));
            Assert.That(client.Stored.Alerts![5].Enable, Is.False);
            Assert.That(client.Stored.Alerts![5].Name, Is.EqualTo("已迁入的 QQ"));
            Assert.That(qqItem.enable, Is.True);
        });
        qq.DeleteCommand.Execute(null);
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(client.Stored!.Alerts!.Any(item => item.Provider == AlertItem.QqProvider), Is.False);
            Assert.That(client.Stored.Alerts!.Select(item => item.Token), Is.EqualTo(original.alerts.Take(5).Select(item => item.token)));
            Assert.That(client.Stored.Alerts!.Select(item => item.Name), Is.EqualTo(original.alerts.Take(5).Select(item => item.name)));
        });
    }

    [Test]
    public async Task MigrationWarning_IsDisplayedAndClearedAfterSuccessfulSave()
    {
        AlertConfigType config = ConfigManager.CreateDefaultAlert();
        config.load_error = "推送配置迁移未能保存，请稍后重新保存。";
        FakeAlertClient client = new();
        using AlertConfigViewModel model = new(client);
        model.Load(config);
        Assert.Multiple(() =>
        {
            Assert.That(model.HasError, Is.True);
            Assert.That(model.ErrorMessage, Is.EqualTo(config.load_error));
        });
        Assert.That(await model.SaveAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(model.HasError, Is.False);
            Assert.That(model.ErrorMessage, Is.Empty);
            Assert.That(client.Stored!.LoadError, Is.Null);
        });
    }

    [Test]
    public async Task SaveFailure_KeepsTheEditorOpenAndDisplaysError()
    {
        bool closed = false;
        FakeAlertClient client = new() { SaveError = new IOException("磁盘不可写") };
        using AlertConfigViewModel model = new(client)
        {
            OnSaveCallback = () => closed = true,
        };
        model.Load(ConfigManager.CreateDefaultAlert());
        Assert.That(await model.SaveAsync(), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(model.ErrorMessage, Does.Contain("磁盘不可写"));
        });
    }
}