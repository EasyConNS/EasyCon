using EasyCon.Core.Config;
using EasyCon.Core.Services;
using EasyCon2.Avalonia.Services;
using EasyScript;

namespace EasyCon2.Avalonia.Services;

public class LogService : ILogService, IDisposable
{
    private readonly List<(string text, string? color)> _entries = new();
    private readonly Timer _flushTimer;
    private readonly object _lock = new();
    private readonly IUiDispatcher _ui;

    public event Action<string?, string?>? LogAppended;

    public LogService(IUiDispatcher? uiDispatcher = null)
    {
        _ui = uiDispatcher ?? SynchronousUiDispatcher.Instance;
        _flushTimer = new Timer(Flush, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
    }

    public void Print(string message, bool newline)
    {
        var text = newline ? $"[{DateTime.Now:HH:mm:ss}] {message}\n" : message;
        lock (_lock) { _entries.Add((text, null)); }
    }

    public void Alert(string message)
    {
        var text = $"[{DateTime.Now:HH:mm:ss}] [ALERT] {message}\n";
        lock (_lock) { _entries.Add((text, "Orange")); }
    }

    public string ReadLine()
    {
        throw new NotImplementedException("ReadLine is not implemented in LogService");
    }

    public bool TryReadLine(out string line)
    {
        throw new NotImplementedException("TryReadLine is not implemented in LogService");
    }

    public void AddLog(string message, string? color = null)
    {
        var text = $"[{DateTime.Now:HH:mm:ss}] {message}\n";
        lock (_lock) { _entries.Add((text, color)); }
    }

    /// <summary>追加服务端已带时间戳前缀的日志行（SSE 推送），不再补充本地时间戳或重复落盘（服务端已持久化）。</summary>
    public void AddFormattedLog(string line, string? color = null)
    {
        var text = line.EndsWith('\n') ? line : $"{line}\n";
        lock (_lock) { _entries.Add((text, color)); }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
    }

    public void Clear()
    {
        lock (_lock) { _entries.Clear(); }
        _ui.Post(() => LogAppended?.Invoke(null, null));
    }

    private void Flush(object? state)
    {
        (string text, string? color)[] batch;
        lock (_lock)
        {
            if (_entries.Count == 0) return;
            batch = _entries.ToArray();
            _entries.Clear();
        }

        // 高频打印保护：UI 每次只消费最近的一批，避免海量行一次性推给 UI 线程导致卡死。
        const int MaxUiBatch = 500;
        if (batch.Length > MaxUiBatch)
            batch = batch[^MaxUiBatch..];

        _ui.Post(() =>
        {
            foreach (var (text, color) in batch)
                LogAppended?.Invoke(text, color);
        });
    }
}