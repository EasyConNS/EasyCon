#nullable enable
using EasyCon.Core.Maa;
using EasyCon.Protocol;

namespace EasyCon.Server;

/// <summary>每个服务端只有一个 MCU。入队即占用，最后一条命令完成后才重新接受连接切换、脚本和手动输入。</summary>
internal sealed class McuCommandQueue : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Queue<Item> _queue = new();
    private Task _worker = Task.CompletedTask;
    private bool _exclusive;
    private bool _closed;
    private bool _manualInputPending;

    public static ApiException Busy() => new(409, ApiErrorCodes.DeviceBusy, "设备正在执行命令、运行脚本或切换连接");

    private sealed class Item(Func<DeviceCommandResultDto> execute, CancellationToken token)
    {
        public readonly TaskCompletionSource<DeviceCommandResultDto> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Func<DeviceCommandResultDto> Execute = execute;
        public readonly CancellationToken Token = token;
        public CancellationTokenRegistration Cancellation;
    }

    public Task<DeviceCommandResultDto> Enqueue(Func<DeviceCommandResultDto> execute, CancellationToken token)
    {
        lock (_gate)
        {
            if (_closed || _exclusive || _queue.Count >= 64) throw Busy();
            Item item = new(execute, token);
            item.Cancellation = token.Register(() => item.Completion.TrySetCanceled(token));
            _queue.Enqueue(item);
            if (_queue.Count == 1) _worker = Task.Run(Consume);
            return item.Completion.Task;
        }
    }

    private void Consume()
    {
        while (true)
        {
            Item item;
            lock (_gate) item = _queue.Peek();
            // 排队时可立即取消；一旦开始，必须等设备真正收尾才能返回。
            item.Cancellation.Dispose();
            DeviceCommandResultDto? result = null;
            Exception? error = null;
            try
            {
                item.Token.ThrowIfCancellationRequested();
                result = item.Execute();
            }
            catch (Exception ex) { error = ex; }
            lock (_gate)
            {
                _queue.Dequeue();
                if (error is OperationCanceledException) item.Completion.TrySetCanceled(item.Token);
                else if (error != null) item.Completion.TrySetException(error);
                else item.Completion.TrySetResult(result!);
                if (_queue.Count == 0) return;
            }
        }
    }

    public IDisposable Enter()
    {
        lock (_gate)
        {
            if (_closed || _exclusive || _queue.Count != 0) throw Busy();
            _exclusive = true;
            return new Reservation(this);
        }
    }

    private sealed class Reservation(McuCommandQueue owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._exclusive = false;
                Monitor.PulseAll(owner._gate);
            }
        }
    }

    public void PostManual(Action post)
    {
        lock (_gate)
        {
            if (_closed || _exclusive || _queue.Count != 0)
                throw new ControllerOperationException("Busy", "设备正在执行命令、运行脚本或切换连接");
            post();
            _manualInputPending = true;
        }
    }

    // 手动输入只保证已接收。切换到串口命令前，先排空并写出中性报告，避免丢掉忙时被拒的抬键。
    public void ReleaseManualInput(IControllerSession controller)
    {
        lock (_gate)
            if (!_manualInputPending) return;
        controller.ResetAndWait();
        lock (_gate) _manualInputPending = false;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _closed = true;
            while (_exclusive) Monitor.Wait(_gate);
        }
        await _worker.ConfigureAwait(false);
    }
}