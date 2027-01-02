#nullable enable

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Client;
using EasyCon.Core.Services;
using EasyCon2.Avalonia.Markup;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// 用户配置页的后台 server 模块状态：由 IServerClient 的连接状态机驱动，
/// 显示连接状态与地址，并提供重启/停止命令。
/// </summary>
public partial class ServerStatusViewModel : ObservableObject
{
    private readonly IServerClient? _server;
    private readonly ILogService? _log;
    private ServerConnectionState _state = ServerConnectionState.Disconnected;
    private string? _error;

    [ObservableProperty]
    private bool _isServerConnected;

    [ObservableProperty]
    private bool _isServerStarting;

    [ObservableProperty]
    private bool _isServerStopped;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = L10n.T("Text.Status.Unavailable");

    [ObservableProperty]
    private string _address = "";

    [ObservableProperty]
    private string _tooltip = "";

    public IAsyncRelayCommand RestartCommand { get; }
    public IAsyncRelayCommand StopCommand { get; }

    public ServerStatusViewModel(IServerClient? server, IUiDispatcher uiDispatcher, ILogService? log = null)
    {
        _server = server;
        _log = log;
        RestartCommand = new AsyncRelayCommand(RestartAsync, () => _server != null && !IsBusy);
        StopCommand = new AsyncRelayCommand(StopAsync, () => _server != null && !IsBusy && _state != ServerConnectionState.Stopped);
        if (server != null)
        {
            server.StateChanged += state => uiDispatcher.Post(() => Apply(state, server.LastError));
            Apply(server.State, server.LastError);
            return;
        }
        RefreshLocalizedTexts();
    }

    private void Apply(ServerConnectionState state, string? error)
    {
        _state = state;
        _error = error;
        IsServerConnected = state == ServerConnectionState.Connected;
        IsServerStarting = state is ServerConnectionState.Connecting or ServerConnectionState.Reconnecting;
        IsServerStopped = state == ServerConnectionState.Stopped;
        RefreshLocalizedTexts();
        UpdateCommands();
    }

    private void UpdateCommands()
    {
        RestartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private async Task RestartAsync()
    {
        if (_server == null || IsBusy) return;
        IsBusy = true;
        UpdateCommands();
        try
        {
            await _server.RestartAsync();
        }
        catch (Exception ex)
        {
            _log?.AddLog($"重启后台服务失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            UpdateCommands();
        }
    }

    private async Task StopAsync()
    {
        if (_server == null || IsBusy) return;
        IsBusy = true;
        UpdateCommands();
        try
        {
            await _server.StopAsync();
        }
        catch (Exception ex)
        {
            _log?.AddLog($"停止后台服务失败: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
            UpdateCommands();
        }
    }

    public void RefreshLocalizedTexts()
    {
        string key = _state switch
        {
            ServerConnectionState.Connected => "Text.Status.Connected",
            ServerConnectionState.Connecting => "Text.Status.Connecting",
            ServerConnectionState.Reconnecting => "Text.Status.Reconnecting",
            ServerConnectionState.Incompatible => "Text.Status.Incompatible",
            ServerConnectionState.Stopped => "Text.Status.Stopped",
            _ => "Text.Status.Unavailable",
        };
        StatusText = L10n.T(key);
        Address = _server?.BaseUri.ToString().TrimEnd('/') ?? "";
        string hint = L10n.T("Text.Device.ServerHint");
        Tooltip = string.IsNullOrWhiteSpace(_error)
            ? $"{StatusText} · {Address}\n{hint}"
            : $"{StatusText} · {Address}\n{_error}\n{hint}";
    }
}