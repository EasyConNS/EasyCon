using EasyDevice.Connection.Pokeldn;
using System.Diagnostics;

namespace EasyDevice.Connection;

/// <summary>探测命中结果；Port 的所有权随命中移交给会话，失败时由探测器释放。</summary>
internal sealed record SerialMatch(int BaudRate, bool IsPad, PokeldnStatus? PadStatus, IDiscoveryPort Port);

/// <summary>单句柄自动速率匹配：EasyCon 921600/115200/9600，再 pokeldn-pad 921600。</summary>
internal static class SerialDiscovery
{
    private const int TotalBudgetMilliseconds = 5000;
    private const int MaxRounds = 4;
    private const int DrainBudgetMilliseconds = 50;

    internal static SerialMatch? Probe(IDiscoveryPort port, CancellationToken token, int slotMilliseconds)
    {
        bool ownsPort = true;
        try
        {
            port.Open();
            port.SetTimeouts(10, 1000);
            Stopwatch total = Stopwatch.StartNew();
            (int Baud, bool Pad)[] candidates =
            [
                (921600, false), (115200, false), (9600, false), (921600, true)
            ];
            bool fastRejected = false;
            int current = 115200;
            for (int round = 0; round < MaxRounds; round++)
            {
                foreach ((int baud, bool pad) in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if (total.ElapsedMilliseconds >= TotalBudgetMilliseconds)
                        return null;
                    if (fastRejected && baud == 921600)
                        continue;
                    if (baud != current)
                    {
                        DrainOutput(port, token, total);
                        if (!port.TrySetBaudRate(baud))
                        {
                            if (baud == 921600)
                            {
                                fastRejected = true;
                                continue;
                            }
                            throw new IOException($"串口驱动拒绝波特率 {baud}。");
                        }
                        current = baud;
                    }
                    port.DiscardInput();
                    long deadline = Math.Min(total.ElapsedMilliseconds + slotMilliseconds, TotalBudgetMilliseconds);
                    if (!pad)
                    {
                        if (HelloConfirmed(port, token, total, deadline))
                        {
                            ownsPort = false;
                            return new SerialMatch(baud, false, null, port);
                        }
                    }
                    else
                    {
                        PokeldnStatus? status = ProbePad(port, token, total, deadline);
                        if (status != null)
                        {
                            ownsPort = false;
                            return new SerialMatch(baud, true, status, port);
                        }
                    }
                }
            }
            return null;
        }
        finally
        {
            if (ownsPort)
                port.Dispose();
        }
    }

    private static void DrainOutput(IDiscoveryPort port, CancellationToken token, Stopwatch total)
    {
        Stopwatch drain = Stopwatch.StartNew();
        while (port.BytesToWrite > 0)
        {
            token.ThrowIfCancellationRequested();
            if (drain.ElapsedMilliseconds >= DrainBudgetMilliseconds || total.ElapsedMilliseconds >= TotalBudgetMilliseconds)
                throw new IOException("串口输出未排空，停止探测。");
            Thread.Sleep(1);
        }
    }

    private static int ReadOrZero(IDiscoveryPort port, byte[] buffer)
    {
        try
        {
            return port.Read(buffer);
        }
        catch (TimeoutException)
        {
            return 0;
        }
    }

    /// <summary>两次独立 HELLO 各得到一个 80 才命中；同一读块里的 80 80 不算确认。</summary>
    private static bool HelloConfirmed(IDiscoveryPort port, CancellationToken token, Stopwatch total, long deadline)
    {
        byte[] hello = [EzDvCommand.Ready, EzDvCommand.Ready, EzDvCommand.Hello];
        byte[] buffer = new byte[256];
        port.Write(hello);
        bool clue = false;
        while (total.ElapsedMilliseconds < deadline)
        {
            token.ThrowIfCancellationRequested();
            int count = ReadOrZero(port, buffer);
            if (count > 0 && Array.IndexOf(buffer, Reply.Hello, 0, count) >= 0)
            {
                clue = true;
                break;
            }
        }
        if (!clue)
            return false;
        port.DiscardInput();
        port.Write(hello);
        while (total.ElapsedMilliseconds < deadline)
        {
            token.ThrowIfCancellationRequested();
            int count = ReadOrZero(port, buffer);
            if (count > 0 && Array.IndexOf(buffer, Reply.Hello, 0, count) >= 0)
                return true;
        }
        return false;
    }

    private static PokeldnStatus? ProbePad(IDiscoveryPort port, CancellationToken token, Stopwatch total, long deadline)
    {
        PokeldnFrameReader reader = new();
        port.Write(PokeldnProtocol.Frame(PokeldnProtocol.StatusRequest, []));
        byte[] buffer = new byte[256];
        while (total.ElapsedMilliseconds < deadline)
        {
            token.ThrowIfCancellationRequested();
            int count = ReadOrZero(port, buffer);
            if (count == 0)
                continue;
            foreach (PokeldnFrame frame in reader.Feed(buffer, count))
            {
                if (frame.Kind != PokeldnProtocol.StatusReply)
                    continue;
                try
                {
                    return PokeldnProtocol.ParseStatus(frame.Payload);
                }
                catch (IOException)
                {
                    // 无效状态帧忽略，继续等待合法帧。
                }
            }
        }
        return null;
    }
}