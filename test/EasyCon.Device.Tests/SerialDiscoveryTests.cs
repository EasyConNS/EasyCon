using EasyDevice;
using EasyDevice.Connection;
using System.Collections.Concurrent;

namespace EasyCon.Device.Tests;

[TestFixture]
public class SerialDiscoveryTests
{
    private const string Hello = "A5A581";
    private const string StatusQuery = "A55A01000202";

    [TestCase(921600, false, 2)]
    [TestCase(115200, false, 3)]
    [TestCase(9600, false, 4)]
    [TestCase(921600, true, 3)]
    public async Task Connect_TransfersOneHandleAndWritesUsingDetectedProtocol(int rate, bool pad, int hellos)
    {
        Wire wire = new(rate, pad);
        NintendoSwitch device = new(_ => wire, 40);
        try
        {
            Assert.That(device.TryConnect("test"), Is.EqualTo(NintendoSwitch.ConnectResult.Success), device.LastConnectionError);
            Assert.That(device.SupportsLegacyCommands, Is.EqualTo(!pad));
            Assert.That(wire.Rate, Is.EqualTo(rate));
            Assert.That(wire.Opens, Is.EqualTo(1));
            Assert.That(wire.Closes, Is.Zero);
            Assert.That(wire.Writes.Count(x => x.Data == Hello), Is.EqualTo(hellos));
            Assert.That(wire.Writes.Count(x => x.Data == StatusQuery), Is.EqualTo(pad ? 1 : 0));
            Assert.That(await device.ResetAndWaitForWriteAsync(TimeSpan.FromSeconds(2)), Is.True);
            string neutral = pad ? "A55A090001000008808080800009" : Convert.ToHexString(new SwitchReport().GetBytes());
            Assert.That(wire.Writes, Does.Contain((rate, neutral)));
        }
        finally { device.Disconnect(); }
        Assert.That(wire.Closes, Is.EqualTo(1));
    }

    [Test]
    public void Silence_IsBoundedAndPreservesBothProtocolsAt921600()
    {
        Wire wire = new(0);
        NintendoSwitch device = new(_ => wire, 15);
        Assert.That(device.TryConnect("test"), Is.EqualTo(NintendoSwitch.ConnectResult.Timeout));
        (int, string)[] round = [(921600, Hello), (115200, Hello), (9600, Hello), (921600, StatusQuery)];
        Assert.That(wire.Writes, Is.EqualTo(Enumerable.Repeat(round, 4).SelectMany(r => r)));
        Assert.That(wire.Closes, Is.EqualTo(1));
        Assert.That(device.LastConnectionError, Does.Contain("EasyCon").And.Contain("pokeldn-pad"));
    }

    [Test]
    public void RejectedHighRate_SkipsBothCandidates()
    {
        using Wire wire = new(9600) { RejectHigh = true };
        SerialMatch match = SerialDiscovery.Probe(wire, CancellationToken.None, 30);
        Assert.That(match.BaudRate, Is.EqualTo(9600));
        Assert.That(wire.Writes.Select(x => x.Rate), Is.EqualTo(new[] { 115200, 9600, 9600 }));
    }

    [Test]
    public void Identification_DropsNoiseAndOldFramesAndDoesNotStartSession()
    {
        using Wire wire = new(921600, true) { Booting = true };
        SerialMatch match = SerialDiscovery.Probe(wire, CancellationToken.None, 40);
        Assert.That(match.PadStatus?.Mounted, Is.False);
        Assert.That(wire.Writes.Count(x => x.Data == StatusQuery), Is.EqualTo(3));
        Assert.That(wire.Writes.All(x => x.Data is Hello or StatusQuery), Is.True);
    }

    [Test]
    public void FailedInitialization_DoesNotRestartDiscovery()
    {
        Wire wire = new(921600, true) { RejectStop = true };
        NintendoSwitch device = new(_ => wire, 30);
        Assert.That(device.TryConnect("test"), Is.EqualTo(NintendoSwitch.ConnectResult.Error));
        Assert.That(wire.Writes.Count(x => x.Data == Hello), Is.EqualTo(3));
        Assert.That(wire.Closes, Is.EqualTo(1));
    }

    [Test]
    public async Task Disconnect_CancelsPendingDiscovery()
    {
        Wire wire = new(0);
        NintendoSwitch device = new(_ => wire, 300);
        Task<NintendoSwitch.ConnectResult> pending = Task.Run(() => device.TryConnect("test"));
        Assert.That(SpinWait.SpinUntil(() => !wire.Writes.IsEmpty, 2000), Is.True);
        device.Disconnect();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); Assert.Fail("Expected cancellation"); }
        catch (OperationCanceledException) { }
        Assert.That(wire.Writes.Count, Is.EqualTo(1));
        Assert.That(wire.Closes, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void DrainFailureOrUnplug_IsTerminal(bool blocked)
    {
        Wire wire = new(0) { Blocked = blocked, Unplugged = !blocked };
        NintendoSwitch device = new(_ => wire, 100);
        Assert.That(device.TryConnect("test"), Is.EqualTo(NintendoSwitch.ConnectResult.Error));
        Assert.That(wire.Writes.Count, Is.EqualTo(blocked ? 0 : 1));
        Assert.That(wire.Closes, Is.EqualTo(1));
    }

    private sealed class Wire(int winner, bool pad = false) : IDiscoveryPort
    {
        private readonly Queue<byte> _input = new();
        public readonly ConcurrentQueue<(int Rate, string Data)> Writes = new();
        public int Rate = 115200;
        public int Opens;
        public int Closes;
        public bool RejectHigh, Booting, RejectStop, Blocked, Unplugged;
        public int BytesToWrite => Blocked ? 1 : 0;
        public int BytesToRead => _input.Count;
        public void Open() => Opens++;
        public void Dispose() => Closes++;
        public void DiscardInput() => _input.Clear();
        public void SetTimeouts(int read, int write) { }
        public bool TrySetBaudRate(int rate)
        {
            if (RejectHigh && rate == 921600) return false;
            Rate = rate;
            return true;
        }
        public int Read(byte[] buffer)
        {
            if (Unplugged) throw new IOException("unplugged");
            if (_input.Count == 0) { Thread.Sleep(1); throw new TimeoutException(); }
            int count = Math.Min(3, _input.Count);
            for (int i = 0; i < count; i++) buffer[i] = _input.Dequeue();
            return count;
        }
        public void Write(byte[] bytes)
        {
            string data = Convert.ToHexString(bytes);
            Writes.Enqueue((Rate, data));
            if (Rate != winner) return;
            if (data == Hello)
            {
                if (!pad || (Booting && Writes.Count == 1)) Reply("458080");
            }
            else if (pad && data == StatusQuery)
            {
                int attempt = Writes.Count(x => x.Data == StatusQuery);
                if (Booting && attempt == 1) return;
                if (Booting && attempt == 2) { Reply("A55A5802"); return; }
                Reply("A55A0200810081A55A060082020000000084A55A060082000000000000A55A060082000000000082");
            }
            else if (pad) Reply(RejectStop && bytes[4] == 3 ? "A55A020081FF80" : "A55A0200810081");
        }
        private void Reply(string hex)
        {
            foreach (byte b in Convert.FromHexString(hex)) _input.Enqueue(b);
        }
    }
}