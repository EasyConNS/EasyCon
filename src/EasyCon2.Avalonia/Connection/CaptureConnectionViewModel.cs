using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Capture;
using EasyCon.Core.Services;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Services;
using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Connection;

/// <summary>
/// 视频源连接编排：源列表、采集 API 类型、连接/断开。
/// </summary>
public partial class CaptureConnectionViewModel : ObservableObject
{
    private readonly ICaptureService _captureService;
    private readonly ILogService _logService;
    private readonly IUiDispatcher _ui;
    private int _sourceRefreshVersion;

    [ObservableProperty]
    private ObservableCollection<string> _captureSourceOptions = new();

    [ObservableProperty]
    private string? _selectedCaptureSource;
    private HashSet<string> _availableSources = [];
    [ObservableProperty]
    private bool _selectionUnavailable;
    public string SelectionNotice => SelectionUnavailable ? "所选视频来源当前不可用，请刷新后重新选择" : "";
    partial void OnSelectedCaptureSourceChanged(string? value)
    {
        SelectionUnavailable = value != null && !_availableSources.Contains(value);
        OnPropertyChanged(nameof(SelectionNotice));
    }

    [ObservableProperty]
    private string _captureSourceStatus = L10nBridge.T("Text.Status.NotConnected");

    // 当前状态对应的资源键（语言切换后 RefreshLocalizedTexts 据此重算同状态的译文）
    private string _captureStatusKey = "Text.Status.NotConnected";

    [ObservableProperty]
    private bool _isConnectingCaptureSource = false;

    [ObservableProperty]
    private bool _isCaptureSourceConnected = false;

    [ObservableProperty]
    private string _captureSourceButtonText = L10nBridge.T("Text.Btn.ConnectCapture");

    [ObservableProperty]
    private ObservableCollection<string> _captureTypeOptions = new(CaptureBackends.GetBackendOptions());

    [ObservableProperty]
    private string _selectedCaptureType = "ANY";

    partial void OnSelectedCaptureTypeChanged(string value)
    {
        _captureService.CaptureType = CaptureBackends.NormalizeBackendName(value);
        _ = RefreshCaptureSourcesAsync();
        CaptureTypeChanged?.Invoke();
    }

    /// <summary>连接成功（父级借此自动打开监视器）。</summary>
    public event Action? CaptureConnected;

    /// <summary>采集 API 类型变化（父级借此持久化用户配置）。</summary>
    public event Action? CaptureTypeChanged;

    /// <summary>记录状态键并刷新状态文本（语言切换时按同状态重算译文）。</summary>
    private void SetCaptureStatus(string key)
    {
        _captureStatusKey = key;
        CaptureSourceStatus = L10nBridge.T(key);
    }

    /// <summary>语言切换后重算快照文本：状态保持当前状态不变，按钮按连接状态取对应文案。</summary>
    public void RefreshLocalizedTexts()
    {
        CaptureSourceStatus = L10nBridge.T(_captureStatusKey);
        CaptureSourceButtonText = L10nBridge.T(IsCaptureSourceConnected
            ? "Text.Btn.DisconnectCapture"
            : "Text.Btn.ConnectCapture");
    }

    public ICommand ConnectCaptureSourceCommand { get; }
    public IAsyncRelayCommand RefreshCaptureSourcesCommand { get; }

    public CaptureConnectionViewModel(ICaptureService captureService, ILogService logService, IUiDispatcher uiDispatcher)
    {
        _captureService = captureService;
        _logService = logService;
        _ui = uiDispatcher;

        ConnectCaptureSourceCommand = new AsyncRelayCommand(ConnectCaptureSource);
        RefreshCaptureSourcesCommand = new AsyncRelayCommand(RefreshCaptureSourcesAsync);

        _ = RefreshCaptureSourcesAsync();

        // 订阅视频源外部断开事件（事件可能在 SSE/后台线程触发，必须回到 UI 线程改 ObservableProperty，
        // 否则 Classes.connected/disconnected 绑定跨线程更新视觉属性会失效，状态栏/卡片颜色不切换）
        _captureService.ConnectionLost += () => _ui.Post(() =>
        {
            if (!IsCaptureSourceConnected) return;
            IsCaptureSourceConnected = false;
            SetCaptureStatus("Text.Status.Disconnected");
            CaptureSourceButtonText = L10nBridge.T("Text.Btn.ConnectCapture");
        });

        // 连接状态可能被外部改变（Flow/agent 经设备桥连接，或后台服务刚就绪）：
        // 以服务真实状态同步面板，并重新枚举视频源（启动时服务未就绪，列表需在就绪后填充）。
        _captureService.ConnectionStateChanged += () => _ui.Post(() =>
        {
            SyncFromService();
            _ = RefreshCaptureSourcesAsync();
        });
    }

    /// <summary>以 <see cref="ICaptureService.IsConnected"/> 为唯一事实源刷新面板状态。</summary>
    private void SyncFromService()
    {
        var connected = _captureService.IsConnected;
        IsCaptureSourceConnected = connected;
        SetCaptureStatus(connected ? "Text.Status.Connected" : "Text.Status.NotConnected");
        CaptureSourceButtonText = connected
            ? L10nBridge.T("Text.Btn.DisconnectCapture")
            : L10nBridge.T("Text.Btn.ConnectCapture");
        if (connected)
        {
            CaptureConnected?.Invoke();   // 与手动连接一致：父级借此自动打开监视器
        }
    }

    private async Task ConnectCaptureSource()
    {
        // 采集卡 native open 可达数秒，期间必须挡住重入：二次 TryConnect 会
        // Dispose 第一个 producer 后重开设备，部分采集卡会卡死在「连接中」
        if (IsConnectingCaptureSource)
            return;

        if (!string.IsNullOrEmpty(SelectedCaptureSource))
        {
            if (IsCaptureSourceConnected)
            {
                try
                {
                    // 采集循环可能阻塞在 Read 上，Dispose 最长等 5 秒，放后台避免冻结 UI
                    await _captureService.DisconnectAsync();
                }
                catch (Exception ex)
                {
                    _logService.AddLog(string.Format(L10nBridge.T("Text.Msg.DisconnectCaptureError"), ex.Message));
                }
                // 以服务端真实状态为唯一事实源回显：成功断开→未连接；若仍在停止(409)服务端快照仍连接，
                // 则保持连接态，避免乐观置 false 后又被快照翻回造成颜色与状态不一致。
                SyncFromService();
                return;
            }

            IsConnectingCaptureSource = true;
            SetCaptureStatus("Text.Status.Connecting");
            var sourceName = SelectedCaptureSource ?? "";
            // 连接/断开日志由服务端经 SSE 统一记录（成功/失败/已断开/正在停止），此处只更新 UI 状态，不重复写日志。

            try
            {
                // 后台执行 + await：消灭 fire-and-forget（原 CS4014），命令在连接完成前保持执行中
                var ok = await Task.Run(() => _captureService.TryConnect(sourceName));
                await _ui.InvokeAsync(() =>
                {
                    IsConnectingCaptureSource = false;
                    if (ok)
                    {
                        IsCaptureSourceConnected = true;
                        SetCaptureStatus("Text.Status.Connected");
                        CaptureSourceButtonText = L10nBridge.T("Text.Btn.DisconnectCapture");

                        CaptureConnected?.Invoke();
                    }
                    else
                    {
                        SetCaptureStatus("Text.Status.ConnectFailed");
                    }
                });
            }
            catch (Exception ex)
            {
                await _ui.InvokeAsync(() =>
                {
                    IsConnectingCaptureSource = false;
                    SetCaptureStatus("Text.Status.ConnectFailed");
                });
                _logService.AddLog(string.Format(L10nBridge.T("Text.Msg.CaptureError"), ex.Message));
            }
        }
    }

    public async Task RefreshCaptureSourcesAsync()
    {
        // 后台枚举避免阻塞 UI；server 未就绪时服务返回空列表，就绪后会再次触发刷新。
        int version = Interlocked.Increment(ref _sourceRefreshVersion);
        string[] captureSources = await Task.Run(_captureService.GetAvailableSources).ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (version != Volatile.Read(ref _sourceRefreshVersion)) return;
            ApplyCaptureSources(captureSources);
        }).ConfigureAwait(false);
    }

    private void ApplyCaptureSources(string[] captureSources)
    {
        _availableSources = [.. captureSources];
        CaptureSourceOptions = new ObservableCollection<string>(captureSources);
        // 下拉框只反映服务端实际枚举结果：无来源时为空，有来源时默认第一路。
        SelectedCaptureSource = captureSources.Length > 0 ? captureSources[0] : null;
        OnSelectedCaptureSourceChanged(SelectedCaptureSource);
    }
}