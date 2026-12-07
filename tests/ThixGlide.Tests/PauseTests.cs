using ThixGlide.Core.Business;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>
/// Pausing and the key a glide needs, against a second computer ("Mac") over TCP: nothing glides to or from a paused computer, the other one
/// hears it and keeps its mouse; with a switch key the mouse glides only while it is held – here and over there; and the receiver says Leave
/// again while the pointer keeps pressing (the key may be pressed only then), but not while a button drags.
/// </summary>
public sealed class PauseTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task Paused_nothing_glides_to_or_from_this_computer_and_the_other_one_hears_it()
    {
        var port = Start();
        try
        {
            using var mac = await TestMac.ConnectAsync(port);
            await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // paused: the Mac hears it, the edge does nothing
            GlideEngine.SetPaused(true);
            Assert.True(GlideEngine.Status.IsPaused);
            Assert.Equal(GlideMessage.PausedState(true), await mac.NextAsync());
            _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            Assert.False(_data.Input.IsCapturing);

            // the Mac's mouse comes anyway (an older version does not know pausing): it goes back at once
            await mac.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5));
            Assert.Equal(MessageKind.Release, (await mac.NextAsync()).Kind);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);

            // on again: the edge glides
            GlideEngine.SetPaused(false);
            Assert.Equal(GlideMessage.PausedState(false), await mac.NextAsync());
            _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);

            // paused while the mouse is over there: it comes home
            GlideEngine.SetPaused(true);
            Assert.Equal(GlideMessage.PausedState(true), await mac.NextAsync());
            Assert.Equal(MessageKind.Release, (await mac.NextAsync()).Kind);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            Assert.False(_data.Input.IsCapturing);
            GlideEngine.SetPaused(false);
            Assert.Equal(GlideMessage.PausedState(false), await mac.NextAsync());

            // the Mac's mouse is here and this computer pauses: that mouse goes back
            await mac.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5));
            await TestMac.WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Receiving);
            GlideEngine.SetPaused(true);
            Assert.Equal(GlideMessage.PausedState(true), await mac.NextAsync());
            Assert.Equal(MessageKind.Release, (await mac.NextAsync()).Kind);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task A_paused_computer_next_door_keeps_this_mouse_here_and_one_connecting_later_hears_the_pause_first()
    {
        var port = Start();
        try
        {
            using (var mac = await TestMac.ConnectAsync(port))
            {
                await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Count == 1);
                await mac.WriteAsync(GlideMessage.PausedState(true));
                await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Single().IsPaused);
                _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
                Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);

                await mac.WriteAsync(GlideMessage.PausedState(false));
                await TestMac.WaitForAsync(() => !GlideEngine.Status.Links.Single().IsPaused);
                _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
                Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
                Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);
            }

            await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Count == 0);

            // paused, and the Mac connects again: it hears the pause first
            GlideEngine.SetPaused(true);
            using var again = await TestMac.ConnectAsync(port);
            Assert.Equal(GlideMessage.PausedState(true), await again.NextAsync());
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task With_a_switch_key_the_mouse_glides_only_while_it_is_held_here_and_over_there()
    {
        var port = Start(SwitchKey.Control);
        try
        {
            using var mac = await TestMac.ConnectAsync(port);
            await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // at the edge without the key: nothing; with it: over – and this computer lets go of it (its key up comes captured)
            _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            _data.Input.KeysDown.Add(SwitchKey.Control);
            _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("key 0xE0 up", _data.Input.Typed);
                Assert.Contains("key 0xE4 up", _data.Input.Typed);
            }

            // over there the key held here still counts (its key up has not come): home
            _data.Input.KeysDown.Clear();
            await mac.WriteAsync(GlideMessage.Leave(ScreenEdge.Left, 0.5));
            Assert.Equal(MessageKind.Release, (await mac.NextAsync()).Kind);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);

            // over again, then the key goes up (captured, it goes to the Mac): the pointer pressing at the edge there stays there
            _data.Input.KeysDown.Add(SwitchKey.Control);
            _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);
            _data.Input.KeysDown.Clear();
            _data.Input.Sink.OnCapturedKey(KeyMap.LeftControl, false);
            Assert.Equal(GlideMessage.Press(KeyMap.LeftControl, false), await mac.NextAsync());
            await mac.WriteAsync(GlideMessage.Leave(ScreenEdge.Left, 0.5));
            await Task.Delay(200);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);

            // the key held over there (the right one): home
            _data.Input.Sink.OnCapturedKey(KeyMap.RightControl, true);
            Assert.Equal(GlideMessage.Press(KeyMap.RightControl, true), await mac.NextAsync());
            await mac.WriteAsync(GlideMessage.Leave(ScreenEdge.Left, 0.5));
            Assert.Equal(MessageKind.Release, (await mac.NextAsync()).Kind);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task Pressing_on_against_an_edge_says_Leave_again_but_never_while_a_button_drags()
    {
        var port = Start();
        try
        {
            using var mac = await TestMac.ConnectAsync(port, moveDatagrams: false);
            await TestMac.WaitForAsync(() => GlideEngine.Status.Links.Count == 1);
            await mac.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5));
            await TestMac.WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Receiving);

            await mac.WriteAsync(GlideMessage.Move(-3000, 0));
            Assert.Equal(MessageKind.Leave, (await mac.NextAsync()).Kind);

            // still pressing a moment later: Leave again (the Mac may want a key held, pressed only now)
            await Task.Delay(350);
            await mac.WriteAsync(GlideMessage.Move(-10, 0));
            var again = await mac.NextAsync();
            Assert.Equal((MessageKind.Leave, ScreenEdge.Left), (again.Kind, again.Edge));

            // a window dragged against the edge (the left button down): no Leave again
            await mac.WriteAsync(GlideMessage.Click(PointerButton.Left, true));
            await Task.Delay(350);
            await mac.WriteAsync(GlideMessage.Move(-10, 0));
            Assert.Null(await mac.NextOrNoneAsync(TimeSpan.FromMilliseconds(500)));
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    private static int Start(SwitchKey key = SwitchKey.None)
    {
        var port = TestMac.FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0, SwitchKey = key });
        GlideEngine.Start();
        return port;
    }
}
