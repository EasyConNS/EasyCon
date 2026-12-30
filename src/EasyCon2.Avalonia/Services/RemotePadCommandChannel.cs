#nullable enable
using EasyCon.Client;
using EasyCon.Protocol;
using EasyCon2.Avalonia.Localization;

namespace EasyCon2.Avalonia.Services;

/// <summary>
/// GUI 前台设备命令通道：仅服务端允许列表中的指令走 HTTP MCU 命令端点，
/// 其余指令（烧录、清烧录、远程启停、录制控制、复位等）一律经手柄 WebSocket 命令帧下发。
/// </summary>
public sealed class RemotePadCommandChannel(ConnectedServer server) : IDisposable
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FlashTimeout = TimeSpan.FromSeconds(120);
    private readonly SemaphoreSlim _ackGate = new(1, 1);
    private PadConnection? _pad;
    private bool _disposed;

    private PadConnection Pad => _pad ??= new PadConnection(server, "ui-cmd");

    public static bool UsesHttp(DeviceCommandRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Op is "get-version" or "unpair" or "change-amiibo-index" or "change-controller-mode"
            or "change-controller-color" or "save-amiibo" or "record";
    }

    public static bool IsBusyCode(string? code) =>
        code is ApiErrorCodes.DeviceBusy or ApiErrorCodes.AudioBusy or ApiErrorCodes.RunBusy;

    public static string BusyText()
    {
        string text = L10nBridge.T("Text.Msg.DeviceBusy");
        return text == "Text.Msg.DeviceBusy" ? "设备被占用" : text;
    }

    public async Task<DeviceCommandResultDto> SendAsync(DeviceCommandRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (UsesHttp(request))
            return await server.McuCommandAsync(request, ct).ConfigureAwait(false);

        try
        {
            if (string.Equals(request.Op, "flash", StringComparison.Ordinal))
            {
                byte[] bytes = request.Bytes ?? throw new ArgumentException("flash 需要非空 bytes", nameof(request));
                PadCommandResultDto result = await RunWithAckAsync("flash", FlashTimeout, ct, token =>
                    Pad.SendFlashAsync(bytes, 4096, token)).ConfigureAwait(false);
                if (!IsSuccess(result))
                    return BusyOrFailure(result);
                return new DeviceCommandResultDto(true, Text: result.Message);
            }

            if (request.Op.StartsWith("input-", StringComparison.Ordinal)
                && !string.Equals(request.Op, "input-begin", StringComparison.Ordinal))
            {
                await Pad.SendCommandAsync(request, ct).ConfigureAwait(false);
                return new DeviceCommandResultDto(true);
            }

            PadCommandResultDto reply = await RunWithAckAsync(request.Op, CommandTimeout, ct, token =>
                Pad.SendCommandAsync(request, token)).ConfigureAwait(false);
            if (!IsSuccess(reply))
                return BusyOrFailure(reply);
            return new DeviceCommandResultDto(true, Text: reply.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ServerApiException ex) when (IsBusyCode(ex.Code))
        {
            return new DeviceCommandResultDto(false, Text: BusyText());
        }
        catch (Exception ex)
        {
            return new DeviceCommandResultDto(false, Text: IsBusyMessage(ex.Message) ? BusyText() : "设备命令未完成");
        }
    }

    private static bool IsSuccess(PadCommandResultDto msg) =>
        !string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase)
        && msg.Ok != false
        && !IsBusyMessage(msg.Message);

    private static DeviceCommandResultDto BusyOrFailure(PadCommandResultDto msg) =>
        new(false, Text: IsBusyMessage(msg.Message) ? BusyText() : (msg.Message ?? "设备命令失败"));

    private static bool IsBusyMessage(string? message) =>
        message != null
        && (message.StartsWith("device-busy", StringComparison.OrdinalIgnoreCase)
            || message.Contains("被占用", StringComparison.Ordinal));

    private async Task<PadCommandResultDto> RunWithAckAsync(
        string expectedCmd,
        TimeSpan timeout,
        CancellationToken callerToken,
        Func<CancellationToken, Task> sendAsync)
    {
        await _ackGate.WaitAsync(callerToken).ConfigureAwait(false);
        try
        {
            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
            timeoutCts.CancelAfter(timeout);
            CancellationToken token = timeoutCts.Token;
            TaskCompletionSource<PadCommandResultDto> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnResult(PadCommandResultDto msg)
            {
                if (string.Equals(msg.Cmd, expectedCmd, StringComparison.OrdinalIgnoreCase))
                    completion.TrySetResult(msg);
            }
            void OnError(string message)
            {
                completion.TrySetException(new InvalidOperationException(message));
            }

            PadConnection pad = Pad;
            pad.CommandResultReceived += OnResult;
            pad.ErrorReceived += OnError;
            try
            {
                await pad.OpenAsync(token).ConfigureAwait(false);
                await sendAsync(token).ConfigureAwait(false);
                return await completion.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                pad.CommandResultReceived -= OnResult;
                pad.ErrorReceived -= OnError;
            }
        }
        finally
        {
            _ackGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PadConnection? pad = _pad;
        _pad = null;
        if (pad != null)
        {
            try { pad.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch (Exception) { }
        }
        _ackGate.Dispose();
    }
}