using System;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace EasyDevice.Connection;

class TTLSerialClient : IConnection
{
    readonly string _connStr;
    readonly int _port;
    readonly bool _adopted;

    IDiscoveryPort _serial;

    readonly List<byte> _inBuffer = new();
    readonly ConcurrentQueue<byte[]> _outQueue = new();
    DateTime _time = DateTime.MinValue;
    Status _status = Status.Connecting;

    public override event BytesTransferedHandler BytesSent;
    public override event BytesTransferedHandler BytesReceived;
    public override event StatusChangedHandler StatusChanged;

    Task _t;
    CancellationTokenSource source;


    TimeSpan _Timeout => TimeSpan.FromMilliseconds(Timeout);

    public double Timeout { get; set; } = 200;

    public bool Connected { get; protected set; }

    public override Status CurrentStatus
    {
        get => _status;

        protected set
        {
            if (_status == value)
                return;
            _status = value;
            var status = value;   // 快照：闭包读字段可能已被后续翻转覆盖
            Task.Run(() => StatusChanged?.Invoke(status));
        }
    }

    public TTLSerialClient(string connStr, int port = 115200)
    {
        _connStr = connStr;
        _port = port;
    }

    /// <summary>接管自动探测已握手的串口：不再开口、不再发首次 HELLO。</summary>
    internal TTLSerialClient(string connStr, IDiscoveryPort port, int baudrate)
    {
        _connStr = connStr;
        _port = baudrate;
        _serial = port;
        _adopted = true;
    }

    public override void Connect()
    {
        if (_t != null)
            return;

        if (!_adopted)
            _serial = new SerialPortHandle(_connStr, _port);

        source = new CancellationTokenSource();
        var token = source.Token;
        _t = Task.Run(() =>
        {
            Loop();
        },
        token);
    }

    public override void Disconnect()
    {
        source?.Cancel();
        ClearQueue();
        // 有界等待写循环退出：其 finally 会 Close 串口。不同步等待时，
        // 重连路径上新 client 的 Open() 会与旧 Close 竞争同一 COM 口
        // （Windows 独占打开），造成间歇性 UnauthorizedAccessException。
        var t = _t;
        if (t != null)
        {
            try { t.Wait(1500); }
            catch { /* 任务已故障结束也视为退出（循环 finally 已关闭串口） */ }
        }
    }

    void Loop()
    {
        try
        {
            byte[] inBuffer = new byte[2550];
            if (_adopted)
            {
                CurrentStatus = Status.Connected;
            }
            else
            {
                _serial.Open();
                _serial.DiscardInput();
                // say hello
                var hellobytes = new byte[] { EzDvCommand.Ready, EzDvCommand.Ready, EzDvCommand.Hello };
                _serial.Write(hellobytes);
                BytesSent?.Invoke(_connStr, hellobytes);
            }
            var outBuffer = new List<byte>();
            while (!source.IsCancellationRequested)
            {
                // read
                if (_serial.BytesToRead > 0)
                {
                    int count = _serial.Read(inBuffer);
#if DEBUG
                    Debug.WriteLine($"[{_connStr}] " + string.Join(" ", inBuffer.Take(count).Select(b => b.ToString("X2"))));
#endif
                    lock (_inBuffer)
                    {
                        _inBuffer.Clear();
                        _inBuffer.AddRange(inBuffer.Take(count));
                    }

                    if (inBuffer[0] == Reply.Hello)
                    {
                        // hello received（状态翻转经 setter 统一触发，此处不再重复发事件）
                        CurrentStatus = Status.Connected;
                    }
                    BytesReceived?.Invoke(_connStr, _inBuffer.ToArray());
#if DEBUG
                    if (_time != DateTime.MinValue)
                        Debug.WriteLine("Delay: " + (DateTime.Now - _time).TotalMilliseconds);
#endif
                }

                // write
                outBuffer.Clear();
                while (_outQueue.TryDequeue(out var item))
                    outBuffer.AddRange(item);
                if (outBuffer.Count > 0)
                {
                    var bytes = outBuffer.ToArray();
                    _serial.Write(bytes);
                    BytesSent?.Invoke(_connStr, bytes);
                }

                // cpu optimization
                Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[{_connStr}] TTLSerialClient 异常退出: {ex}");
            CurrentStatus = Status.Error;
        }
        finally
        {
            _serial.Dispose();
        }
    }

    public override void Write(params byte[] val)
    {
        if (_t == null)
            return;
#if DEBUG
        Debug.WriteLine("Output: " + string.Join(" ", val.Select(b => b.ToString("X2"))));
#endif
        _outQueue.Enqueue(val);
        _time = DateTime.Now;
    }

    public override void ClearQueue()
    {
        while (_outQueue.TryDequeue(out _))
        {
        }
    }
}