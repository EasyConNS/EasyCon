using Avalonia.Controls;
using Avalonia.Threading;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace EasyCon2.Avalonia.UiTests;

/// <summary>UI 测试共用的等待辅助：在超时内泵消息并检查条件，避免忙等占满核心。</summary>
internal static class UiTestPump
{
    public static void Until(Func<bool> condition, TimeSpan? timeout = null, string? message = null, Action? beforeCheck = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(5);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            beforeCheck?.Invoke();
            Dispatcher.UIThread.RunJobs();
            if (condition())
                return;
            if (elapsed.Elapsed >= limit)
                break;
            Thread.Sleep(5);
        }
        beforeCheck?.Invoke();
        Dispatcher.UIThread.RunJobs();
        Assert.That(condition(), Is.True, message ?? $"等待条件超时（{limit.TotalSeconds}s）");
    }

    public static void UntilCompleted(Task task, TimeSpan? timeout = null)
    {
        Until(() => task.IsCompleted, timeout);
        Assert.That(task.IsCompletedSuccessfully, Is.True);
    }

    public static void Until(Window window, Func<bool> condition, string failureMessage, TimeSpan? timeout = null)
        => Until(condition, timeout, failureMessage, window.UpdateLayout);
}