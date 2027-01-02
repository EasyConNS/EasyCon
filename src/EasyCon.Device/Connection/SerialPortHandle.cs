using EasyDevice.Connection.Pokeldn;
using System.IO.Ports;

namespace EasyDevice.Connection;

/// <summary>自动探测与会话共用的串口句柄；开口控制线策略与原生连接一致。</summary>
internal interface IDiscoveryPort : IPokeldnSerialPort
{
    int BytesToWrite { get; }
    int BytesToRead { get; }
    void SetTimeouts(int readMilliseconds, int writeMilliseconds);
    bool TrySetBaudRate(int baudrate);
}

internal sealed class SerialPortHandle(string portName, int baudrate) : IDiscoveryPort
{
    private readonly SerialPort _port = new(portName, baudrate)
    {
        DtrEnable = false,
        RtsEnable = false,
        Handshake = Handshake.None,
        ReadTimeout = 50,
        WriteTimeout = 1000
    };

    public int BytesToWrite => _port.BytesToWrite;
    public int BytesToRead => _port.BytesToRead;

    public void Open()
    {
        // 非 Windows 先拉高再按“先 RTS、后 DTR”撤销，避免自动下载电路复位 ESP32。
        if (!OperatingSystem.IsWindows())
        {
            _port.DtrEnable = true;
            _port.RtsEnable = true;
        }
        _port.Open();
        if (!OperatingSystem.IsWindows())
        {
            _port.RtsEnable = false;
            _port.DtrEnable = false;
        }
        _port.DiscardInBuffer();
        _port.DiscardOutBuffer();
    }

    public void SetTimeouts(int readMilliseconds, int writeMilliseconds)
    {
        _port.ReadTimeout = readMilliseconds;
        _port.WriteTimeout = writeMilliseconds;
    }

    public bool TrySetBaudRate(int baudrate)
    {
        try
        {
            _port.BaudRate = baudrate;
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public void DiscardInput() => _port.DiscardInBuffer();
    public void Write(byte[] bytes) => _port.Write(bytes, 0, bytes.Length);
    public int Read(byte[] buffer) => _port.Read(buffer, 0, buffer.Length);
    public void Dispose() => _port.Dispose();
}