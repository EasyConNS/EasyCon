#nullable enable

using EasyCon.Protocol;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace EasyCon.Server;

/// <summary>
/// 服务端事件总线：SSE 订阅者各自一个有界 channel（满则丢最旧），日志每 50ms 批量成一条
/// <c>log</c> 事件；状态/运行/告警在变化时立即发布。带 <c>OwnerId</c> 的事件仅推给该 owner 的
/// 订阅者与系统订阅者；无租约的日志、运行和告警仅供系统订阅者读取。
/// </summary>
public sealed class EventHub : IDisposable
{
    private const int BufferSize = 2000;
    private readonly ConcurrentDictionary<Guid, Subscriber> _subscribers = new();
    private readonly ConcurrentDictionary<string, ServerLogService> _logs = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _seqGate = new();
    private readonly Queue<(long Id, string Frame, string? OwnerId)> _buffer = new();
    private long _seq;

    private sealed record Subscriber(Channel<string> Channel, string? OwnerId);

    public EventHub(ServerLogService log)
    {
        _logs[""] = log;
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    internal void Register(ServerLogService log) => _logs[log.OwnerId!] = log;

    internal void Release(string ownerId)
    {
        _logs.TryRemove(ownerId, out _);
        foreach ((Guid id, Subscriber subscriber) in _subscribers)
            if (subscriber.OwnerId == ownerId) Unsubscribe(id);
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
        // 与实时发布共用序列锁，否则订阅和取回放之间的同一行日志会被发送两次。
        lock (_seqGate)
        {
            (Guid id, ChannelReader<string> reader) = Subscribe(normalizedOwner);
            if (lastEventId is not { } last || _buffer.Count == 0 || last < _buffer.Peek().Id - 1 || last > _seq)
                return new SseSubscription(id, reader, [], true);
            List<string> replay = [];
            foreach ((long seq, string frame, string? audience) in _buffer)
                if (seq > last && Accepts(normalizedOwner, audience)) replay.Add(frame);
            return new SseSubscription(id, reader, replay, false);
        }
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out Subscriber? subscriber))
            subscriber.Channel.Writer.TryComplete();
    }

    private static bool Accepts(string? subscriberOwner, string? envelopeOwner)
        => subscriberOwner == null || envelopeOwner == null || string.Equals(subscriberOwner, envelopeOwner, StringComparison.Ordinal);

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
        // null 表示广播，空串是系统实例的内部键，永远不是合法的租约 ID。
        string? audience = envelope.OwnerId ?? (kind == "state" ? null : "");
        string json = JsonSerializer.Serialize(envelope, ApiJson.Options);
        long id;
        lock (_seqGate)
        {
            id = ++_seq;
            string frame = $"event: {kind}\nid: {id}\ndata: {json}\n\n";
            _buffer.Enqueue((id, frame, audience));
            while (_buffer.Count > BufferSize)
                _buffer.Dequeue();
            Broadcast(frame, audience);
        }
    }

    public void PublishSnapshot(ServerSnapshotDto snapshot) =>
        PublishEnvelope("state", new ServerEventEnvelope("state", Snapshot: snapshot));

    public void PublishOwnerSnapshot(string ownerId, ServerSnapshotDto snapshot) =>
        PublishEnvelope("state", new ServerEventEnvelope("state", Snapshot: snapshot, OwnerId: ownerId));

    public void PublishRun(RunRecordDto run, string? ownerId = null)
    {
        if (_logs.TryGetValue(ownerId ?? "", out ServerLogService? log)) FlushLog(log);
        PublishEnvelope("run", new ServerEventEnvelope("run", Run: run, OwnerId: ownerId));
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
            OccurredAt: alert.OccurredAt,
            OwnerId: alert.OwnerId));
    }

    /// <summary>每个实例独立成批；实时分发与 Last-Event-ID 回放使用相同的接收者。</summary>
    public void FlushLogs()
    {
        if (_subscribers.IsEmpty) return;
        foreach (ServerLogService log in _logs.Values) FlushLog(log);
    }

    private void FlushLog(ServerLogService log)
    {
        lock (_seqGate)
        {
            IReadOnlyList<LogLineDto> lines = log.DrainPending();
            if (lines.Count == 0) return;
            PublishEnvelope("log", new ServerEventEnvelope("log", RunId: log.RunId, Lines: lines, OwnerId: log.OwnerId));
        }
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