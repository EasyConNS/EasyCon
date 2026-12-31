#nullable enable

using EasyCon.Protocol;

namespace EasyCon.Server;

/// <summary>
/// owner 租约表：持有 32 位小写 hex GUID 的 <c>easycon-owner-</c> 令牌，支持 reuse 续期、
/// 定期清扫过期租约与显式释放。过期/释放均触发 <see cref="Released"/>（宿主据此终止该 owner 名下脚本并回收外设）。
/// </summary>
public sealed class LeaseTable : IDisposable
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Timer _timer;
    private int _disposed;
    private bool _closing;
    private int _releasing;

    public TimeSpan Ttl { get; }

    /// <summary>可选回调：按 owner 返回当前占用的设备名与手柄会话 ID（用于填充 <see cref="LeaseDto"/>）。</summary>
    public Func<string, (IReadOnlyList<string>? HeldDevices, IReadOnlyList<string>? HeldPadSessions)>? DescribeHoldings { get; set; }

    internal event Action<string>? Created;
    internal event Action? BecameIdle;
    public event Action<string>? Released;

    public LeaseTable(TimeSpan? ttl = null)
    {
        Ttl = ttl is { } value && value > TimeSpan.Zero ? value : DefaultTtl;
        _timer = new Timer(_ => SweepSafely(), null, SweepInterval, SweepInterval);
    }

    private sealed class Entry
    {
        public required string OwnerId { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset LastSeenAt { get; set; }
        public required TimeSpan Ttl { get; init; }
        public DateTimeOffset ExpiresAt => LastSeenAt + Ttl;
    }

    public bool TryAcquire(string? reuse, out LeaseDto lease, out string? errorCode)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SweepExpired(now);
        Entry? result = null;
        lock (_gate)
        {
            if (_closing)
            {
                lease = default!;
                errorCode = ApiErrorCodes.NotConnected;
                return false;
            }
            if (string.IsNullOrWhiteSpace(reuse))
            {
                string id = "easycon-owner-" + Guid.NewGuid().ToString("N");
                Entry created = new() { OwnerId = id, CreatedAt = now, LastSeenAt = now, Ttl = Ttl };
                Created?.Invoke(id);
                _entries[id] = created;
                result = created;
            }
            else if (_entries.TryGetValue(reuse, out Entry? existing))
            {
                existing.LastSeenAt = now;
                result = existing;
            }
        }
        if (result == null)
        {
            lease = default!;
            errorCode = ApiErrorCodes.OwnerExpired;
            return false;
        }
        lease = ToDto(result, now);
        errorCode = null;
        return true;
    }

    public bool Touch(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool expiredRemoved = false;
        lock (_gate)
        {
            if (!_entries.TryGetValue(ownerId, out Entry? entry)) return false;
            if (entry.ExpiresAt <= now)
            {
                _entries.Remove(ownerId);
                _releasing++;
                expiredRemoved = true;
            }
            else
            {
                entry.LastSeenAt = now;
                return true;
            }
        }
        if (expiredRemoved) RaiseReleased(ownerId);
        return false;
    }

    public LeaseDto? Get(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SweepExpired(now);
        lock (_gate)
        {
            return _entries.TryGetValue(ownerId, out Entry? entry) ? ToDto(entry, now) : null;
        }
    }

    public bool IsActive(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SweepExpired(now);
        lock (_gate)
            return _entries.TryGetValue(ownerId, out Entry? entry) && entry.ExpiresAt > now;
    }

    public IReadOnlyList<LeaseDto> Active()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SweepExpired(now);
        lock (_gate)
        {
            List<LeaseDto> list = new(_entries.Count);
            foreach (Entry entry in _entries.Values.OrderBy(e => e.CreatedAt))
                list.Add(ToDto(entry, now));
            return list;
        }
    }

    public bool Release(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return false;
        bool removed;
        lock (_gate)
        {
            removed = _entries.Remove(ownerId);
            if (removed) _releasing++;
        }
        if (removed) RaiseReleased(ownerId);
        return removed;
    }

    // 判空与禁止新签发必须和 TryAcquire 互斥，避免已向新窗口发出租约又关服。
    internal bool TryBeginShutdown()
    {
        lock (_gate)
        {
            if (_closing || _entries.Count != 0 || _releasing != 0) return false;
            _closing = true;
            return true;
        }
    }

    public int SweepExpired(DateTimeOffset? now = null)
    {
        DateTimeOffset cutoff = now ?? DateTimeOffset.UtcNow;
        List<string> expired = [];
        lock (_gate)
        {
            foreach ((string key, Entry entry) in _entries)
            {
                if (entry.ExpiresAt <= cutoff)
                    expired.Add(key);
            }
            foreach (string key in expired)
                _entries.Remove(key);
            _releasing += expired.Count;
        }
        foreach (string key in expired)
            RaiseReleased(key);
        return expired.Count;
    }

    private LeaseDto ToDto(Entry entry, DateTimeOffset now)
    {
        long remainingMs = Math.Max(0L, (long)(entry.ExpiresAt - now).TotalMilliseconds);
        IReadOnlyList<string>? heldDevices = null;
        IReadOnlyList<string>? heldPadSessions = null;
        try
        {
            Func<string, (IReadOnlyList<string>? HeldDevices, IReadOnlyList<string>? HeldPadSessions)>? describe = DescribeHoldings;
            if (describe != null)
                (heldDevices, heldPadSessions) = describe(entry.OwnerId);
        }
        catch
        {
            // 设备状态读取失败不阻塞租约查询。
        }
        return new LeaseDto(entry.OwnerId, entry.CreatedAt, entry.LastSeenAt, remainingMs, heldDevices, heldPadSessions);
    }

    private void SweepSafely()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { SweepExpired(DateTimeOffset.UtcNow); } catch { }
    }

    private void RaiseReleased(string ownerId)
    {
        try
        {
            foreach (Delegate d in Released?.GetInvocationList() ?? [])
            {
                try { ((Action<string>)d)(ownerId); } catch { }
            }
        }
        finally
        {
            bool idle;
            lock (_gate) idle = --_releasing == 0 && _entries.Count == 0;
            if (idle) BecameIdle?.Invoke();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _timer.Dispose();
    }
}