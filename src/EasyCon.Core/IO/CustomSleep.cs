using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// 跨平台毫秒级精确等待原语（全局命名空间，供 Core / 脚本宿主共用）。
///
/// 语义：以单调时钟（<see cref="Stopwatch"/>）的截止时刻为准，而不是"睡够了就算"。
/// 粗粒度部分按 10ms 为内部推进粒度交给平台睡眠（Windows: timeBeginPeriod(1)+Sleep；macOS/Linux: nanosleep），
/// 末尾不足一步的尾巴与预算内的余量用短自旋收敛：平台睡眠提前收口（预算大于平台睡眠的典型超调），
/// 因此任意毫秒值（含小于 10ms 的值）都能按声明时长执行，误差落在亚毫秒级，
/// 同时自旋预算有上限，长时间等待不会把 CPU 烧满。
/// </summary>
public sealed class CustomDelay
{
    /// <summary>尾部自旋预算下限（毫秒）。</summary>
    private const double MinSpinBudgetMs = 1.0;

    /// <summary>尾部自旋预算上限（毫秒）：预算再大也没有意义，反而空转。</summary>
    private const double MaxSpinBudgetMs = 8.0;

    /// <summary>
    /// 粗睡步长（毫秒）：实现内部按 10ms 为最小分割粒度推进，
    /// 用户侧可以写任意毫秒值，剩余不足一步的尾巴由尾部自旋补齐（不取整、不丢弃）。
    /// </summary>
    private const int MaxCoarseSleepMs = 10;

    /// <summary>自旋多少次后主动让出一次 CPU，避免独占影响同进程其他线程。</summary>
    private const int SpinYieldInterval = 256;

    /// <summary>首次使用时的校准睡眠时长（毫秒）。</summary>
    private const int CalibrationSleepMs = 2;

    /// <summary>平台睡眠超调估计（毫秒，指数滑动平均）：用于动态决定尾部自旋预算。</summary>
    private static double _sleepOvershootMs;

    /// <summary>
    /// 首次使用时的校准：平台睡眠路径（JIT、P/Invoke 绑定、系统计时器）有一次性的额外开销，
    /// 先做一次短校准睡眠把这份开销吸收在这里，否则进程内第一个等待会明显超时。
    /// </summary>
    static CustomDelay()
    {
        CoarseSleep(CalibrationSleepMs, out double overshootMs);
        ObserveOvershoot(overshootMs);
    }

    /// <summary>尾部自旋预算（毫秒）：覆盖平台睡眠的典型超调，收口时不再晚于截止时刻。</summary>
    private static double SpinBudgetMs
        => Math.Min(MaxSpinBudgetMs, Math.Max(MinSpinBudgetMs, _sleepOvershootMs + 1.5));

    /// <summary>精确等待：至少等待 <paramref name="millisecondsTimeout"/> 毫秒（单调时钟判定）。</summary>
    public static void Delay(int millisecondsTimeout, CancellationToken token)
        => WaitUntil(DeadlineFromNow(millisecondsTimeout), token, spinTail: true);

    /// <summary>跨平台精确毫秒级延迟（误差通常 &lt; 1ms）。</summary>
    public static void AISleep(int milliseconds)
        => WaitUntil(DeadlineFromNow(milliseconds), CancellationToken.None, spinTail: false);

    /// <summary>
    /// 等待到指定的单调时钟截止时刻（<see cref="Stopwatch"/> 时间戳）。
    /// </summary>
    /// <param name="deadlineTicks">截止时刻（Stopwatch.GetTimestamp 口径）。</param>
    /// <param name="token">取消令牌：取消时立即抛出 <see cref="OperationCanceledException"/>。</param>
    /// <param name="spinTail">true = 尾部自旋（精确收口）；false = 尾部让出（低 CPU）。</param>
    public static void WaitUntil(long deadlineTicks, CancellationToken token, bool spinTail = true)
    {
        int spins = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long remaining = deadlineTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0) return;
            double remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
            double budget = SpinBudgetMs;
            if (remainingMs > budget + 1.0)
            {
                int sleepMs = (int)Math.Floor(remainingMs - budget);
                if (sleepMs > MaxCoarseSleepMs) sleepMs = MaxCoarseSleepMs;
                CoarseSleep(sleepMs, out double overshootMs);
                ObserveOvershoot(overshootMs);
                continue;
            }
            if (spinTail)
            {
                Thread.SpinWait(32);
                if (++spins % SpinYieldInterval == 0) Thread.Yield();
            }
            else
            {
                Thread.Yield();
            }
        }
    }

    /// <summary>
    /// 预热：触发一次性校准睡眠。
    /// 校准必须在计时窗口开始之前完成，否则首个等待会被冷启动开销拖慢。
    /// </summary>
    public static void WarmUp()
    {
    }

    /// <summary>从当前时刻起 deadline 毫秒后的单调时钟截止时刻。</summary>
    public static long DeadlineFromNow(int milliseconds)
    {
        if (milliseconds <= 0) return Stopwatch.GetTimestamp();
        return Stopwatch.GetTimestamp() + (long)Math.Round(milliseconds * (double)Stopwatch.Frequency / 1000.0);
    }

    /// <summary>平台睡眠，并回报本次睡眠的超调量（实际时长 - 请求时长，毫秒）。</summary>
    private static void CoarseSleep(int milliseconds, out double overshootMs)
    {
        long start = Stopwatch.GetTimestamp();
        PlatformSleep(milliseconds);
        long elapsed = Stopwatch.GetTimestamp() - start;
        overshootMs = elapsed * 1000.0 / Stopwatch.Frequency - milliseconds;
    }

    /// <summary>滑动更新睡眠超调估计（只统计超调，欠调交给尾部自旋收敛）。</summary>
    private static void ObserveOvershoot(double overshootMs)
    {
        if (overshootMs <= 0) return;
        _sleepOvershootMs = _sleepOvershootMs <= 0
            ? overshootMs
            : 0.7 * _sleepOvershootMs + 0.3 * overshootMs;
    }

    /// <summary>平台特定的睡眠实现。</summary>
    private static void PlatformSleep(int milliseconds)
    {
        if (milliseconds <= 0) return;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Windows: 使用 timeBeginPeriod + Sleep
            TimeBeginPeriod(1);
            try
            {
                Thread.Sleep(milliseconds);
            }
            finally
            {
                TimeEndPeriod(1);
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ||
                 RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            // Linux/macOS: 使用 nanosleep 实现微秒级精度
            Nanosleep(milliseconds * 1_000_000L);
        }
        else
        {
            Thread.Sleep(milliseconds);
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    [DllImport("libc", SetLastError = true, EntryPoint = "nanosleep")]
    private static extern int Nanosleep(ref Timespec req, ref Timespec rem);

    private static void Nanosleep(long nanoseconds)
    {
        var req = new Timespec
        {
            tv_sec = nanoseconds / 1_000_000_000,
            tv_nsec = nanoseconds % 1_000_000_000
        };
        var rem = new Timespec();

        // nanosleep 可能被信号中断，用剩余时间继续睡
        while (Nanosleep(ref req, ref rem) != 0)
        {
            if (rem.tv_sec == 0 && rem.tv_nsec == 0) break;
            req = rem;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long tv_sec;   // 秒
        public long tv_nsec;  // 纳秒
    }
}