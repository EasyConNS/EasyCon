#nullable enable

using EasyCon.Protocol;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace EasyCon.Server;

/// <summary>
/// 服务端事件总线：SSE 订阅者各自一个有界 channel（满则丢最旧），日志每 50ms 批量成一条
/// <c>log</c> 事件；状态/运行/告警在变化时立即发布。每个事件带单调 <c>id</c>（SSE Last-Event-ID
/// 补发，缓冲保留最近 2000 条），并按 <c>event: state|log|run|alert</c> 分类型推送。
/// </summary>
public sealed class EventHub : IDisposable
{
    private const int BufferSize = 2000;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();
    private readonly ServerLogService _log;
    private readonly Func<string?> _currentRunId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _seqGate = new();
    private readonly object _bufferGate = new();
    private readonly Queue<(long Id, string Frame)> _buffer = new();
    private long _seq;

    public EventHub(ServerLogService log, Func<string?> currentRunId)
    {
        _log = log;
        _currentRunId = currentRunId;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public int SubscriberCount => _subscribers.Count;

    public (Guid Id, ChannelReader<string> Reader) Subscribe()
    {
        Guid id = Guid.NewGuid();
        Channel<string> channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    /// <summary>
    /// 建立 SSE 订阅：返回订阅句柄、实时事件读取器、补发帧与是否需要先发当前快照。
    /// 有合法的 <paramref name="lastEventId"/> 且未超出缓冲时补发后续事件；否则补发为空并要求先发快照。
    /// </summary>
    public SseSubscription OpenSse(long? lastEventId)
    {
        (Guid id, ChannelReader<string> reader) = Subscribe();
        List<string> replay = [];
        bool needsSnapshot = false;
        lock (_bufferGate)
        {
            if (lastEventId is { } last && _buffer.Count > 0)
            {
                long first = _buffer.Peek().Id;
                long newest = _seq;
                if (last >= first - 1 && last <= newest)
                {
                    foreach ((long _, string frame) in _buffer)
                    {
                        if (last < 0 || frameId(frame) > last)
                            replay.Add(frame);
                    }
                }
                else
                {
                    needsSnapshot = true;
                }
            }
            else
            {
                needsSnapshot = true;
            }
            if (lastEventId is { } l2 && _buffer.Count > 0 && l2 < _buffer.Peek().Id - 1)
                needsSnapshot = true;
            if (lastEventId is { } l3 && l3 > _seq)
                needsSnapshot = true;
            if (lastEventId is { } l4 && _buffer.Count == 0)
                needsSnapshot = true;
        }
        return new SseSubscription(id, reader, replay, needsSnapshot);
    }

    private static long frameId(string frame)
    {
        int index = frame.IndexOf("id: ", StringComparison.Ordinal);
        if (index < 0) return -1;
        int start = index + 4;
        int end = frame.IndexOf('\n', start);
        if (end < 0) end = frame.Length;
        return long.TryParse(frame.AsSpan(start, end - start), out long value) ? value : -1;
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out Channel<string>? channel))
            channel.Writer.TryComplete();
    }

    private void Broadcast(string frame)
    {
        foreach ((Guid _, Channel<string> channel) in _subscribers)
            channel.Writer.TryWrite(frame);
    }

    private void PublishEnvelope(string kind, ServerEventEnvelope envelope)
    {
        string json = JsonSerializer.Serialize(envelope, ApiJson.Options);
        long id;
        lock (_seqGate)
        {
            id = ++_seq;
            string frame = $"event: {kind}\nid: {id}\ndata: {json}\n\n";
            lock (_bufferGate)
            {
                _buffer.Enqueue((id, frame));
                while (_buffer.Count > BufferSize)
                    _buffer.Dequeue();
            }
            Broadcast(frame);
        }
    }

    public void PublishSnapshot(ServerSnapshotDto snapshot) => PublishEnvelope("state", new ServerEventEnvelope("state", Snapshot: snapshot));

    public void PublishRun(RunRecordDto run)
    {
        FlushLogs();
        PublishEnvelope("run", new ServerEventEnvelope("run", Run: run));
    }

    public void PublishAlert(string alertKind, string message) =>
        PublishEnvelope("alert", new ServerEventEnvelope("alert", Message: message, AlertKind: alertKind));

    /// <summary>逐通道告警分发结果（或测试发送结果）：信封字段与 docs §4.3 的 alert 事件一致。</summary>
    public void PublishAlert(AlertEventDto alert)
    {
        string kind = string.IsNullOrWhiteSpace(alert.Kind) ? "alert" : alert.Kind;
        PublishEnvelope("alert", new ServerEventEnvelope(
            kind,
            Message: alert.Message,
            Channel: alert.Channel,
            Name: alert.Name,
            Provider: alert.Provider,
            Ok: alert.Ok,
            Detail: alert.Detail,
            OccurredAt: alert.OccurredAt));
    }

    /// <summary>把待发日志批量推为一条 log 事件；无订阅者时不消耗（保留待订阅后发送）。</summary>
    public void FlushLogs()
    {
        if (_subscribers.IsEmpty) return;
        IReadOnlyList<LogLineDto> lines = _log.DrainPending();
        if (lines.Count == 0) return;
        PublishEnvelope("log", new ServerEventEnvelope("log", RunId: _currentRunId(), Lines: lines));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(50));
        int ticks = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                FlushLogs();
                if (++ticks < 300) continue;
                ticks = 0;
                Broadcast(": ping\n\n");
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        foreach ((Guid _, Channel<string> channel) in _subscribers)
            channel.Writer.TryComplete();
        _subscribers.Clear();
        _cts.Dispose();
    }
}

/// <summary>SSE 订阅结果。</summary>
public sealed record SseSubscription(Guid Id, ChannelReader<string> Reader, List<string> Replay, bool NeedsSnapshot);