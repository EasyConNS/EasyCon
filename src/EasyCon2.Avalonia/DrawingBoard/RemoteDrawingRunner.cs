#nullable enable
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyScript;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace EasyCon2.Avalonia.DrawingBoard;

/// <summary>画板占用手柄的方式。</summary>
public interface IDrawingRunner
{
    bool IsConnected { get; }

    /// <summary>
    /// 独占手柄执行 <paramref name="draw"/>，回调拿到租约下的手柄输入与运行令牌。
    /// 结束（画完、取消或出错）时由租约写出中性报告；手柄已被占用时抛 <see cref="ControllerOperationException"/>（Busy）。
    /// <paramref name="keepAwake"/> 为真时，绘制期间阻止系统休眠与屏幕保护（见 <see cref="KeepAwake"/>）。
    /// </summary>
    void Run(Action<IPadInput, CancellationToken> draw, bool keepAwake, CancellationToken token);
}

/// <summary>
/// 远程画板：绘制算法在 GUI 侧执行；生产路径经手柄 WebSocket 发送 input-* 命令帧，
/// 仅阻塞等待 input-begin 的回执，其余按键命令发出即返回，最后发送 input-end 收尾。
/// </summary>
public sealed class RemoteDrawingRunner : IDrawingRunner
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BeginTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);

    private readonly IDeviceClient? _devices;
    private readonly PadConnection? _pad;
    private readonly Func<bool> _connected;

    public RemoteDrawingRunner(IDeviceClient devices, Func<bool> connected)
    {
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        _connected = connected ?? throw new ArgumentNullException(nameof(connected));
    }

    public RemoteDrawingRunner(PadConnection pad, Func<bool> connected)
    {
        _pad = pad ?? throw new ArgumentNullException(nameof(pad));
        _connected = connected ?? throw new ArgumentNullException(nameof(connected));
    }

    public bool IsConnected => _connected();

    public void Run(Action<IPadInput, CancellationToken> draw, bool keepAwake, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using KeepAwake? awake = keepAwake ? KeepAwake.Acquire() : null;
        string id = Guid.NewGuid().ToString("N");
        using CancellationTokenSource heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task heartbeat = Task.CompletedTask;
        Exception? error = null;
        bool begun = false;
        try
        {
            if (_pad != null)
                BeginWebSocket(_pad, id, token);
            else
                Send(new DeviceCommandRequest("input-begin", SessionId: id), token);
            begun = true;
            token.ThrowIfCancellationRequested();
            heartbeat = Task.Run(() => HeartbeatAsync(id, heartbeatStop.Token));
            draw(new RemoteDrawingPad(this, id, token), token);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            heartbeatStop.Cancel();
            try { heartbeat.GetAwaiter().GetResult(); } catch (Exception) { }
            if (_pad == null || begun)
            {
                Exception? endError = End(id);
                if (error == null && endError != null)
                    error = endError;
            }
        }
        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    private DeviceCommandResultDto Send(DeviceCommandRequest request, CancellationToken token)
    {
        try
        {
            return _devices!.CommandAsync(request, token).GetAwaiter().GetResult();
        }
        catch (ServerApiException ex) when (ex.Code is ApiErrorCodes.DeviceBusy or ApiErrorCodes.NotConnected or ApiErrorCodes.RunNotFound)
        {
            string code = ex.Code == ApiErrorCodes.DeviceBusy ? "Busy" : "InputDisconnected";
            throw new ControllerOperationException(code, "设备输入会话不可用");
        }
    }

    private void BeginWebSocket(PadConnection pad, string id, CancellationToken token)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(BeginTimeout);
            CancellationToken beginToken = timeout.Token;
            TaskCompletionSource<PadCommandResultDto> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnResult(PadCommandResultDto msg)
            {
                if (msg.Cmd == "input-begin")
                    completion.TrySetResult(msg);
            }
            void OnError(string message)
            {
                if (IsBusyMessage(message))
                    completion.TrySetResult(new PadCommandResultDto("error", "input-begin", message, false));
            }

            pad.CommandResultReceived += OnResult;
            pad.ErrorReceived += OnError;
            try
            {
                pad.OpenAsync(beginToken).GetAwaiter().GetResult();
                pad.SendCommandAsync("input-begin", sessionId: id, ct: beginToken).GetAwaiter().GetResult();
                PadCommandResultDto reply = completion.Task.GetAwaiter().GetResult();
                if (reply.Type == "error" || reply.Ok == false || IsBusyMessage(reply.Message))
                {
                    bool busy = IsBusyMessage(reply.Message);
                    throw new ControllerOperationException(busy ? "Busy" : "InputDisconnected",
                        busy ? "设备被占用" : "输入会话开启失败");
                }
            }
            finally
            {
                pad.CommandResultReceived -= OnResult;
                pad.ErrorReceived -= OnError;
            }
        }
        catch (ControllerOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ControllerOperationException("InputDisconnected", "输入会话开启超时");
        }
        catch (ServerApiException ex) when (ex.Code is ApiErrorCodes.DeviceBusy or ApiErrorCodes.NotConnected or ApiErrorCodes.RunNotFound)
        {
            throw new ControllerOperationException(ex.Code == ApiErrorCodes.DeviceBusy ? "Busy" : "InputDisconnected", "设备输入会话不可用");
        }
    }

    private DeviceCommandResultDto Dispatch(DeviceCommandRequest request, CancellationToken cancellation)
    {
        if (_pad != null)
        {
            try
            {
                _pad.SendCommandAsync(request, cancellation).GetAwaiter().GetResult();
                return new DeviceCommandResultDto(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ControllerOperationException(IsBusyMessage(ex.Message) ? "Busy" : "InputDisconnected", "手柄输入命令发送失败");
            }
        }
        return Send(request, cancellation);
    }

    private Exception? End(string id)
    {
        try
        {
            using CancellationTokenSource timeout = new(EndTimeout);
            if (_pad != null)
                _pad.SendCommandAsync("input-end", sessionId: id, ct: timeout.Token).GetAwaiter().GetResult();
            else
                Send(new DeviceCommandRequest("input-end", SessionId: id), timeout.Token);
            return null;
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode == "InputDisconnected")
        {
            return null;
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode == "Busy")
        {
            return new ControllerOperationException("ReleaseUnconfirmed", "画板按键释放未确认");
        }
        catch (OperationCanceledException)
        {
            return new ControllerOperationException("ReleaseUnconfirmed", "画板按键释放未确认");
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task HeartbeatAsync(string id, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(HeartbeatInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (_pad != null)
                    await _pad.SendKeepAliveAsync(token).ConfigureAwait(false);
                else
                    await _devices!.CommandAsync(new DeviceCommandRequest("input-keepalive", SessionId: id), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ServerApiException ex) when (ex.Code == ApiErrorCodes.RunNotFound) { return; }
            catch (Exception) { }
        }
    }

    private static bool IsBusyMessage(string? message) =>
        message != null
        && (message.StartsWith("device-busy", StringComparison.OrdinalIgnoreCase)
            || message.Contains("被占用", StringComparison.Ordinal));

    /// <summary>画板 IPadInput：把绘制算法发出的每个按键/摇杆动作转成一条命令。</summary>
    private sealed class RemoteDrawingPad(RemoteDrawingRunner runner, string sessionId, CancellationToken token) : IPadInput
    {
        public void ClickButtons(GamePadKey key, int duration, CancellationToken cancellation)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
            runner.Dispatch(new DeviceCommandRequest("input-click", SessionId: sessionId, Key: key.ToString(), Duration: duration), linked.Token);
        }

        public void PressButtons(GamePadKey key)
        {
            token.ThrowIfCancellationRequested();
            runner.Dispatch(new DeviceCommandRequest("input-press", SessionId: sessionId, Key: key.ToString()), token);
        }

        public void ReleaseButtons(GamePadKey key)
        {
            token.ThrowIfCancellationRequested();
            runner.Dispatch(new DeviceCommandRequest("input-release", SessionId: sessionId, Key: key.ToString()), token);
        }

        public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken cancellation)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
            runner.Dispatch(new DeviceCommandRequest("input-stick", SessionId: sessionId, Key: key.ToString(), Duration: duration, X: x, Y: y), linked.Token);
        }

        public void SetStick(GamePadKey key, byte x, byte y)
        {
            token.ThrowIfCancellationRequested();
            runner.Dispatch(new DeviceCommandRequest("input-set-stick", SessionId: sessionId, Key: key.ToString(), X: x, Y: y), token);
        }

        public void ChangeAmiibo(uint index) => throw new NotSupportedException("画板远程输入不支持 Amiibo");
    }
}