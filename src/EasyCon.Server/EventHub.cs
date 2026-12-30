#nullable enable

using EasyCon.Protocol;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace EasyCon.Server;

/// <summary>
/// 服务端事件总线：SSE 订阅者各自一个有界 channel（满则丢最旧），日志每 50ms 批量成一条
/// <c>log</c> 事件；状态/运行/告警在变化时立即发布。带 <c>OwnerId</c> 的事件仅推给该 owner 的
/// 订阅者与系统（无 OwnerId）订阅者，全局事件（OwnerId 为空）广播给所有订阅者。
/// </summary>
public sealed class EventHub : IDisposable
{
    private const int BufferSize = 2000;
    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private readonly ServerLogService _log;
    private readonly Func<string?> _currentRunId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _seqGate = new();
    private readonly object _bufferGate = new();
    private readonly Queue<(long Id, string Frame, string? OwnerId)> _buffer = new();
    private long _seq;

    private sealed record Subscriber(Channel<string> Channel, string? OwnerId);

    public EventHub(ServerLogService log, Func<string?> currentRunId)
    {
        _log = log;
        _currentRunId = currentRunId;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public int SubscriberCount => _subscribers.Count;

    public (Guid Id, ChannelReader<string> Reader) Subscribe(string? ownerId = null)
    {
        Guid id = Guid.NewGuid();
        Channel<string> channel = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = new Subscriber(channel, string.IsNullOrEmpty(ownerId) ? null : ownerId);
        return (id, channel.Reader);
    }

    /// <summary>
    /// 建立 SSE 订阅：返回订阅句柄、实时事件读取器、补发帧与是否需要先发当前快照。
    /// <paramref name="ownerId"/> 非空时仅接收该 owner 事件与全局事件；为空（系统/测试订阅）接收全部。
    /// </summary>
    public SseSubscription OpenSse(long? lastEventId, string? ownerId = null)
    {
        string? normalizedOwner = string.IsNullOrEmpty(ownerId) ? null : ownerId;
        (Guid id, ChannelReader<string> reader) = Subscribe(normalizedOwner);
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
                    foreach ((long _, string frame, string? frameOwner) in _buffer)
                    {
                        if (last < frameId(frame) && Accepts(normalizedOwner, frameOwner))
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
        if (_subscribers.TryRemove(id, out Subscriber? subscriber))
            subscriber.Channel.Writer.TryComplete();
    }

    private static bool Accepts(string? subscriberOwner, string? envelopeOwner)
        => subscriberOwner == null || string.IsNullOrEmpty(envelopeOwner) || string.Equals(subscriberOwner, envelopeOwner, StringComparison.Ordinal);

    private void Broadcast(string frame, string? ownerId)
    {
        foreach (Subscriber subscriber in _subscribers.Values)
        {
            if (Accepts(subscriber.OwnerId, ownerId))
                subscriber.Channel.Writer.TryWrite(frame);
        }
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
                _buffer.Enqueue((id, frame, envelope.OwnerId));
                while (_buffer.Count > BufferSize)
                    _buffer.Dequeue();
            }
            Broadcast(frame, envelope.OwnerId);
        }
    }

    public void PublishSnapshot(ServerSnapshotDto snapshot) =>
        PublishEnvelope("state", new ServerEventEnvelope("state", Snapshot: snapshot));

    public void PublishOwnerSnapshot(string ownerId, ServerSnapshotDto snapshot) =>
        PublishEnvelope("state", new ServerEventEnvelope("state", Snapshot: snapshot, OwnerId: ownerId));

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
                Broadcast(": ping\n\n", null);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
        foreach (Subscriber subscriber in _subscribers.Values)
            subscriber.Channel.Writer.TryComplete();
        _subscribers.Clear();
        _cts.Dispose();
    }
}

/// <summary>SSE 订阅结果。</summary>
public sealed record SseSubscription(Guid Id, ChannelReader<string> Reader, List<string> Replay, bool NeedsSnapshot);