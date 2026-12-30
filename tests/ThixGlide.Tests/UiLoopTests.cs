using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using static ThixGlide.Tests.UiLoop;

namespace ThixGlide.Tests;

/// <summary>The pump that lets the app go on in the UI tests (<see cref="UiLoop"/>).</summary>
public sealed class UiLoopTests
{
    [AvaloniaFact]
    public void A_timer_fires_while_nothing_else_happens_on_the_UI_thread()
    {
        using var data = new TestData();
        var window = new Window { Width = 300, Height = 200, Content = new TextBlock { Text = "ThixGlide" } };
        window.Show();
        Settle(window, waitLonger: true); // drawn; nothing is left to do
        var ticks = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) => ticks++;
        timer.Start();

        WaitUntil(window, () => ticks >= 2);

        timer.Stop();
        Assert.True(ticks >= 2, $"{ticks} ticks");
    }
}
