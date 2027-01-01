using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Services;
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Connection;

/// <summary>
/// 本地编译与烧录脚本；版本校验和设备写入由服务端在同一条命令内执行。
/// </summary>
public partial class FlashFirmwareViewModel : ObservableObject
{
    private readonly IDeviceService _deviceService;
    private readonly IScriptCompilerService _scriptService;
    private readonly IUiDispatcher _ui;
    private readonly Func<string?> _getEditorText;
    private readonly Func<string?> _getScriptPath;
    private readonly Func<string?> _getProjectDirectory;

    /// <summary>正在执行烧录/清除烧录等长耗时串口操作，期间禁止其它设备命令。</summary>
    [ObservableProperty]
    private bool _isFlashing = false;

    public ICommand CompileFlashCommand { get; }
    public ICommand ClearFlashCommand { get; }
    public ICommand ConfirmExportCommand { get; }
    public ICommand CancelExportCommand { get; }

    /// <summary>功能中心页面左下角显示的操作状态。</summary>
    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>每次操作完成后显式通知状态文本（相同文案重复执行也会刷新）。</summary>
    public event Action<string>? StatusReported;

    // ── 双格式导出选择弹框（灰色蒙版模态）──
    [ObservableProperty]
    private bool _isExportDialogOpen;
    [ObservableProperty]
    private bool _can10B;
    [ObservableProperty]
    private bool _canVmn1;
    [ObservableProperty]
    private string? _reason10B;
    [ObservableProperty]
    private string? _reasonVmn1;
    [ObservableProperty]
    private EcxFormat _selectedFormat;

    public FlashFirmwareViewModel(IDeviceService deviceService, IScriptCompilerService scriptService, ILogService logService, Func<string?> getEditorText, Func<string?> getScriptPath, IUiDispatcher uiDispatcher)
        : this(deviceService, scriptService, logService, getEditorText, getScriptPath, () => null, uiDispatcher)
    {
    }

    public FlashFirmwareViewModel(IDeviceService deviceService, IScriptCompilerService scriptService, ILogService logService, Func<string?> getEditorText, Func<string?> getScriptPath, Func<string?> getProjectDirectory, IUiDispatcher uiDispatcher)
    {
        _deviceService = deviceService;
        _scriptService = scriptService;
        _ = logService; // 保留构造签名兼容；功能中心操作日志改由页面状态文本展示
        _ui = uiDispatcher;
        _getEditorText = getEditorText;
        _getScriptPath = getScriptPath;
        _getProjectDirectory = getProjectDirectory;

        CompileFlashCommand = new AsyncRelayCommand(CompileFlashAsync);
        ClearFlashCommand = new AsyncRelayCommand(ClearFlashAsync);
        ConfirmExportCommand = new AsyncRelayCommand(ConfirmExportAsync);
        CancelExportCommand = new RelayCommand(CancelExport);
    }

    /// <summary>探测两种格式可行性并打开选择弹框；均不可生成时记录错误不弹框。</summary>
    private async Task OpenExportDialogAsync()
    {
        var editorText = _getEditorText();
        ExportFormatProbe probe = await _scriptService.ProbeFormatsAsync(editorText!, _getScriptPath());
        if (!probe.Can10B && !probe.CanVmn1)
        {
            await ShowStatusAsync($"无法导出 MCU 字节码: {probe.Reason10B ?? probe.ReasonVmn1}");
            return;
        }
        Can10B = probe.Can10B;
        CanVmn1 = probe.CanVmn1;
        Reason10B = probe.Reason10B;
        ReasonVmn1 = probe.ReasonVmn1;
        // 烧录走本程序支持的 ECX（VMN1）；仅当 ECX 不可生成时回退 SCS（10B ECX，由 PSC 编辑器烧录）。
        SelectedFormat = probe.CanVmn1 ? EcxFormat.Vmn1 : EcxFormat.Ecx10B;
        IsExportDialogOpen = true;
    }

    private void CancelExport() => IsExportDialogOpen = false;

    private async Task ConfirmExportAsync()
    {
        IsExportDialogOpen = false;
        await DoFlashAsync(SelectedFormat);
    }

    private Task ShowStatusAsync(string message) => _ui.InvokeAsync(() =>
    {
        StatusMessage = message;
        StatusReported?.Invoke(message);
    });

    private Task ShowLocalizedStatusAsync(string key, params object[] args) => _ui.InvokeAsync(() =>
    {
        string text = L10nBridge.T(key);
        StatusMessage = args.Length == 0 ? text : string.Format(text, args);
        StatusReported?.Invoke(StatusMessage);
    });

    private async Task CompileFlashAsync()
    {
        var editorText = _getEditorText();
        if (string.IsNullOrWhiteSpace(editorText))
        {
            await ShowLocalizedStatusAsync("Text.Msg.NoScriptToFlash");
            return;
        }

        if (IsFlashing)
            return;

        await OpenExportDialogAsync();
    }

    private async Task DoFlashAsync(EcxFormat format)
    {
        var editorText = _getEditorText();
        IsFlashing = true;
        try
        {
            await ShowLocalizedStatusAsync("Text.Msg.CompileStart");

            (bool compiled, byte[] bytes) result;
            using (ScriptService.SuppressLogging())
                result = await _scriptService.CompileAndBuildAsync(editorText, _getScriptPath(), format);
            var (compiled, bytes) = result;
            if (!compiled)
            {
                await ShowLocalizedStatusAsync("Text.Msg.CompileFailFlash");
                return;
            }

            if (bytes == null || bytes.Length == 0)
            {
                await ShowLocalizedStatusAsync("Text.Msg.CompileEmptyFlash");
                return;
            }

            SaveFlashBinary(bytes, format);

            // 不同格式使用各自的烧录方式：SCS（10B ECX）交由独立 PSC 编辑器烧录，本程序不下发单片机烧录协议。
            if (format == EcxFormat.Ecx10B)
            {
                await ShowLocalizedStatusAsync("Text.Msg.ScsUsePscEditor");
                return;
            }

            // 选择格式与生成字节码不依赖单片机；真正烧录前才检查连接与固件协议支持。
            if (!_deviceService.IsConnected)
            {
                await ShowLocalizedStatusAsync("Text.Msg.ConnectFirst");
                return;
            }

            if (!_deviceService.SupportsLegacyCommands)
            {
                await ShowStatusAsync("当前连接不支持伊机控离线脚本烧录，请使用电脑端运行脚本。");
                return;
            }

            await ShowLocalizedStatusAsync("Text.Msg.Flashing", bytes.Length);
            await SubmitFlashAsync(new("flash", Bytes: bytes), "Text.Msg.FlashOk", "Text.Msg.FlashFail");
        }
        catch (Exception ex)
        {
            await ShowLocalizedStatusAsync("Text.Msg.FlashError", ex.Message);
        }
        finally
        {
            await _ui.InvokeAsync(() => IsFlashing = false);
        }
    }

    private void SaveFlashBinary(byte[] bytes, EcxFormat format)
    {
        string extension = format == EcxFormat.Ecx10B ? ".scs" : ".ecx";
        string? projectDirectory = _getProjectDirectory();
        if (!string.IsNullOrWhiteSpace(projectDirectory))
        {
            string fullProjectDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
            string projectName = Path.GetFileName(fullProjectDirectory);
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                Directory.CreateDirectory(fullProjectDirectory);
                File.WriteAllBytes(Path.Combine(fullProjectDirectory, projectName + extension), bytes);
                return;
            }
        }

        string? scriptPath = _getScriptPath();
        if (!string.IsNullOrWhiteSpace(scriptPath))
        {
            string fullScriptPath = Path.GetFullPath(scriptPath);
            string? scriptDirectory = Path.GetDirectoryName(fullScriptPath);
            if (!string.IsNullOrWhiteSpace(scriptDirectory))
            {
                Directory.CreateDirectory(scriptDirectory);
                string scriptFileName = Path.GetFileNameWithoutExtension(fullScriptPath) + extension;
                File.WriteAllBytes(Path.Combine(scriptDirectory, scriptFileName), bytes);
                return;
            }
        }

        string tempRoot = OperatingSystem.IsWindows() ? Path.GetTempPath() : "/tmp";
        string tempDirectory = Path.Combine(tempRoot, "easycon-compile");
        Directory.CreateDirectory(tempDirectory);
        string hash = Convert.ToHexString(MD5.HashData(bytes));
        string timestamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string fileName = timestamp + hash[..16] + extension;
        File.WriteAllBytes(Path.Combine(tempDirectory, fileName), bytes);
    }

    private async Task ClearFlashAsync()
    {
        if (!_deviceService.IsConnected)
        {
            await ShowLocalizedStatusAsync("Text.Msg.ConnectFirst");
            return;
        }

        if (IsFlashing)
        {
            return;
        }

        IsFlashing = true;
        try
        {
            await ShowLocalizedStatusAsync("Text.Msg.ClearFlashing");
            await SubmitFlashAsync(new("clear-flash"), "Text.Msg.ClearFlashOk", "Text.Msg.ClearFlashFail");
        }
        catch (Exception ex)
        {
            await ShowLocalizedStatusAsync("Text.Msg.ClearFlashError", ex.Message);
        }
        finally
        {
            await _ui.InvokeAsync(() => IsFlashing = false);
        }
    }

    private async Task SubmitFlashAsync(DeviceCommandRequest request, string successKey, string failureKey)
    {
        // 经手柄控制抽象下发串口命令（与画板经 IPadInput 同构），不直连设备服务命令通道
        DeviceCommandResultDto result = await _deviceService.GetDevice().CommandAsync(request);
        if (result.Value is int version && version < McuProtocol.FlashVersion)
            await ShowLocalizedStatusAsync("Text.Msg.VersionMismatch", version, McuProtocol.FlashVersion);
        else
            await ShowLocalizedStatusAsync(result.Ok ? successKey : failureKey);
    }

}