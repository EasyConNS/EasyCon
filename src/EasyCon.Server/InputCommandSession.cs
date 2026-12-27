#nullable enable
using EasyCon.Core.Capabilities;
using EasyCon.Core.Maa;
using EasyCon.Protocol;
using EasyScript;

namespace EasyCon.Server;

/// <summary>
/// 画板等前台驱动的按键会话：整段操作占住串口命令队列的一个位置并取得运行租约，
/// 其余命令排队等待，手动输入和脚本运行以 Busy 拒绝；会话内只执行前台经命令通道逐条发来的按键命令。
/// 客户端停止或失联（15 秒无活动）时取消当前按键并写出中性报告。
/// </summary>
internal sealed class InputCommandSession
{
    public static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private readonly Queue<Work> _queue = new();
    private readonly CancellationTokenSource _stop;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _runStarted;
    private bool _finished;

    private sealed class Work(DeviceCommandRequest request)
    {
        public readonly DeviceCommandRequest Request = request;
        public readonly TaskCompletionSource<DeviceCommandResultDto> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public string Id { get; }

    /// <summary>队列项和运行租约使用的取消令牌（联动服务关闭与会话超时）。</summary>
    public CancellationToken StopToken => _stop.Token;

    /// <summary>排队阶段就失败（未连接、Mock 不支持等）时终止会话并让等待方收到同一错误。</summary>
    public void Abort(Exception error)
    {
        bool finish;
        lock (_gate)
        {
            finish = !_finished && !_runStarted;
            if (finish) _finished = true;
        }
        if (!finish) return;
        _started.TrySetException(error);
        FailPending(error);
        _completion.TrySetException(error);
    }

    /// <summary>会话在实际取得运行租约后完成；排队期间被取消则失败。</summary>
    public Task Started => _started.Task;

    /// <summary>绘制按键全部释放后完成；释放未确认时失败。</summary>
    public Task Completion => _completion.Task;

    public InputCommandSession(string id, CancellationToken shutdown)
    {
        Id = id;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        _stop.Token.Register(() =>
        {
            lock (_gate) Monitor.PulseAll(_gate);
        });
    }

    public Task<DeviceCommandResultDto> Submit(DeviceCommandRequest request)
    {
        Work work = new(request);
        lock (_gate)
        {
            if (_finished || _stop.IsCancellationRequested)
                throw new ApiException(404, ApiErrorCodes.RunNotFound, "输入会话不存在或已结束");
            _queue.Enqueue(work);
            Touch();
            Monitor.PulseAll(_gate);
        }
        return work.Completion.Task;
    }

    /// <summary>刷新失联计时；暂停期间由前台定时发送。</summary>
    public void KeepAlive()
    {
        lock (_gate)
        {
            if (_finished || _stop.IsCancellationRequested)
                throw new ApiException(404, ApiErrorCodes.RunNotFound, "输入会话不存在或已结束");
            Touch();
        }
    }

    public void RequestStop()
    {
        bool finishNow = false;
        lock (_gate)
        {
            CancelStop();
            Monitor.PulseAll(_gate);
            if (!_runStarted && !_finished)
            {
                _finished = true;
                finishNow = true;
            }
        }
        if (!finishNow) return;
        ApiException ended = new(404, ApiErrorCodes.RunNotFound, "输入会话已取消");
        _started.TrySetException(ended);
        FailPending(ended);
        _completion.TrySetResult();
    }

    /// <summary>在串口命令队列的工作线程上执行整段会话，直到结束或被取消。</summary>
    public DeviceCommandResultDto Run(IControllerSession controller)
    {
        lock (_gate)
        {
            if (_finished) return new(true);
            _runStarted = true;
        }
        Exception? failure = null;
        ControllerRunLease? run = null;
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            run = controller.BeginRun($"input-{Id}", _stop.Token);
            IPadInput pad = controller.CreatePad(DelayType.HighResolution, run);
            lock (_gate) Touch();
            _started.TrySetResult();
            while (Next(out Work? work))
            {
                try
                {
                    Execute(work.Request, pad, run.Token);
                    work.Completion.TrySetResult(new(true));
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    work.Completion.TrySetResult(new(false));
                }
                catch (OperationCanceledException)
                {
                    // 运行租约被取消（设备断开或宿主接管）
                    work.Completion.TrySetResult(new(false));
                    failure ??= new ControllerOperationException("InputDisconnected", "绘制期间手柄已断开");
                    CancelStop();
                }
                catch (ControllerOperationException ex)
                {
                    work.Completion.TrySetException(ex);
                    if (ex.ErrorCode is "InputDisconnected" or "ReleaseUnconfirmed" or "StaleEpoch")
                    {
                        failure ??= ex;
                        CancelStop();
                    }
                }
                catch (Exception ex)
                {
                    work.Completion.TrySetException(ex);
                }
                lock (_gate) if (!_finished && !_stop.IsCancellationRequested) Touch();
            }
            if (failure == null && !_stop.IsCancellationRequested && run.Token.IsCancellationRequested)
                failure = new ControllerOperationException("InputDisconnected", "绘制期间手柄已断开");
        }
        catch (Exception ex)
        {
            failure ??= ex;
            _started.TrySetException(failure);
        }
        finally
        {
            if (run != null)
            {
                try
                {
                    if (run.StopAsync().GetAwaiter().GetResult() == CleanupStatus.ReleaseUnconfirmed)
                        failure ??= new ControllerOperationException("ReleaseUnconfirmed", "画板按键释放未确认");
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
                run.Dispose();
            }
            Finish(failure);
        }
        return new(true);
    }

    private void Finish(Exception? failure)
    {
        lock (_gate) _finished = true;
        if (!_started.Task.IsCompleted)
            _started.TrySetException(failure ?? new OperationCanceledException());
        FailPending(new ApiException(404, ApiErrorCodes.RunNotFound, "输入会话已结束"));
        if (failure == null) _completion.TrySetResult();
        else _completion.TrySetException(failure);
    }

    private void FailPending(Exception error)
    {
        List<Work> pending = [];
        lock (_gate)
        {
            while (_queue.Count > 0) pending.Add(_queue.Dequeue());
        }
        foreach (Work work in pending)
            work.Completion.TrySetException(error);
    }

    private bool Next(out Work? work)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_finished || _stop.IsCancellationRequested)
                {
                    work = null;
                    return false;
                }
                if (_queue.Count > 0)
                {
                    work = _queue.Dequeue();
                    return true;
                }
                Monitor.Wait(_gate);
            }
        }
    }

    private static void Execute(DeviceCommandRequest request, IPadInput pad, CancellationToken token)
    {
        GamePadKey key = Enum.Parse<GamePadKey>(request.Key!, true);
        switch (request.Op)
        {
            case "input-press": pad.PressButtons(key); break;
            case "input-release": pad.ReleaseButtons(key); break;
            case "input-click": pad.ClickButtons(key, request.Duration!.Value, token); break;
            case "input-stick": pad.ClickStick(key, (byte)request.X!.Value, (byte)request.Y!.Value, request.Duration!.Value, token); break;
            case "input-set-stick": pad.SetStick(key, (byte)request.X!.Value, (byte)request.Y!.Value); break;
            default: throw new InvalidOperationException($"未知输入命令: {request.Op}");
        }
    }

    private void Touch()
    {
        try { _stop.CancelAfter(InactivityTimeout); }
        catch (ObjectDisposedException) { }
    }

    private void CancelStop()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}