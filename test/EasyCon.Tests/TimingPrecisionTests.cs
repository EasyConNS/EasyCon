using EasyCon.Core;
using EasyCon.Core.Input;
using EasyCon.Core.Maa;
using EasyCon.Core.Runner;
using EasyCon.Script;
using EasyCon.Tests.Support;
using EasyDevice;
using EasyDevice.Connection;
using EasyScript;
using System.Diagnostics;
using System.Globalization;

namespace EasyCon.Tests;

/// <summary>
/// 脚本计时精度：WAIT 时长与按键保持时长都落在声明值 ±1ms 内。
/// 脚本取自 examples/timing_precision.ecs（仓库既有 .ecs 脚本位置），
/// 经桌面执行桥 EcxVm.Run 真实计时（不是桩）。
/// 覆盖三层：
/// ① 功能层——≥50ms 的时长（wait 50/100/200、按键保持 50ms）行为与时序正确；
/// ② 精度层——脚本时长 ≥10ms（wait 10/15），按 1ms 判定标准校验；
/// ③ 实现层——小于 10ms 的时长（1/5/9ms）直接测等待原语，确认按 10ms 粒度推进时
///    尾巴会补齐、不取整到 10ms。
/// 说明：进程内首次执行带 JIT 预热开销，先热身再统计；偶发的操作系统调度/GC 停顿
/// 会记在个别轮次上，因此判定用"典型值 + 超差轮次比例"，并允许重试。
/// </summary>
[TestFixture]
public class TimingPrecisionTests
{
    private const int ToleranceMilliseconds = 1;
    private const int Rounds = 10;
    private const int WarmupRounds = 3;
    private const int MaxAttempts = 3;
    private const int KeyHoldMilliseconds = 50;
    private const int LongKeyHoldMilliseconds = 100;

    /// <summary>功能层：≥50ms 的 WAIT 时长。</summary>
    [Test]
    public void ScriptWait_AtLeast50ms_KeepsDeclaredTiming()
    {
        CompileResult result = CompileScript();
        Warmup(result, null);
        AssertMetrics("脚本 WAIT（≥50ms）", ["wait_50", "wait_100", "wait_200"],
            () => Collect(result, null, ["wait_50", "wait_100", "wait_200"]));
    }

    /// <summary>精度层：脚本时长 ≥10ms，按 1ms 判定标准校验（10/15ms，覆盖不是 10 倍数的取值）。</summary>
    [Test]
    public void ScriptWait_MillisecondPrecision()
    {
        CompileResult result = CompileScript();
        Warmup(result, null);
        AssertMetrics("脚本 WAIT（10/15ms）", ["wait_10", "wait_15"],
            () => Collect(result, null, ["wait_10", "wait_15"]));
    }

    /// <summary>功能层：按键保持时长（A 50 / A 100）。两次时间窗相减抵消"按下/释放"的设备 I/O 开销。</summary>
    [Test]
    public void ScriptKeyHold_KeepsDeclaredTiming()
    {
        CompileResult result = CompileScript();
        var connection = new FakeConnection();
        using PadSession pad = new(new FakeDevice(connection));
        InputOwner owner = pad.CurrentOwner;
        pad.Execute(Connect(owner), owner, CancellationToken.None);
        Assert.That(pad.IsConnected, Is.True, "假设备应处于就绪状态");
        var scriptPad = new PadSessionPad(pad, owner);

        Warmup(result, scriptPad);
        Dictionary<string, List<int>> samples = [];
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            samples = Collect(result, scriptPad, ["key_50", "key_100"]);
            List<int> holds = Holds(samples);
            int median = Percentile(holds, 50);
            List<int> outliers = holds.Where(d => Math.Abs(d - KeyHoldMilliseconds) > ToleranceMilliseconds).ToList();
            string outlierText = outliers.Count > 0 ? "：" + string.Join(",", outliers) : "";
            TestContext.Out.WriteLine($"[脚本按键保持] 第 {attempt} 次采样：保持时长差 min={holds.Min()} max={holds.Max()} p50={median}；超 ±{ToleranceMilliseconds}ms 的轮次 {outliers.Count} 组{outlierText}（A50 窗口 p50={Percentile(samples["key_50"], 50)}ms、A100 窗口 p50={Percentile(samples["key_100"], 50)}ms）");
            if (Math.Abs(median - KeyHoldMilliseconds) <= ToleranceMilliseconds && outliers.Count <= Rounds / 10)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(samples["key_50"].Min(), Is.GreaterThanOrEqualTo(50), "A 50 的时间窗不得短于声明的保持时长");
                    Assert.That(samples["key_100"].Min(), Is.GreaterThanOrEqualTo(100), "A 100 的时间窗不得短于声明的保持时长");
                });
                return;
            }
        }
        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(Percentile(Holds(samples), 50) - KeyHoldMilliseconds), Is.LessThanOrEqualTo(ToleranceMilliseconds),
                $"按键保持典型时长 {Percentile(Holds(samples), 50)}ms 超出 {KeyHoldMilliseconds} ± {ToleranceMilliseconds}ms");
            Assert.That(Holds(samples).Count(d => Math.Abs(d - KeyHoldMilliseconds) > ToleranceMilliseconds), Is.LessThanOrEqualTo(Rounds / 10),
                "按键保持超差轮次过多");
        });
    }

    /// <summary>生产脉冲路径（PadSession.input.pulse）的保持时长精度。</summary>
    [Test]
    public void KeyHold50_ProductionPulse_KeepsDeclaredTiming()
    {
        var connection = new FakeConnection();
        using PadSession pad = new(new FakeDevice(connection));
        InputOwner owner = pad.CurrentOwner;
        pad.Execute(Connect(owner), owner, CancellationToken.None);
        Assert.That(pad.IsConnected, Is.True, "假设备应处于就绪状态");

        // 预热：设备写路径的首次写入带一次性开销，先跑几次再统计
        for (int warmup = 0; warmup < WarmupRounds; warmup++)
        {
            pad.Execute(Pulse(owner, KeyHoldMilliseconds), owner, CancellationToken.None);
            pad.Execute(Pulse(owner, LongKeyHoldMilliseconds), owner, CancellationToken.None);
        }

        var holdErrors = new List<double>();
        var windows = new List<double>();
        for (int round = 0; round < Rounds * 2; round++)
        {
            Stopwatch shorter = Stopwatch.StartNew();
            pad.Execute(Pulse(owner, KeyHoldMilliseconds), owner, CancellationToken.None);
            shorter.Stop();
            Stopwatch longer = Stopwatch.StartNew();
            pad.Execute(Pulse(owner, LongKeyHoldMilliseconds), owner, CancellationToken.None);
            longer.Stop();
            double shortWindow = shorter.Elapsed.TotalMilliseconds;
            double longWindow = longer.Elapsed.TotalMilliseconds;
            double hold = longWindow - shortWindow;
            windows.Add(shortWindow);
            holdErrors.Add(hold - KeyHoldMilliseconds);
            Assert.Multiple(() =>
            {
                Assert.That(shortWindow, Is.GreaterThanOrEqualTo(KeyHoldMilliseconds), "50ms 按键的时间窗不得短于声明时长");
                Assert.That(longWindow, Is.GreaterThanOrEqualTo(LongKeyHoldMilliseconds), "100ms 按键的时间窗不得短于声明时长");
                // 两次窗口相减抵消"按下/释放"的设备 I/O 开销，差分本身带约 0.1ms 噪声
                Assert.That(hold, Is.InRange(KeyHoldMilliseconds - 0.5, KeyHoldMilliseconds + ToleranceMilliseconds),
                    $"第 {round + 1} 次按键保持差值 {hold:F3}ms（A50 窗口 {shortWindow:F3}ms、A100 窗口 {longWindow:F3}ms），超出 [{KeyHoldMilliseconds - 0.5}, {KeyHoldMilliseconds + ToleranceMilliseconds}]");
            });
        }

        TestContext.Out.WriteLine($"[按键保持（生产脉冲路径）] 保持时长差误差 min={holdErrors.Min():F3} max={holdErrors.Max():F3} p50={Percentile(holdErrors, 50):F3}；50ms 按键窗口 p50={Percentile(windows, 50):F3}ms");
    }

    /// <summary>实现层：小于 10ms 的时长（1/5/9ms）同样按声明值执行，尾巴补齐、不取整到 10ms。</summary>
    [Test]
    public void CustomDelay_Sub10ms_ElapsedStaysWithinOneMillisecond()
    {
        foreach (int duration in new[] { 1, 5, 9 })
        {
            global::CustomDelay.Delay(duration, CancellationToken.None);
            var elapsed = new List<double>();
            for (int round = 0; round < Rounds * 2; round++)
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                global::CustomDelay.Delay(duration, CancellationToken.None);
                stopwatch.Stop();
                double ms = stopwatch.Elapsed.TotalMilliseconds;
                elapsed.Add(ms);
                Assert.That(ms, Is.InRange(duration, duration + ToleranceMilliseconds),
                    $"第 {round + 1} 轮 {duration}ms 等待实际耗时 {ms:F3}ms，超出 [{duration}, {duration + ToleranceMilliseconds}]");
            }
            TestContext.Out.WriteLine($"[等待原语 {duration}ms] elapsed 样本 {elapsed.Count} 组：min={elapsed.Min():F3} max={elapsed.Max():F3} p50={Percentile(elapsed, 50):F3}");
        }
    }

    /// <summary>等待原语本身：100ms 等待的耗时误差。</summary>
    [Test]
    public void CustomDelay_Wait100_ElapsedStaysWithinOneMillisecond()
    {
        // 进程内第一次调用会执行一次性校准睡眠（JIT/P/Invoke 冷启动开销），先热身再统计
        global::CustomDelay.Delay(100, CancellationToken.None);

        var elapsed = new List<double>();
        for (int round = 0; round < Rounds * 2; round++)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            global::CustomDelay.Delay(100, CancellationToken.None);
            stopwatch.Stop();
            double ms = stopwatch.Elapsed.TotalMilliseconds;
            elapsed.Add(ms);
            Assert.That(ms, Is.InRange(100, 101), $"第 {round + 1} 轮等待原语实际耗时 {ms:F3}ms，超出 [100, 101]");
        }

        TestContext.Out.WriteLine($"[等待原语] elapsed 样本 {elapsed.Count} 组：min={elapsed.Min():F3} max={elapsed.Max():F3} p50={Percentile(elapsed, 50):F3}");
    }

    /// <summary>多轮采样 + 判定：典型值落在声明值 ±1ms 内，且超差轮次不超过 10%（系统噪声可重试）。</summary>
    static void AssertMetrics(string tag, string[] keys, Func<Dictionary<string, List<int>>> collect)
    {
        Dictionary<string, List<int>> samples = [];
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            samples = collect();
            bool ok = true;
            foreach (string key in keys)
            {
                int expected = ExpectedOf(key);
                List<int> deltas = samples[key];
                int median = Percentile(deltas, 50);
                List<int> outliers = deltas.Where(d => Math.Abs(d - expected) > ToleranceMilliseconds).ToList();
                string outlierText = outliers.Count > 0 ? "：" + string.Join(",", outliers) : "";
                TestContext.Out.WriteLine($"[{tag}] {key} 第 {attempt} 次采样：min={deltas.Min()} max={deltas.Max()} p50={median}；超 ±{ToleranceMilliseconds}ms 的轮次 {outliers.Count} 组{outlierText}");
                if (Math.Abs(median - expected) > ToleranceMilliseconds || outliers.Count > Rounds / 10)
                    ok = false;
            }
            if (ok) return;
        }
        Assert.Multiple(() =>
        {
            foreach (string key in keys)
            {
                int expected = ExpectedOf(key);
                List<int> deltas = samples[key];
                Assert.That(Math.Abs(Percentile(deltas, 50) - expected), Is.LessThanOrEqualTo(ToleranceMilliseconds),
                    $"{tag} {key}：典型差值 {Percentile(deltas, 50)}ms 超出 {expected} ± {ToleranceMilliseconds}ms");
                Assert.That(deltas.Count(d => Math.Abs(d - expected) > ToleranceMilliseconds), Is.LessThanOrEqualTo(Rounds / 10),
                    $"{tag} {key}：超差轮次过多（{string.Join(",", deltas)}）");
            }
        });
    }

    /// <summary>两次按键时间窗之差：A100 − A50 = 50ms（设备 I/O 开销相抵）。</summary>
    static List<int> Holds(Dictionary<string, List<int>> samples)
        => samples["key_100"].Zip(samples["key_50"], (longer, shorter) => longer - shorter).ToList();

    static int ExpectedOf(string key) => int.Parse(key["wait_".Length..], CultureInfo.InvariantCulture);

    static void Warmup(CompileResult result, ICGamePad? pad)
    {
        for (int warmup = 0; warmup < WarmupRounds; warmup++)
            RunScript(result, pad);
    }

    static Dictionary<string, List<int>> Collect(CompileResult result, ICGamePad? pad, string[] keys)
    {
        var samples = keys.ToDictionary(key => key, _ => new List<int>());
        for (int round = 0; round < Rounds; round++)
        {
            List<string> lines = RunScript(result, pad);
            foreach (string key in keys)
                samples[key].Add(ReadValue(lines, key + "="));
        }
        return samples;
    }

    static List<string> RunScript(CompileResult result, ICGamePad? pad)
    {
        var io = new RecordingIo();
        using var cts = new CancellationTokenSource();
        EcxVm.Run(result.Image!, EcsTestHost.Capabilities(io, pad), cts.Token, nativeSymbols: result.NativeSymbols);
        return io.Lines;
    }

    static CompileResult CompileScript()
    {
        string path = CorpusAssert.ExamplePath("timing_precision.ecs");
        if (path.Length == 0) Assert.Ignore("examples/timing_precision.ecs 不存在");
        CompileResult result = Compilation.CompileSource(File.ReadAllText(path), new CompileOptions { UseDiskCache = false });
        Assert.That(result.Diagnostics.Where(d => d.IsError).ToList(), Is.Empty, "计时精度脚本编译失败");
        return result;
    }

    static int ReadValue(List<string> lines, string prefix)
    {
        string? line = lines.FirstOrDefault(text => text.StartsWith(prefix, StringComparison.Ordinal));
        Assert.That(line, Is.Not.Null, $"脚本未输出 {prefix} 行");
        return int.Parse(line![prefix.Length..], CultureInfo.InvariantCulture);
    }

    static int Percentile(List<int> samples, int percentile)
    {
        var sorted = samples.OrderBy(v => v).ToList();
        return sorted[(sorted.Count - 1) * percentile / 100];
    }

    static double Percentile(List<double> samples, int percentile)
    {
        var sorted = samples.OrderBy(v => v).ToList();
        return sorted[(sorted.Count - 1) * percentile / 100];
    }

    static ControllerCommand Connect(InputOwner owner) => new()
    {
        Op = "device.connect",
        Port = "fake:p1-timing",
        RunId = owner.RunId,
        Epoch = owner.Epoch,
    };

    static ControllerCommand Pulse(InputOwner owner, int duration) => new()
    {
        Op = "input.pulse",
        Key = ControllerKey.FromKey(GamePadKey.A.ToECKey()),
        Duration = duration,
        Timing = DelayType.HighResolution,
        RunId = owner.RunId,
        Epoch = owner.Epoch,
    };

    /// <summary>假连接：只回报连接状态并吞掉 HID 写入（与 MaaHostTests 同款）。</summary>
    private sealed class FakeConnection : IConnection
    {
        public override event BytesTransferedHandler BytesSent = delegate { };
        public override event StatusChangedHandler StatusChanged = delegate { };
        public override Status CurrentStatus { get; protected set; } = Status.Connecting;
        public override void Connect()
        {
            CurrentStatus = Status.Connected;
            StatusChanged(Status.Connected);
        }
        public override void Disconnect() => CurrentStatus = Status.Connecting;
        public override void ClearQueue() { }
        public override void Write(params byte[] bytes) => BytesSent("fake", bytes);
    }

    /// <summary>假设备：把底层连接换成假连接，按键保持时长仍走生产实现（PadSession.input.pulse）。</summary>
    private sealed class FakeDevice(FakeConnection connection) : NintendoSwitch
    {
        protected override IConnection CreateConnection(string connStr, int baudrate) => connection;
    }

    /// <summary>把脚本按键动作转到生产脉冲路径（PadSession.input.pulse → 精确等待）。</summary>
    private sealed class PadSessionPad(PadSession pad, InputOwner owner) : ICGamePad
    {
        public DelayType DelayMethod => DelayType.HighResolution;

        public void ClickButtons(GamePadKey key, int duration, CancellationToken token)
            => Send("input.pulse", key.ToECKey(), duration, token);

        public void PressButtons(GamePadKey key)
            => Send("input.down", key.ToECKey(), 0, CancellationToken.None);

        public void ReleaseButtons(GamePadKey key)
            => Send("input.up", key.ToECKey(), 0, CancellationToken.None);

        public void ClickStick(GamePadKey key, byte x, byte y, int duration, CancellationToken token)
            => Send("input.pulse", key.ToECKey(x, y), duration, token);

        public void SetStick(GamePadKey key, byte x, byte y) { }
        public void ChangeAmiibo(uint index) { }
        public void Reset() { }

        private void Send(string op, ECKey key, int duration, CancellationToken token)
            => pad.Execute(new ControllerCommand
            {
                Op = op,
                Key = ControllerKey.FromKey(key),
                Duration = duration,
                Timing = DelayType.HighResolution,
                RunId = owner.RunId,
                Epoch = owner.Epoch,
            }, owner, token);
    }
}