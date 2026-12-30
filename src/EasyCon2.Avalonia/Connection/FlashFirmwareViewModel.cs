using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Localization;
using EasyCon2.Avalonia.Services;
using System;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Input;

namespace EasyCon2.Avalonia.Connection;

/// <summary>
/// 本地编译与生成固件；版本校验和设备写入由服务端在同一条命令内执行。
/// </summary>
public partial class FlashFirmwareViewModel : ObservableObject
{
    /// <summary>HexWriter 写入脚本的偏移。</summary>
    private const int FirmwareScriptOffset = 924;

    private readonly IDeviceService _deviceService;
    private readonly IScriptCompilerService _scriptService;
    private readonly IUiDispatcher _ui;
    private readonly IFileStorage _fileStorage;
    private readonly IFileSystem _fileSystem;
    private readonly Func<string?> _getEditorText;
    private readonly Func<string?> _getScriptPath;
    private readonly Func<string?> _getProjectDirectory;

    /// <summary>正在执行烧录/清除烧录等长耗时串口操作，期间禁止其它设备命令。</summary>
    [ObservableProperty]
    private bool _isFlashing = false;

    // 固件类型列表
    [ObservableProperty]
    private ObservableCollection<string> _firmwareOptions = new() { "leonardo" };

    [ObservableProperty]
    private string _selectedFirmware = "leonardo";

    public ICommand CompileFlashCommand { get; }
    public ICommand ClearFlashCommand { get; }
    public ICommand GenerateFirmwareCommand { get; }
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

    private enum ExportAction { Burn, Firmware }
    private ExportAction _pendingExport;

    public FlashFirmwareViewModel(IDeviceService deviceService, IScriptCompilerService scriptService, ILogService logService, Func<string?> getEditorText, Func<string?> getScriptPath, Func<string?> getProjectDirectory, IUiDispatcher uiDispatcher, IFileStorage? fileStorage = null, IFileSystem? fileSystem = null)
    {
        _deviceService = deviceService;
        _scriptService = scriptService;
        _ = logService; // 保留构造签名兼容；功能中心操作日志改由页面状态文本展示
        _ui = uiDispatcher;
        _fileStorage = fileStorage ?? new LocalFileStorage();
        _fileSystem = fileSystem ?? LocalFileSystem.Instance;
        _getEditorText = getEditorText;
        _getScriptPath = getScriptPath;
        _getProjectDirectory = getProjectDirectory;

        CompileFlashCommand = new AsyncRelayCommand(CompileFlashAsync);
        ClearFlashCommand = new AsyncRelayCommand(ClearFlashAsync);
        GenerateFirmwareCommand = new AsyncRelayCommand(GenerateFirmwareAsync);
        ConfirmExportCommand = new AsyncRelayCommand(ConfirmExportAsync);
        CancelExportCommand = new RelayCommand(CancelExport);
    }

    /// <summary>探测两种格式可行性并打开选择弹框；均不可生成时记录错误不弹框。</summary>
    private async Task OpenExportDialogAsync(ExportAction action)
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
        SelectedFormat = probe.Can10B ? EcxFormat.Ecx10B : EcxFormat.Vmn1;
        _pendingExport = action;
        IsExportDialogOpen = true;
    }

    private void CancelExport() => IsExportDialogOpen = false;

    private async Task ConfirmExportAsync()
    {
        IsExportDialogOpen = false;
        EcxFormat format = SelectedFormat;
        if (_pendingExport == ExportAction.Burn)
            await DoFlashAsync(format);
        else
            await DoFirmwareAsync(format);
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

        var editorText = _getEditorText();
        if (string.IsNullOrWhiteSpace(editorText))
        {
            await ShowLocalizedStatusAsync("Text.Msg.NoScriptToFlash");
            return;
        }

        if (IsFlashing)
            return;

        await OpenExportDialogAsync(ExportAction.Burn);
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

            SaveFlashBinary(bytes, _getProjectDirectory());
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

    private static void SaveFlashBinary(byte[] bytes, string? projectDirectory)
    {
        if (!string.IsNullOrWhiteSpace(projectDirectory))
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, "~tmp.bin"), bytes);
            return;
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "ezcon-compile");
        Directory.CreateDirectory(tempDirectory);
        string fileName = Convert.ToHexString(MD5.HashData(bytes)) + ".bin";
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
        if (result.Value is int version && version != McuProtocol.FlashVersion)
            await ShowLocalizedStatusAsync("Text.Msg.VersionMismatch", version, McuProtocol.FlashVersion);
        else
            await ShowLocalizedStatusAsync(result.Ok ? successKey : failureKey);
    }

    private async Task GenerateFirmwareAsync()
    {
        var editorText = _getEditorText();
        if (string.IsNullOrWhiteSpace(editorText))
        {
            await ShowLocalizedStatusAsync("Text.Msg.NoScriptForFirmware");
            return;
        }

        await OpenExportDialogAsync(ExportAction.Firmware);
    }

    private async Task DoFirmwareAsync(EcxFormat format)
    {
        var editorText = _getEditorText();
        await ShowLocalizedStatusAsync("Text.Msg.CompileStart");

        string firmware = SelectedFirmware;
        (bool compiled, byte[] bytes) result;
        using (ScriptService.SuppressLogging())
            result = await _scriptService.CompileAndBuildAsync(editorText, _getScriptPath(), format);
        var (compiled, bytes) = result;
        if (!compiled)
        {
            await ShowLocalizedStatusAsync("Text.Msg.CompileFailFirmware");
            return;
        }

        if (bytes == null || bytes.Length == 0)
        {
            await ShowLocalizedStatusAsync("Text.Msg.CompileEmptyFirmware");
            return;
        }

        await ShowLocalizedStatusAsync("Text.Msg.FirmwareGenerateStart", firmware);

        try
        {
            // 检查固件目录
            var firmwarePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Firmware");
            if (!_fileSystem.DirectoryExists(firmwarePath))
            {
                await ShowLocalizedStatusAsync("Text.Msg.FirmwareDirMissing");
                return;
            }

            // 查找对应的固件文件
            var firmwareFile = GetFirmwareFile(firmwarePath, firmware);
            if (firmwareFile == null)
            {
                await ShowLocalizedStatusAsync("Text.Msg.FirmwareFileMissing", firmware);
                return;
            }

            // 读取固件模板并写入脚本。hex 读写与逐行改写在 UI 续体上直接做会冻结
            // 界面数百毫秒，与同文件烧录/清除一样移到线程池执行
            var scriptBytes = bytes;
            var scriptOffset = FirmwareScriptOffset;
            var protocolVersion = McuProtocol.FlashVersion;
            var outputPath = await Task.Run(() =>
            {
                var hexContent = _fileStorage.ReadAllText(firmwareFile);
                var outputFileName = Path.GetFileNameWithoutExtension(firmwareFile) + "+Script" + Path.GetExtension(firmwareFile);
                var output = Path.Combine(Environment.CurrentDirectory, outputFileName);
                var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");

                // 使用HexWriter写入脚本到固件。UTF8Encoding(false) 与两参 WriteAllText
                // 重载语义一致（UTF-8 无 BOM）
                var resultHex = EasyCon.Script.Asm.HexWriter.WriteHex(hexContent, scriptBytes, scriptOffset, protocolVersion);
                try
                {
                    _fileStorage.WriteAllText(temporary, resultHex, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    _fileSystem.MoveFile(temporary, output, overwrite: true);
                }
                catch
                {
                    if (_fileSystem.FileExists(temporary))
                        _fileSystem.DeleteFile(temporary);
                    throw;
                }
                return output;
            });

            await ShowLocalizedStatusAsync("Text.Msg.FirmwareGenerated", outputPath);
        }
        catch (Exception ex)
        {
            await ShowLocalizedStatusAsync("Text.Msg.FirmwareError", ex.Message);
        }
    }

    private static string? GetFirmwareFile(string firmwarePath, string coreName)
    {
        var dir = new DirectoryInfo(firmwarePath);
        if (!dir.Exists) return null;

        var max = 0;
        string? filename = null;
        foreach (var fi in dir.GetFiles("*.hex"))
        {
            var m = Regex.Match(
                fi.Name,
                $@"^{coreName} v(\d+)\.hex$",
                RegexOptions.IgnoreCase);

            if (m.Success)
            {
                var ver = int.Parse(m.Groups[1].Value);
                if (ver > max)
                {
                    max = ver;
                    filename = fi.FullName;
                }
            }
        }

        return filename;
    }
}