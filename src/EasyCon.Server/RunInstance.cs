#nullable enable
using EasyCon.Core.Scripting;
using EasyCon.Protocol;

namespace EasyCon.Server;

/// <summary>一个租约一个运行槽。即便脚本已结束，日志、运行记录和事件仍归属原实例。</summary>
internal sealed class RunInstance
{
    private readonly object _gate = new();
    private readonly List<RunRecordDto> _history = [];
    private readonly EventHub _events;
    private readonly Action<string?> _publishState;
    private bool _closed;
    private ScriptRunRequest? _starting;

    public ServerLogService Log { get; }
    public ScriptRunService Scripts { get; }

    public RunInstance(ScriptRunService scripts, ServerLogService log, EventHub events, Action<string?> publishState)
    {
        Scripts = scripts;
        Log = log;
        _events = events;
        _publishState = publishState;
        Scripts.StateChanged += OnChanged;
    }

    public ScriptStartResult Start(ScriptRunRequest request)
    {
        lock (_gate)
        {
            if (_closed) throw new ApiException(409, ApiErrorCodes.OwnerExpired, "owner 租约已释放");
            // Start 在返回前同步通知 running，短脚本也必须先登记再接收完成事件。
            _starting = request;
            try { return Scripts.Start(request, Log.OwnerId); }
            finally { _starting = null; }
        }
    }

    public RunListDto History()
    {
        lock (_gate) return new RunListDto([.. _history]);
    }

    private void OnChanged()
    {
        lock (_gate)
        {
            ScriptRunStateSnapshot state = Scripts.Snapshot;
            if (state.LastResult is { } last && Log.RunId == last.RunId)
            {
                RunRecordDto completed = _history[^1] with
                {
                    Status = last.Outcome,
                    ErrorCode = last.ErrorCode,
                    ElapsedMs = last.ElapsedMs,
                    Cleanup = last.Cleanup,
                    DiagnosticPath = last.DiagnosticPath,
                    EndedAt = DateTimeOffset.UtcNow,
                };
                _history[^1] = completed;
                _events.PublishRun(completed, Log.OwnerId);
                Log.RunId = null;
            }
            if (state.RunId is { } id && _starting is { } request && id != Log.RunId)
            {
                Log.RunId = id;
                RunRecordDto record = new(id, state.Name, request.FilePath ?? request.EntryName,
                    request.FilePath == null ? "content" : "file", "running", null, null, 0, "NotRequired", null,
                    state.StartedAt!.Value, null);
                _history.Add(record);
                if (_history.Count > 64) _history.RemoveAt(0);
                _events.PublishRun(record, Log.OwnerId);
            }
        }
        if (Log.OwnerId != null) _publishState(Log.OwnerId);
    }

    public async Task CloseAsync()
    {
        lock (_gate) _closed = true;
        Scripts.Stop();
        await Scripts.WaitForIdleAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        Scripts.StateChanged -= OnChanged;
    }
}