using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;

namespace ThixGlide.Tests;

/// <summary>
/// Lets the app go on inside a UI test (<c>using static ThixGlide.Tests.UiLoop;</c>). The test runs on the UI thread, so nothing happens there unless the test lets
/// it. <c>Dispatcher.RunJobs</c> alone does not do that: it looks at the timers only after a job it ran, so in a window at rest no timer ever fired, however long
/// a test waited. The app has a loop that wakes up for its timers, and so has this.
/// </summary>
internal static class UiLoop
{
    /// <summary>How long <see cref="WaitUntil"/> waits at most (a runner of GitHub can be slow).</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>Lets the app go on until the condition holds (background work, timers); a test asserts it afterwards, for this gives up without a word.</summary>
    public static void WaitUntil(TopLevel topLevel, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < Patience)
        {
            Settle(topLevel);
        }
    }

    /// <summary>Runs what waits, draws and gives background work and timers a moment (about 120 ms; longer: 900 ms).</summary>
    public static void Settle(TopLevel topLevel, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            RunFor(TimeSpan.FromMilliseconds(waitLonger ? 30 : 15));
        }

        Dispatcher.UIThread.RunJobs();
        topLevel.UpdateLayout();
    }

    /// <summary>The loop of the dispatcher for a moment, where the app has it all the time: jobs run as they come, timers fire when they are due.</summary>
    public static void RunFor(TimeSpan time)
    {
        using var end = new CancellationTokenSource(time);
        Dispatcher.UIThread.MainLoop(end.Token);
    }
}
