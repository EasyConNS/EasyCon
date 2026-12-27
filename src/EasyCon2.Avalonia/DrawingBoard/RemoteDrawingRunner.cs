#nullable enable
using EasyCon.Client;
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyScript;
using System.Runtime.ExceptionServices;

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
/// 远程画板：绘制算法在 GUI 侧执行，按键/摇杆命令经 server 的命令通道串行发到设备。
/// 整段绘制占住 server 的一个输入会话（独占命令队列与运行租约），结束时发送 input-end 并等待中性报告确认。
/// </summary>
public sealed class RemoteDrawingRunner(IDeviceClient devices, Func<bool> connected) : IDrawingRunner
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(10);

    public bool IsConnected => connected();

    public void Run(Action<IPadInput, CancellationToken> draw, bool keepAwake, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using KeepAwake? awake = keepAwake ? KeepAwake.Acquire() : null;
        string id = Guid.NewGuid().ToString("N");
        using CancellationTokenSource heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task heartbeat = Task.CompletedTask;
        Exception? error = null;
        try
        {
            Send(new DeviceCommandRequest("input-begin", SessionId: id), token);
            token.ThrowIfCancellationRequested();
            heartbeat = Task.Run(() => HeartbeatAsync(id, heartbeatStop.Token));
            draw(new RemoteDrawingPad(devices, id, token), token);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            heartbeatStop.Cancel();
            try { heartbeat.GetAwaiter().GetResult(); } catch (Exception) { }
            Exception? endError = End(id);
            if (error == null && endError != null)
                error = endError;
        }
        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    private DeviceCommandResultDto Send(DeviceCommandRequest request, CancellationToken token)
    {
        try
        {
            return devices.CommandAsync(request, token).GetAwaiter().GetResult();
        }
        catch (ServerApiException ex) when (ex.Code is ApiErrorCodes.DeviceBusy or ApiErrorCodes.NotConnected or ApiErrorCodes.RunNotFound)
        {
            string code = ex.Code == ApiErrorCodes.DeviceBusy ? "Busy" : "InputDisconnected";
            throw new ControllerOperationException(code, ex.Message);
        }
    }

    private Exception? End(string id)
    {
        try
        {
            using CancellationTokenSource timeout = new(EndTimeout);
            Send(new DeviceCommandRequest("input-end", SessionId: id), timeout.Token);
            return null;
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode == "InputDisconnected")
        {
            return null;
        }
        catch (ControllerOperationException ex) when (ex.ErrorCode == "Busy")
        {
            return new ControllerOperationException("ReleaseUnconfirmed", ex.Message);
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
                await devices.CommandAsync(new DeviceCommandRequest("input-keepalive", SessionId: id), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ServerApiException ex) when (ex.Code == ApiErrorCodes.RunNotFound) { return; }
            catch (Exception) { /* 暂时不可达：下一次心跳或下一条按键命令会报告错误 */ }
        }
    }

    /// <summary>画板 IPadInput：把绘制算法发出的每个按键/摇杆动作转成一条 server 命令并同步等待完成。</summary>
    private sealed class RemoteDrawingPad(IDeviceClient devices, string sessionId, CancellationToken token) : IPadInput
    {
        public void ClickButtons(GamePadKey key, int duration, CancellationToken cancellation)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
            Send(new DeviceCommandRequest("input-click", SessionId: sessionId, Key: key.ToString(), Duration: duration), linked.Token);
        }

        public void PressButtons(GamePadKey key)
        {
            token.ThrowIfCancellationRequested();
            Send(new DeviceCommandRequest("input-press", SessionId: sessionId, Key: key.ToString()), token);
        }

        public void ReleaseButtons(GamePadKey key)
        {
            token.ThrowIfCancellationRequested();
            Send(new DeviceCommandRequest("input-release", SessionId: sessionId, Key: key.ToString()), token);
        }

        public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken cancellation)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
            Send(new DeviceCommandRequest("input-stick", SessionId: sessionId, Key: key.ToString(), Duration: duration, X: x, Y: y), linked.Token);
        }

        public void SetStick(GamePadKey key, byte x, byte y)
        {
            token.ThrowIfCancellationRequested();
            Send(new DeviceCommandRequest("input-set-stick", SessionId: sessionId, Key: key.ToString(), X: x, Y: y), token);
        }

        public void ChangeAmiibo(uint index) => throw new NotSupportedException("画板远程输入不支持 Amiibo");

        private DeviceCommandResultDto Send(DeviceCommandRequest request, CancellationToken cancellation)
        {
            try
            {
                return devices.CommandAsync(request, cancellation).GetAwaiter().GetResult();
            }
            catch (ServerApiException ex) when (ex.Code is ApiErrorCodes.DeviceBusy or ApiErrorCodes.NotConnected or ApiErrorCodes.RunNotFound)
            {
                string code = ex.Code == ApiErrorCodes.DeviceBusy ? "Busy" : "InputDisconnected";
                throw new ControllerOperationException(code, ex.Message);
            }
        }
    }
}