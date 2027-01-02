#nullable enable

using EasyCon.Core.Config;
using EasyCon.Core.Services;
using EasyCon.Protocol;
using Serilog;
using System.Text;

namespace EasyCon.Server;

/// <summary>
/// 服务端日志集合：保留最近 500 行为历史（快照/MCP get_logs），把新行交给 EventHub 批量推送给 UI，
/// 并以服务端为唯一落盘方写入用户配置目录（不写 APP 安装目录）。
/// 行文本已带 <c>[HH:mm:ss]</c> 前缀；打印（PRINT）与告警共用同一缓冲，保证顺序。
/// </summary>
public sealed class ServerLogService : ILogService, IDisposable
{
    private const int Capacity = 500;
    private readonly object _gate = new();
    private readonly List<LogLineDto> _history = [];
    private readonly List<LogLineDto> _pending = [];
    private readonly StringBuilder _partial = new();
    private readonly ILogger _fileLogger;
    internal string? OwnerId { get; }
    internal string? RunId { get; set; }

    public event Action<string?, string?>? LogAppended;

    public ServerLogService()
    {
        _fileLogger = new LoggerConfiguration()
            .WriteTo.File(
                Path.Combine(AppPaths.LogDir, "easycon-server-.log"),
                rollingInterval: RollingInterval.Day,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                retainedFileCountLimit: 30,
                shared: false,
                buffered: true,
                flushToDiskInterval: TimeSpan.FromSeconds(2),
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}")
            .CreateLogger();
    }

    // 只有文件输出共享；半行、历史和待推送的批次都属于本实例。
    private ServerLogService(ILogger fileLogger, string ownerId)
    {
        _fileLogger = fileLogger;
        OwnerId = ownerId;
    }

    internal ServerLogService ForOwner(string ownerId) => new(_fileLogger, ownerId);

    /// <summary>普通输出（PRINT / 内部日志）。</summary>
    public void Print(string message, bool newline = true) => Add(message, "info", null, newline);

    /// <summary>脚本 ALERT：行带 [ALERT] 前缀与橙色标记，由 SSE 推到 UI 展示。</summary>
    public void Alert(string message) => Add($"[ALERT] {message}", "alert", "Orange", true);

    /// <summary>宿主日志行。</summary>
    public void AddLog(string message, string? color = null) => Add(message, "info", color, true);

    public string ReadLine() => string.Empty;

    public bool TryReadLine(out string line)
    {
        line = string.Empty;
        return false;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _history.Clear();
            _pending.Clear();
            _partial.Clear();
        }
        LogAppended?.Invoke(null, null);
    }

    private void Add(string message, string level, string? color, bool newline)
    {
        string? formatted;
        lock (_gate)
        {
            if (!newline)
            {
                _partial.Append(message);
                return;
            }
            string text = _partial.Length == 0 ? message : _partial + message;
            _partial.Clear();
            formatted = $"[{DateTime.Now:HH:mm:ss}] {text}";
            if (level == "alert")
                _fileLogger.Warning(text);
            else
                _fileLogger.Information(text);
            LogLineDto line = new(level, formatted, color);
            _pending.Add(line);
            _history.Add(line);
            if (_history.Count > Capacity)
                _history.RemoveRange(0, _history.Count - Capacity);
            if (_pending.Count > Capacity)
                _pending.RemoveRange(0, _pending.Count - Capacity);
        }
        LogAppended?.Invoke(formatted, color);
    }

    /// <summary>取走尚未推送的日志行（EventHub 每 50ms 调用一次）。</summary>
    public IReadOnlyList<LogLineDto> DrainPending()
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return [];
            LogLineDto[] lines = [.. _pending];
            _pending.Clear();
            return lines;
        }
    }

    /// <summary>最近日志文本（MCP get_logs）。</summary>
    public string GetRecentText(int maxLines)
    {
        LogLineDto[] all;
        lock (_gate) all = [.. _history];
        int start = Math.Max(0, all.Length - Math.Clamp(maxLines, 1, Capacity));
        return string.Join("\n", all.Skip(start).Select(line => line.Text));
    }

    public void Dispose()
    {
        if (OwnerId == null) (_fileLogger as IDisposable)?.Dispose();
    }
}