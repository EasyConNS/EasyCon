using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Core.Services;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Services;
using EasyDevice.Connection;
using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Connection;

/// <summary>
/// 单片机（串口）连接编排：串口列表、连接/自动连接、远程运行与停止。
/// </summary>
public partial class SwitchConnectionViewModel : ObservableObject
{
    private readonly IDeviceService _deviceService;
    private readonly ILogService _logService;
    private readonly IUiDispatcher _ui;
    private int _portRefreshVersion;

    [ObservableProperty]
    private ObservableCollection<string> _serialPortOptions = new();

    [ObservableProperty]
    private string? _selectedSerialPort;
    private HashSet<string> _availablePorts = [];
    [ObservableProperty]
    private bool _selectionUnavailable;
    public string SelectionNotice => SelectionUnavailable ? "所选通信端口当前不可用，请刷新后重新选择" : "";
    partial void OnSelectedSerialPortChanged(string? value)
    {
        // 桥接地址来自显式配置，不参与物理串口枚举；是否可连接由连接尝试确认。
        SelectionUnavailable = value != null && !IsBridgeEndpoint(value) && !_availablePorts.Contains(value);
        OnPropertyChanged(nameof(SelectionNotice));
    }

    /// <summary>桥接地址来自显式配置，不参与物理串口枚举。</summary>
    public static bool IsBridgeEndpoint(string? value)
    {
        if (value == null) return false;
        try { return ConnectionEndpoint.Parse(value).Transport == ConnectionTransport.TcpBridge; }
        catch (ArgumentException) { return false; }
    }

    [ObservableProperty]
    private string _nintendoSwitchStatus = L10nBridge.T("Text.Status.NotConnected");

    // 当前状态对应的资源键，供语言切换后重算同状态的译文
    private string _switchStatusKey = "Text.Status.NotConnected";

    [ObservableProperty]
    private bool _isConnectingNintendoSwitch = false;

    [ObservableProperty]
    private bool _isNintendoSwitchConnected = false;

    [ObservableProperty]
    private string _nintendoSwitchButtonText = L10nBridge.T("Text.Btn.ConnectSwitch");

    /// <summary>设备在连接状态下从外部断开（拔线等），供父级联动复位录制等状态。</summary>
    public event Action? DeviceLost;

    /// <summary>记录状态键并刷新状态文本，语言切换时按同状态重算译文。</summary>
    private void SetSwitchStatus(string key)
    {
        _switchStatusKey = key;
        NintendoSwitchStatus = L10nBridge.T(key);
    }

    /// <summary>语言切换后重算快照文本：状态保持当前状态不变，按钮按连接状态取对应文案。</summary>
    public void RefreshLocalizedTexts()
    {
        SetSwitchStatus(_switchStatusKey);
        NintendoSwitchButtonText = L10nBridge.T(IsNintendoSwitchConnected
            ? "Text.Btn.DisconnectSwitch"
            : "Text.Btn.ConnectSwitch");
    }

    public ICommand ConnectNintendoSwitchCommand { get; }
    public ICommand AutoConnectNintendoSwitchCommand { get; }
    public IAsyncRelayCommand RefreshSerialPortsCommand { get; }
    public ICommand RemoteRunCommand { get; }
    public ICommand RemoteStopCommand { get; }

    /// <summary>功能中心页面左下角显示的操作状态。</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>每次操作完成后显式通知状态文本（相同文案重复执行也会刷新）。</summary>
    public event Action<string>? StatusReported;

    public SwitchConnectionViewModel(IDeviceService deviceService, ILogService logService, IUiDispatcher uiDispatcher)
    {
        _deviceService = deviceService;
        _logService = logService;
        _ui = uiDispatcher;

        ConnectNintendoSwitchCommand = new AsyncRelayCommand(ConnectNintendoSwitch);
        AutoConnectNintendoSwitchCommand = new RelayCommand(AutoConnectNintendoSwitch);
        RefreshSerialPortsCommand = new AsyncRelayCommand(RefreshSerialPortsAsync);
        RemoteRunCommand = new AsyncRelayCommand(RemoteRunAsync);
        RemoteStopCommand = new AsyncRelayCommand(RemoteStopAsync);

        _ = RefreshSerialPortsAsync();

        // 订阅设备外部断开事件（事件可能在后台线程触发，回到 UI 线程改 ObservableProperty，
        // 否则 Classes.connected/disconnected 绑定跨线程更新视觉属性会失效，状态栏/卡片颜色不切换）
        _deviceService.ConnectionLost += () => _ui.Post(() =>
        {
            if (!IsNintendoSwitchConnected) return;
            IsNintendoSwitchConnected = false;
            SetSwitchStatus("Text.Status.Disconnected");
            NintendoSwitchButtonText = L10nBridge.T("Text.Btn.ConnectSwitch");
            DeviceLost?.Invoke();
        });

        // 连接状态可能被外部改变（Flow/agent 经设备桥连接，或后台服务刚就绪）：
        // 以服务真实状态同步面板，并重新枚举串口（启动时服务未就绪，列表需在就绪后填充）。
        _deviceService.ConnectionStateChanged += () => _ui.Post(() =>
        {
            SyncFromService();
            _ = RefreshSerialPortsAsync();
        });
    }

    /// <summary>以 <see cref="IDeviceService.IsConnected"/> 为唯一事实源刷新面板状态。</summary>
    private void SyncFromService()
    {
        var connected = _deviceService.IsConnected;
        IsNintendoSwitchConnected = connected;
        SetSwitchStatus(connected ? "Text.Status.Connected" : "Text.Status.NotConnected");
        NintendoSwitchButtonText = connected
            ? L10nBridge.T("Text.Btn.DisconnectSwitch")
            : L10nBridge.T("Text.Btn.ConnectSwitch");
    }

    private async Task ConnectNintendoSwitch()
    {
        // 连接在后台 Task.Run 执行，期间按钮仍可点击，必须挡住重入（防并发打开串口）
        if (IsConnectingNintendoSwitch)
            return;

        if (!string.IsNullOrEmpty(SelectedSerialPort))
        {
            if (IsNintendoSwitchConnected)
            {
                IsConnectingNintendoSwitch = true;
                try { await Task.Run(_deviceService.Disconnect); }
                finally
                {
                    await _ui.InvokeAsync(() =>
                    {
                        IsConnectingNintendoSwitch = false;
                        SyncFromService();
                    });
                }
                return;
            }

            IsConnectingNintendoSwitch = true;
            SetSwitchStatus("Text.Status.Connecting");

            var port = SelectedSerialPort;
            Task.Run(() =>
            {
                try
                {
                    var ok = _deviceService.TryConnect(port);

                    _ui.Post(() =>
                    {
                        IsConnectingNintendoSwitch = false;
                        if (ok)
                        {
                            IsNintendoSwitchConnected = true;
                            SetSwitchStatus("Text.Status.Connected");
                            NintendoSwitchButtonText = L10nBridge.T("Text.Btn.DisconnectSwitch");
                        }
                        else
                        {
                            SetSwitchStatus("Text.Status.ConnectFailed");
                        }
                    });
                }
                catch (Exception ex)
                {
                    _ui.Post(() =>
                    {
                        IsConnectingNintendoSwitch = false;
                        SetSwitchStatus("Text.Status.ConnectFailed");
                        _logService.AddLog(string.Format(L10nBridge.T("Text.Msg.ConnectSwitchError"), ex.Message));
                    });
                }
            });
        }
    }

    private void AutoConnectNintendoSwitch()
    {
        if (IsNintendoSwitchConnected || IsConnectingNintendoSwitch) return;

        IsConnectingNintendoSwitch = true;
        SetSwitchStatus("Text.Status.AutoConnecting");
        // 连接日志由服务端经 SSE 统一记录（起始/成功/失败汇总），此处只更新 UI 状态，不重复写日志。

        Task.Run(() =>
        {
            try
            {
                var connectedPort = _deviceService.AutoConnect();
                _ui.Post(() =>
                {
                    IsConnectingNintendoSwitch = false;
                    if (connectedPort != null)
                    {
                        IsNintendoSwitchConnected = true;
                        SelectedSerialPort = connectedPort;
                        SetSwitchStatus("Text.Status.Connected");
                        NintendoSwitchButtonText = L10nBridge.T("Text.Btn.DisconnectSwitch");
                    }
                    else
                    {
                        SetSwitchStatus("Text.Status.AutoConnectFailed");
                    }
                });
            }
            catch (Exception ex)
            {
                _ui.Post(() =>
                {
                    IsConnectingNintendoSwitch = false;
                    SetSwitchStatus("Text.Status.AutoConnectFailed");
                    _logService.AddLog(string.Format(L10nBridge.T("Text.Msg.AutoConnectError"), ex.Message));
                });
            }
        });
    }

    public async Task RefreshSerialPortsAsync()
    {
        // 后台枚举避免阻塞 UI；server 未就绪时服务返回空列表，就绪后会再次触发刷新。
        int version = Interlocked.Increment(ref _portRefreshVersion);
        string[] ports = await Task.Run(_deviceService.GetAvailablePorts).ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (version != Volatile.Read(ref _portRefreshVersion)) return;
            ApplySerialPorts(ports);
        }).ConfigureAwait(false);
    }

    private void ApplySerialPorts(string[] ports)
    {
        _availablePorts = [.. ports];
        var oldSelected = SelectedSerialPort;
        SerialPortOptions = new ObservableCollection<string>(ports);
        if (oldSelected != null && IsBridgeEndpoint(oldSelected))
        {
            // 显式配置的桥接地址保留在列表中，不当作过期物理串口清掉。
            SerialPortOptions.Add(oldSelected);
            SelectedSerialPort = oldSelected;
        }
        else
        {
            // 下拉框只反映服务端实际枚举结果：无串口时为空，有串口时默认第一路。
            SelectedSerialPort = ports.Length > 0 ? ports[0] : null;
        }
        OnSelectedSerialPortChanged(SelectedSerialPort);
    }

    private Task ShowStatusAsync(string key, params object[] args) => _ui.InvokeAsync(() =>
    {
        string text = L10nBridge.T(key);
        StatusMessage = args.Length == 0 ? text : string.Format(text, args);
        StatusReported?.Invoke(StatusMessage);
    });

    private async Task RemoteRunAsync()
    {
        if (!IsNintendoSwitchConnected)
        {
            await ShowStatusAsync("Text.Msg.ConnectFirst");
            return;
        }

        try
        {
            bool ok = (await _deviceService.CommandAsync(new("remote-start"))).Ok;
            await ShowStatusAsync(ok ? "Text.Msg.RemoteRunOk" : "Text.Msg.RemoteRunFail");
        }
        catch (Exception ex)
        {
            await ShowStatusAsync("Text.Msg.RemoteRunError", ex.Message);
        }
    }

    private async Task RemoteStopAsync()
    {
        if (!IsNintendoSwitchConnected)
        {
            await ShowStatusAsync("Text.Msg.ConnectFirst");
            return;
        }

        try
        {
            bool ok = (await _deviceService.CommandAsync(new("remote-stop"))).Ok;
            await ShowStatusAsync(ok ? "Text.Msg.RemoteStopOk" : "Text.Msg.RemoteStopFail");
        }
        catch (Exception ex)
        {
            await ShowStatusAsync("Text.Msg.RemoteStopError", ex.Message);
        }
    }
}