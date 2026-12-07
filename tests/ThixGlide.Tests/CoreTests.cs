using System.Net;
using System.Net.Sockets;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>
/// The rules of ThixGlide without a screen or a second computer: the key map of both systems, the edges of a desktop, the arrangement, the computers
/// and their checks, the messages and the handshake over a real TCP connection (encrypted, signed, a pairing code, a request), who may connect,
/// the settings and the policies.
/// </summary>
public sealed class CoreTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    // ---- Keys ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_key_travels_by_its_place_on_the_keyboard_between_windows_and_mac()
    {
        // A on Windows (scan 0x1E) is A on the Mac (key code 0x00), the arrows and the extended keys keep their E0
        Assert.Equal(0x04, KeyMap.FromWindows(0x1E, false, 0x41));
        Assert.Equal(0x00, KeyMap.ToMac(0x04));
        Assert.Equal((ushort)0x4F, KeyMap.FromWindows(0x4D, true, 0x27));
        Assert.Equal(((ushort)0x4D, true), KeyMap.ToWindows(0x4F));
        Assert.Equal(0x7C, KeyMap.ToMac(0x4F));

        // the keypad 6 (no E0) and the arrow right (E0) share 0x4D
        Assert.Equal((ushort)0x5E, KeyMap.FromWindows(0x4D, false, 0x66));

        // Pause and NumLock both come as 0x45 through the hook: the virtual key decides
        Assert.Equal(KeyMap.Pause, KeyMap.FromWindows(0x45, false, 0x13));
        Assert.Equal(KeyMap.NumLock, KeyMap.FromWindows(0x45, true, 0x90));

        // Cmd on the Mac is the Windows key; swapped it becomes Ctrl
        Assert.Equal(KeyMap.LeftGui, KeyMap.FromMac(0x37));
        Assert.Equal(KeyMap.LeftControl, KeyMap.SwapControlAndCommand(KeyMap.LeftGui));
        Assert.Equal(KeyMap.RightGui, KeyMap.SwapControlAndCommand(KeyMap.RightControl));
        Assert.Equal((ushort)0x04, KeyMap.SwapControlAndCommand(0x04));

        // a key only one system has stays there
        Assert.Null(KeyMap.ToMac(0x46));
        Assert.Equal((ushort)0, KeyMap.FromMac(0x7F));
    }

    [Fact]
    public void Every_key_of_the_table_comes_back_the_way_it_went()
    {
        foreach (var entry in KeyMap.Entries)
        {
            if (KeyMap.ToWindows(entry.Usage) is { } windows && entry.Usage is not (KeyMap.Pause or KeyMap.NumLock))
            {
                Assert.True(entry.Usage == KeyMap.FromWindows(windows.Scan, windows.Extended, 0), entry.Name);
            }

            if (KeyMap.ToMac(entry.Usage) is { } mac)
            {
                Assert.True(entry.Usage == KeyMap.FromMac(mac), entry.Name);
            }
        }

        Assert.Equal(KeyMap.Entries.Count, KeyMap.Entries.Select(entry => entry.Usage).Distinct().Count());
    }

    // ---- Edges --------------------------------------------------------------------------------------------------------

    [Fact]
    public void Only_the_edges_of_the_whole_desktop_lead_to_another_computer_and_the_corners_stay_free()
    {
        // two screens side by side, the second one smaller and lower
        var layout = new ScreenLayout([new ScreenRect(0, 0, 1920, 1080), new ScreenRect(1920, 200, 1280, 800)]);
        Assert.Equal(new ScreenRect(0, 0, 3200, 1080), layout.Bounds);
        Assert.Null(layout.EdgeAt(1919, 500)); // between the two screens of this computer
        Assert.Equal(ScreenEdge.Right, layout.EdgeAt(3199, 540)!.Value.Edge);
        Assert.Equal(0.5, layout.EdgeAt(3199, 540)!.Value.Fraction, 2);
        Assert.Equal(ScreenEdge.Left, layout.EdgeAt(0, 100)!.Value.Edge);
        Assert.Equal(ScreenEdge.Top, layout.EdgeAt(900, 0)!.Value.Edge);
        Assert.Null(layout.EdgeAt(500, 500));

        // the corners: 8 pixels from the ends of an edge do not switch
        Assert.Null(layout.EdgeAt(3199, 3, cornerSize: 8));
        Assert.NotNull(layout.EdgeAt(3199, 3, cornerSize: 0));
        Assert.Null(layout.EdgeAt(0, 1075, cornerSize: 8));
    }

    [Fact]
    public void The_pointer_comes_in_at_the_same_place_along_the_edge_and_leaves_past_an_edge()
    {
        var small = new ScreenLayout([new ScreenRect(0, 0, 1280, 800)]);
        var (x, y) = small.EntryPoint(ScreenEdge.Left, 0.5);
        Assert.Equal((2, 400), (x, y));
        Assert.Equal((1277, 0), small.EntryPoint(ScreenEdge.Right, 0));
        Assert.Equal((640, 797), small.EntryPoint(ScreenEdge.Bottom, 0.5));

        // inside: it moves; past the right edge: it stops at the edge and says where it left
        var (point, left) = small.Move(1270, 400, 5, 0);
        Assert.Equal((1275, 400), point);
        Assert.Null(left);
        (point, left) = small.Move(1278, 400, 9, 3);
        Assert.Equal((1279, 403), point);
        Assert.Equal(ScreenEdge.Right, left!.Value.Edge);
        Assert.Equal(403 / 799.0, left.Value.Fraction, 3);

        // into a gap between two screens it only stops
        var two = new ScreenLayout([new ScreenRect(0, 0, 1920, 1080), new ScreenRect(1920, 200, 1280, 800)]);
        (point, left) = two.Move(1915, 50, 30, 0);
        Assert.Null(left);
        Assert.True(two.Contains(point.X, point.Y));

        // an entry into a gap goes onto the nearest screen
        Assert.True(two.Contains(two.EntryPoint(ScreenEdge.Right, 0.02).X, two.EntryPoint(ScreenEdge.Right, 0.02).Y));
        Assert.Equal(ScreenEdge.Left, ScreenLayout.Opposite(ScreenEdge.Right));
        Assert.Equal(ScreenEdge.Top, ScreenLayout.Opposite(ScreenEdge.Bottom));
    }

    // ---- The arrangement and the computers --------------------------------------------------------------------------

    [Fact]
    public void The_neighbour_of_an_edge_is_the_enabled_computer_in_the_next_column_or_row()
    {
        var self = new Computer { Name = "PC", Column = 0, Row = 0 };
        var right = new Computer { Name = "Mac", Column = 1, Row = 0 };
        var farRight = new Computer { Name = "Laptop", Column = 2, Row = 0 };
        var above = new Computer { Name = "Oben", Column = 0, Row = -1, IsEnabled = false };
        IReadOnlyList<Computer> all = [self, right, farRight, above];
        Assert.Equal(right, Arrangement.NeighborOf(all, self, ScreenEdge.Right));
        Assert.Equal(farRight, Arrangement.NeighborOf(all, right, ScreenEdge.Right));
        Assert.Equal(self, Arrangement.NeighborOf(all, right, ScreenEdge.Left));
        Assert.Null(Arrangement.NeighborOf(all, self, ScreenEdge.Top)); // switched off
        Assert.Null(Arrangement.NeighborOf(all, self, ScreenEdge.Left));
        Assert.Equal(ScreenEdge.Right, Arrangement.EdgeBetween(self, right));
        Assert.Null(Arrangement.EdgeBetween(self, farRight));

        // the first free place: right of the anchor first, then left, below, above
        Assert.Equal((-1, 0), Arrangement.FreePlace(all, self));
        Assert.Equal((0, 0), Arrangement.FreePlace([], null));
    }

    [Fact]
    public void This_computer_keeps_its_own_record_and_a_computer_is_added_by_its_address()
    {
        var self = ComputerService.Self();
        Assert.Equal(("ANNA-PC", 0, 0), (self.Name, self.Column, self.Row));
        Assert.Equal(["192.168.178.20", "ANNA-PC"], self.Addresses);
        Assert.Equal(DeviceIdentity.Fingerprint, self.Fingerprint);
        Assert.Equal(ComputerService.CurrentPlatform, self.Platform);

        var mac = ComputerService.Create(new ComputerInput { Addresses = "192.168.178.42, MacBook-Air.local:24860", Name = "MacBook Air" });
        Assert.Equal(["192.168.178.42", "MacBook-Air.local"], mac.Addresses);
        Assert.Equal((1, 0), (mac.Column, mac.Row)); // right of this computer
        Assert.False(mac.HasKey);
        var nameless = ComputerService.Create(new ComputerInput { Addresses = "10.0.0.5" });
        Assert.Equal(("10.0.0.5", -1), (nameless.Name, nameless.Column));

        // the rules, each at its field
        Assert.Equal(nameof(ComputerInput.Addresses), Assert.Throws<BusinessException>(() => ComputerService.Create(new ComputerInput())).Field);
        Assert.Equal(nameof(ComputerInput.Addresses), Assert.Throws<BusinessException>(() => ComputerService.Create(new ComputerInput { Addresses = "nicht gültig!" })).Field);
        Assert.Equal(nameof(ComputerInput.Port), Assert.Throws<BusinessException>(() => ComputerService.Create(new ComputerInput { Addresses = "10.0.0.6", Port = 80 })).Field);
        Assert.Equal(nameof(ComputerInput.Column), Assert.Throws<BusinessException>(() =>
            ComputerService.Update(nameless.Id, ComputerService.ToInput(nameless) with { Column = 1 })).Field);
        Assert.Equal(nameof(ComputerInput.Name), Assert.Throws<BusinessException>(() =>
            ComputerService.Update(mac.Id, ComputerService.ToInput(mac) with { Name = new string('x', 65) })).Field);

        // this computer cannot be removed, its addresses are its own
        Assert.Throws<BusinessException>(() => ComputerService.Delete(self.Id));
        var renamed = ComputerService.Update(self.Id, ComputerService.ToInput(self) with { Addresses = "1.2.3.4", Description = "Schreibtisch" });
        Assert.Equal(["192.168.178.20", "ANNA-PC"], renamed.Addresses);
        Assert.Equal("Schreibtisch", renamed.Description);

        ComputerService.Delete(nameless.Id);
        Assert.Equal(["ANNA-PC", "MacBook Air"], ComputerService.List().Select(computer => computer.Name).Order());
    }

    [Fact]
    public void Moving_a_computer_onto_another_swaps_their_places()
    {
        var self = ComputerService.Self();
        var mac = ComputerService.Create(new ComputerInput { Addresses = "10.0.0.2", Name = "Mac" });
        ComputerService.Move(mac.Id, 0, 0);
        Assert.Equal((0, 0), (ComputerService.Get(mac.Id)!.Column, ComputerService.Get(mac.Id)!.Row));
        Assert.Equal((1, 0), (ComputerService.Get(self.Id)!.Column, ComputerService.Get(self.Id)!.Row));
        ComputerService.Move(mac.Id, 1, -1);
        Assert.Equal(ScreenEdge.Top, Arrangement.EdgeBetween(ComputerService.Get(self.Id)!, ComputerService.Get(mac.Id)!));
        Assert.Throws<BusinessException>(() => ComputerService.Move(mac.Id, 99, 0));
    }

    [Fact]
    public void A_computer_met_in_a_handshake_takes_the_place_of_the_one_added_by_its_address()
    {
        var added = ComputerService.Create(new ComputerInput { Addresses = "192.168.178.42", Name = "Schreibtisch-Mac" });
        var peer = new PeerInfo(Guid.NewGuid(), "MacBook-Air", ComputerPlatform.MacOS, "AAAA", DeviceIdentity.FingerprintOf("AAAA"), 24860, "192.168.178.42");
        var met = ComputerService.RecordPeer(peer);
        Assert.Equal(peer.ComputerId, met.Id);
        Assert.Equal(("Schreibtisch-Mac", ComputerPlatform.MacOS, (added.Column, added.Row)), (met.Name, met.Platform, (met.Column, met.Row)));
        Assert.True(met.HasKey);
        Assert.Null(ComputerService.Get(added.Id));
        Assert.Equal(2, ComputerService.List().Count);
    }

    // ---- Messages and the handshake ---------------------------------------------------------------------------------

    [Fact]
    public void Every_message_comes_back_as_it_was_sent()
    {
        foreach (var message in new[]
                 {
                     GlideMessage.Enter(ScreenEdge.Left, 0.25), GlideMessage.Leave(ScreenEdge.Bottom, 1), GlideMessage.Move(-12, 7), GlideMessage.Move(30000, -30000),
                     GlideMessage.Click(PointerButton.Forward, true), GlideMessage.Scroll(0, -240), GlideMessage.Press(KeyMap.LeftGui, false),
                     GlideMessage.ClipboardText("Grüße – 😀"), GlideMessage.Simple(MessageKind.Release), GlideMessage.Simple(MessageKind.Bye),
                 })
        {
            var back = GlideMessage.Decode(message.Encode());
            Assert.Equal(message with { Fraction = Math.Round(message.Fraction, 5) }, back!.Value with { Fraction = Math.Round(back.Value.Fraction, 5) });
        }

        Assert.Equal(9, GlideMessage.Move(1, 1).Encode().Length);
        Assert.Null(GlideMessage.Decode([]));
        Assert.Null(GlideMessage.Decode([200, 1, 2]));
        Assert.Null(GlideMessage.Decode([(byte)MessageKind.Button, 9, 1]));
        Assert.Null(GlideMessage.Decode([(byte)MessageKind.Move, 1, 2]));
    }

    [Fact]
    public void The_comparison_code_has_six_digits_and_a_pairing_code_only_its_digits()
    {
        Assert.Matches(@"^\d{3} \d{3}$", GlideProtocol.ComparisonCode(new byte[32]));
        Assert.NotEqual(GlideProtocol.ComparisonCode(new byte[32]), GlideProtocol.ComparisonCode([1, .. new byte[31]]));
        Assert.Equal("123456", GlideProtocol.NormalizeCode(" 123 456 "));
        Assert.Equal(GlideProtocol.CodeProof("123456", new byte[32], true), GlideProtocol.CodeProof("123 456", new byte[32], true));
        Assert.NotEqual(GlideProtocol.CodeProof("123456", new byte[32], true), GlideProtocol.CodeProof("123456", new byte[32], false));
    }

    [Fact]
    public async Task A_handshake_encrypts_and_signs_and_the_messages_arrive()
    {
        var (callerResult, calledResult, caller, called) = await HandshakeAsync(null, _ => new CallerDecision(new Verdict(VerdictOutcome.Accepted)));
        Assert.Equal(VerdictOutcome.Accepted, callerResult.FirstAnswer);
        Assert.Equal("Gerufen", callerResult.Peer.Name);
        Assert.Equal("Anrufer", calledResult.Name);
        Assert.Equal(DeviceIdentity.Fingerprint, callerResult.Peer.Fingerprint);

        await caller.WriteAsync(GlideMessage.Move(3, 4).Encode(), CancellationToken.None);
        Assert.Equal(GlideMessage.Move(3, 4), GlideMessage.Decode(await called.ReadAsync(CancellationToken.None)));
        await called.WriteAsync(GlideMessage.Press(0x04, true).Encode(), CancellationToken.None);
        Assert.Equal(GlideMessage.Press(0x04, true), GlideMessage.Decode(await caller.ReadAsync(CancellationToken.None)));
        caller.Dispose();
        called.Dispose();
    }

    [Fact]
    public async Task A_refused_caller_hears_the_reason()
    {
        var exception = await Assert.ThrowsAsync<GlideConnectionException>(() =>
            HandshakeAsync(null, _ => new CallerDecision(new Verdict(VerdictOutcome.Refused, "Nein danke."))));
        Assert.True(exception.IsRefused);
        Assert.Equal("Nein danke.", exception.Message);
    }

    [Fact]
    public async Task The_pairing_code_pairs_at_once_and_a_wrong_one_is_refused_five_times_at_most()
    {
        var (code, _) = PairingService.StartCode();
        var wrong = code == "000000" ? "111111" : "000000";
        for (var attempt = 0; attempt < PairingService.MaxCodeAttempts - 1; attempt++)
        {
            var refused = await Assert.ThrowsAsync<GlideConnectionException>(() => HandshakeAsync(wrong, PairingService.Decide));
            Assert.Contains("Kopplungscode", refused.Message);
        }

        Assert.NotNull(PairingService.ActiveCode);
        var (result, peer, caller, called) = await HandshakeAsync(code, PairingService.Decide);
        caller.Dispose();
        called.Dispose();
        Assert.True(result.CodeProven);
        Assert.True(PairingService.IsTrusted(peer.Fingerprint));
        Assert.Null(PairingService.ActiveCode); // used once
        var pairing = Assert.Single(PairingService.List());
        Assert.Equal(PairingMethod.Code, pairing.Method);

        // five wrong tries end a code
        PairingService.StartCode();
        for (var attempt = 0; attempt < PairingService.MaxCodeAttempts; attempt++)
        {
            await Assert.ThrowsAsync<GlideConnectionException>(() => HandshakeAsync("999999" == PairingService.ActiveCode?.Code ? "888888" : "999999", PairingService.Decide));
        }

        Assert.Null(PairingService.ActiveCode);
    }

    [Fact]
    public async Task An_unknown_computer_asks_once_and_both_see_the_same_comparison_code()
    {
        string? shownThere = null;
        PairingRequest? request = null;
        PairingService.RequestReceived += OnRequest;
        try
        {
            var handshake = HandshakeAsync(null, PairingService.Decide, (_, comparison) => shownThere = comparison);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (request is null && watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(20);
            }

            Assert.NotNull(request);
            Assert.Single(PairingService.PendingRequests);
            PairingService.Approve(request.Id);
            var (result, peer, caller, called) = await handshake;
            caller.Dispose();
            called.Dispose();
            Assert.Equal(VerdictOutcome.Waiting, result.FirstAnswer);
            Assert.Equal(request.ComparisonCode, shownThere);
            Assert.True(PairingService.IsTrusted(peer.Fingerprint));
            Assert.Equal(PairingMethod.Request, Assert.Single(PairingService.List()).Method);
            Assert.Empty(PairingService.PendingRequests);

            // paired: the next time it connects without asking
            request = null;
            var (again, _, caller2, called2) = await HandshakeAsync(null, PairingService.Decide);
            caller2.Dispose();
            called2.Dispose();
            Assert.Equal(VerdictOutcome.Accepted, again.FirstAnswer);
            Assert.Null(request);
        }
        finally
        {
            PairingService.RequestReceived -= OnRequest;
        }

        void OnRequest(object? sender, PairingRequest received) => request = received;
    }

    [Fact]
    public async Task A_refused_request_and_switched_off_requests_keep_a_computer_out()
    {
        PairingRequest? request = null;
        PairingService.RequestReceived += (_, received) => request = received;
        var handshake = HandshakeAsync(null, PairingService.Decide);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (request is null && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(20);
        }

        PairingService.Refuse(request!.Id);
        Assert.Contains("abgelehnt", (await Assert.ThrowsAsync<GlideConnectionException>(() => handshake)).Message);
        Assert.Empty(PairingService.List());

        SettingsService.Update(settings => settings with { AcceptRequests = false });
        Assert.Contains("Kopplungscode", (await Assert.ThrowsAsync<GlideConnectionException>(() => HandshakeAsync(null, PairingService.Decide))).Message);

        SettingsService.SetSharing(false);
        Assert.Contains("teilt gerade nicht", (await Assert.ThrowsAsync<GlideConnectionException>(() => HandshakeAsync(null, PairingService.Decide))).Message);
    }

    [Fact]
    public void Removing_a_pairing_ends_the_trust_and_removing_a_computer_ends_its_pairing()
    {
        var peer = new PeerInfo(Guid.NewGuid(), "Mac", ComputerPlatform.MacOS, "QUJD", DeviceIdentity.FingerprintOf("QUJD"), 24860, "10.0.0.9");
        var pairing = PairingService.Trust(peer, PairingMethod.Request);
        Assert.True(PairingService.IsTrusted(peer.Fingerprint));
        Assert.True(pairing.Joins(DeviceIdentity.Fingerprint, peer.Fingerprint));
        Assert.Equal("Mac", pairing.OtherName(DeviceIdentity.Fingerprint));
        Assert.Same(PairingService.Trust(peer, PairingMethod.Code).Id == pairing.Id ? pairing : null, pairing); // once

        PairingService.Delete(pairing.Id);
        Assert.False(PairingService.IsTrusted(peer.Fingerprint));

        PairingService.Trust(peer, PairingMethod.Request);
        ComputerService.Delete(peer.ComputerId);
        Assert.False(PairingService.IsTrusted(peer.Fingerprint));
        Assert.Empty(PairingService.List());
    }

    // ---- The engine ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_mouse_glides_over_an_edge_to_the_neighbour_and_comes_back()
    {
        // this computer's engine with a recording input layer; the test is the other computer ("Mac", its own key) on a TCP connection
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        var clipboard = new MemoryClipboard("Kopierter Text");
        GlideEngine.Clipboard = clipboard;
        try
        {
            GlideEngine.Start();
            Assert.True(GlideEngine.Status.IsRunning);
            Assert.NotNull(_data.Input.Sink);

            using var mac = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, mac, code);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);
            var macRecord = ComputerService.Get(MacId)!;
            Assert.Equal((1, 0), (macRecord.Column, macRecord.Row)); // right of this computer
            Assert.True(PairingService.IsTrusted(macRecord.Fingerprint));

            // ---- here → there: the pointer presses against the right edge
            _data.Input.Sink!.OnLocalMove(1919, 540, 0, 0); // nothing moved (a driver repeating the position): no glide
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.True(_data.Input.IsCapturing);
            var enter = await NextAsync(frames);
            Assert.Equal(MessageKind.Enter, enter.Kind);
            Assert.Equal(ScreenEdge.Left, enter.Edge);
            Assert.Equal(0.5, enter.Fraction, 2);
            Assert.Equal("Kopierter Text", (await NextAsync(frames)).Text);

            _data.Input.Sink.OnCapturedMove(5, -3);
            Assert.Equal(GlideMessage.Move(5, -3), await NextAsync(frames));
            _data.Input.Sink.OnCapturedButton(PointerButton.Left, true);
            Assert.Equal(GlideMessage.Click(PointerButton.Left, true), await NextAsync(frames));
            Assert.True(_data.Input.Sink.OnCapturedKey(0x04, true));
            Assert.Equal(GlideMessage.Press(0x04, true), await NextAsync(frames));

            // Ctrl and Cmd swapped for the Mac: Ctrl arrives as Cmd
            ComputerService.Update(MacId, ComputerService.ToInput(ComputerService.Get(MacId)!) with { SwapControlAndCommand = true });
            GlideEngine.RefreshComputers();
            _data.Input.Sink.OnCapturedKey(KeyMap.LeftControl, true);
            Assert.Equal(GlideMessage.Press(KeyMap.LeftGui, true), await NextAsync(frames));

            // the Mac says Leave at its left edge: the neighbour there is this computer – the mouse comes home
            await frames.WriteAsync(GlideMessage.Leave(ScreenEdge.Left, 0.25).Encode(), CancellationToken.None);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local && _data.Input.Typed.Contains("move 1917,270"));
            Assert.False(_data.Input.IsCapturing);
            Assert.Equal(MessageKind.Release, (await NextAsync(frames)).Kind);
            Assert.Contains("move 1917,270", _data.Input.Typed);

            // ---- there → here: the Mac sends its mouse
            await frames.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5).Encode(), CancellationToken.None);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Receiving && _data.Input.Typed.Contains("move 1917,540"));
            Assert.Equal("Mac", GlideEngine.Status.ActiveComputerName);
            Assert.Contains("move 1917,540", _data.Input.Typed);
            await frames.WriteAsync(GlideMessage.Move(-17, 0).Encode(), CancellationToken.None);
            await frames.WriteAsync(GlideMessage.Press(0x05, true).Encode(), CancellationToken.None);
            await frames.WriteAsync(GlideMessage.ClipboardText("Vom Mac").Encode(), CancellationToken.None);
            await WaitForAsync(() => _data.Input.Typed.Contains("key 0x05 down") && clipboard.Text == "Vom Mac" && _data.Input.Typed.Contains("move 1900,540"));
            Assert.Contains("move 1900,540", _data.Input.Typed);

            // past the right edge, where the Mac is: Leave goes back (once)
            await frames.WriteAsync(GlideMessage.Move(40, 0).Encode(), CancellationToken.None);
            await frames.WriteAsync(GlideMessage.Move(40, 0).Encode(), CancellationToken.None);
            var leave = await NextAsync(frames);
            Assert.Equal(MessageKind.Leave, leave.Kind);
            Assert.Equal(ScreenEdge.Right, leave.Edge);

            // past the left edge (nobody there): the pointer only stops
            await frames.WriteAsync(GlideMessage.Simple(MessageKind.Release).Encode(), CancellationToken.None);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local && _data.Input.Typed.Contains("release all"));
            Assert.Equal("Vom Mac", (await NextAsync(frames)).Text); // the clipboard goes back with the mouse

            // ---- the pointer still stands at the right edge the Mac's mouse left through: a touch there does not send this mouse over (it would
            // hide the pointer here and keep the Mac receiving) – only after the pointer was away from that edge once
            _data.Input.Sink.OnLocalMove(1921, 300, 2, -1);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            Assert.False(_data.Input.IsCapturing);
            _data.Input.Sink.OnLocalMove(1700, 100, -221, -200);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);

            // ---- Ctrl+Alt+Esc brings the mouse back from anywhere
            _data.Input.Sink.OnLocalMove(1919, 100, 219, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            await NextAsync(frames); // the clipboard
            _data.Input.Sink.OnCapturedKey(KeyMap.LeftControl, true);
            await NextAsync(frames);
            _data.Input.Sink.OnCapturedKey(KeyMap.LeftAlt, true);
            await NextAsync(frames);
            Assert.True(_data.Input.Sink.OnCapturedKey(KeyMap.Escape, true));
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            Assert.False(_data.Input.IsCapturing);
            var after = new List<GlideMessage>();
            while (after.LastOrDefault().Kind != MessageKind.Release)
            {
                after.Add(await NextAsync(frames));
            }

            Assert.Contains(GlideMessage.Press(KeyMap.LeftGui, false), after); // Ctrl let go (swapped: as Cmd)
            Assert.Contains(GlideMessage.Press(KeyMap.LeftAlt, false), after);

            // ---- the Mac goes: the connection ends, nothing stays pressed
            frames.Dispose();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);
        }
        finally
        {
            GlideEngine.Clipboard = null;
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task A_computer_with_a_key_nobody_paired_cannot_connect_without_asking_and_a_switched_off_one_is_dropped()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, AcceptRequests = false });
        GlideEngine.Start();
        try
        {
            using var stranger = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var refused = await Assert.ThrowsAsync<GlideConnectionException>(() => CallEngineAsync(port, stranger, null));
            Assert.True(refused.IsRefused);
            Assert.Empty(GlideEngine.Status.Links);

            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, stranger, code);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // switched off: the engine says Bye and ends the connection
            ComputerService.Update(MacId, ComputerService.ToInput(ComputerService.Get(MacId)!) with { IsEnabled = false });
            GlideEngine.RefreshComputers();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);
            frames.Dispose();
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public void A_problem_of_an_input_layer_that_started_is_shown_a_remote_desktop_session()
    {
        SettingsService.Update(settings => settings with { Port = FreePort(), IsDiscoveryEnabled = false });
        InputPlatforms.UseForTests(() => new StartedWithProblem("Remotedesktop-Sitzung"));
        GlideEngine.Start();
        try
        {
            Assert.True(GlideEngine.IsRunning);
            Assert.Equal("Remotedesktop-Sitzung", GlideEngine.Status.Problem);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task The_pointer_follows_the_moves_without_asking_the_system_and_every_edge_goes_to_the_computer_the_mouse_belongs_to()
    {
        // the case of a notebook left of a PC: the PC sends its mouse in through the right edge of this computer. Here the PC stands right
        // of this computer, but at the left edge (nobody there in this arrangement) Leave still goes back – the PC decides with its own.
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            using var pc = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, pc, code);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // the system cannot tell where the pointer is (it answers 0, 0): before, every move started there – the pointer stuck at the top left
            _data.Input.IsPositionUnknown = true;
            await frames.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.4).Encode(), CancellationToken.None);
            await WaitForAsync(() => _data.Input.Typed.Contains("move 1917,432"));
            foreach (var _ in Enumerable.Range(0, 3))
            {
                await frames.WriteAsync(GlideMessage.Move(-30, -5).Encode(), CancellationToken.None);
            }

            await WaitForAsync(() => _data.Input.Typed.Contains("move 1827,417"));
            Assert.Equal(["move 1917,432", "move 1887,427", "move 1857,422", "move 1827,417"], _data.Input.Typed.Where(entry => entry.StartsWith("move", StringComparison.Ordinal)));

            // the touchpad here moves the pointer meanwhile (a little): the next move goes on from there
            _data.Input.Sink!.OnLocalMove(500, 300, 0, 0); // a driver repeating a position moves nothing
            await frames.WriteAsync(GlideMessage.Move(1, 1).Encode(), CancellationToken.None);
            await WaitForAsync(() => _data.Input.Typed.Contains("move 1828,418"));
            _data.Input.Sink.OnLocalMove(500, 300, 6, -3);
            await frames.WriteAsync(GlideMessage.Move(5, 5).Encode(), CancellationToken.None);
            await WaitForAsync(() => _data.Input.Typed.Contains("move 505,305"));

            // far to the left: the pointer stops at the edge and Leave goes to the PC – once per push
            await frames.WriteAsync(GlideMessage.Move(-2000, 0).Encode(), CancellationToken.None);
            await frames.WriteAsync(GlideMessage.Move(-40, 0).Encode(), CancellationToken.None);
            var leave = await NextAsync(frames);
            Assert.Equal(MessageKind.Leave, leave.Kind);
            Assert.Equal(ScreenEdge.Left, leave.Edge);
            await WaitForAsync(() => _data.Input.Typed.Contains("move 0,305"));
            await frames.WriteAsync(GlideMessage.Move(10, 0).Encode(), CancellationToken.None);
            await frames.WriteAsync(GlideMessage.Move(-20, 0).Encode(), CancellationToken.None);
            Assert.Equal(MessageKind.Leave, (await NextAsync(frames)).Kind); // a new push, a new Leave (not the second move of the first push)

            // ... and at the right edge, where this computer has the PC: Leave as well
            await frames.WriteAsync(GlideMessage.Move(4000, 0).Encode(), CancellationToken.None);
            Assert.Equal(ScreenEdge.Right, (await NextAsync(frames)).Edge);
            Assert.Equal(GlideMode.Receiving, GlideEngine.Status.Mode); // until the PC takes its mouse back
            frames.Dispose();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);
        }
        finally
        {
            _data.Input.IsPositionUnknown = false;
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task The_mouse_or_touchpad_moved_where_the_other_mouse_is_gives_that_mouse_back()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            using var mac = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, mac, code);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // ---- the Mac's mouse is here; a small touch of the touchpad here only moves the pointer
            await frames.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5).Encode(), CancellationToken.None);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Receiving);
            _data.Input.Sink!.OnLocalMove(1900, 540, -10, 0);
            Assert.Equal(GlideMode.Receiving, GlideEngine.Status.Mode);

            // it moves on: the person works here now – the Mac gets its mouse back, and what it still sends does nothing here
            _data.Input.Sink.OnLocalMove(1870, 530, -30, -10);
            Assert.Equal(GlideMode.Local, GlideEngine.Status.Mode);
            Assert.Equal(MessageKind.Release, (await NextAsync(frames)).Kind);
            Assert.Contains("release all", _data.Input.Typed);
            var typed = _data.Input.Typed.Count;
            await frames.WriteAsync(GlideMessage.Move(-50, 0).Encode(), CancellationToken.None);
            await Task.Delay(200);
            Assert.Equal(typed, _data.Input.Typed.Count);

            // ---- this mouse goes to the Mac, and the Mac's own mouse moves there: the Mac gives it back – home, without a word back
            _data.Input.Sink.OnLocalMove(1950, 530, 80, 0);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            await frames.WriteAsync(GlideMessage.Simple(MessageKind.Release).Encode(), CancellationToken.None);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local);
            Assert.False(_data.Input.IsCapturing);
            frames.Dispose();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000001", false)]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff", true)]
    public async Task Two_mice_sent_to_each_other_at_once_end_with_the_one_of_the_smaller_id_over_there(string otherId, bool thisOneGoesOn)
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            Assert.Equal(thisOneGoesOn, SettingsService.ComputerId.CompareTo(Guid.Parse(otherId)) < 0);
            using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, other, code, Guid.Parse(otherId));
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // this mouse goes over the right edge – and the other computer's Enter crosses it on the way
            _data.Input.Sink!.OnLocalMove(1925, 400, 6, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            await frames.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.5).Encode(), CancellationToken.None);
            if (thisOneGoesOn)
            {
                await Task.Delay(300);
                Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
                Assert.True(_data.Input.IsCapturing);
            }
            else
            {
                // the engine says Receiving a moment before it lets go of the capture (another thread): both, then it stays so
                await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Receiving && !_data.Input.IsCapturing);
                await Task.Delay(200);
                Assert.Equal(GlideMode.Receiving, GlideEngine.Status.Mode);
                Assert.False(_data.Input.IsCapturing);
            }

            frames.Dispose();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task Connected_computers_keep_the_newer_arrangement_on_both_sides()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false });
        try
        {
            GlideEngine.Start();
            using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, other, code);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);
            var self = ComputerService.Self();
            Assert.Equal((1, 0), (ComputerService.Get(MacId)!.Column, ComputerService.Get(MacId)!.Row)); // the first free place: right
            Assert.Null(SettingsService.Get().ArrangementChangedOn); // nobody arranged anything yet: nothing travelled

            // the other computer was arranged by hand: it stands left of this one – here too
            var arranged = AppClock.Stamp();
            await frames.WriteAsync(GlideMessage.ArrangementOf(arranged, [new(MacId, -1, 0), new(self.Id, 0, 0), new(Guid.NewGuid(), 3, 3)]).Encode(), CancellationToken.None);
            await WaitForAsync(() => ComputerService.Get(MacId)!.Column == -1);
            Assert.Equal((0, 0), (ComputerService.Self().Column, ComputerService.Self().Row));
            Assert.Equal(arranged, SettingsService.Get().ArrangementChangedOn);
            Assert.Equal(MacId, Arrangement.NeighborOf(ComputerService.List(), ComputerService.Self(), ScreenEdge.Left)?.Id);

            // an older arrangement changes nothing
            await frames.WriteAsync(GlideMessage.ArrangementOf(arranged.AddMinutes(-5), [new(MacId, 0, 1), new(self.Id, 0, 0)]).Encode(), CancellationToken.None);
            await Task.Delay(300);
            Assert.Equal(-1, ComputerService.Get(MacId)!.Column);

            // arranged here by hand: the other computer gets it at once
            ComputerService.Move(MacId, 0, -1);
            var sent = await NextAsync(frames);
            Assert.Equal(MessageKind.Arrangement, sent.Kind);
            Assert.True(sent.ChangedOn > arranged);
            Assert.Contains(new ArrangementPlace(MacId, 0, -1), sent.Places!);
            Assert.Contains(new ArrangementPlace(self.Id, 0, 0), sent.Places!);
            frames.Dispose();
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 0);

            // and when it connects again, it hears the arrangement first
            frames = await CallEngineAsync(port, other, null);
            var first = await NextAsync(frames);
            Assert.Equal(MessageKind.Arrangement, first.Kind);
            Assert.Equal(sent.ChangedOn, first.ChangedOn);
            frames.Dispose();
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public void An_arrangement_travels_as_it_was_sent_and_a_broken_one_is_skipped()
    {
        var changedOn = DateTimeOffset.FromUnixTimeMilliseconds(1_765_000_000_123);
        var places = new List<ArrangementPlace> { new(Guid.NewGuid(), -1, 0), new(Guid.NewGuid(), 6, -6) };
        var decoded = GlideMessage.Decode(GlideMessage.ArrangementOf(changedOn, places).Encode())!.Value;
        Assert.Equal(MessageKind.Arrangement, decoded.Kind);
        Assert.Equal(changedOn, decoded.ChangedOn);
        Assert.Equal(places, decoded.Places);
        var bytes = GlideMessage.ArrangementOf(changedOn, places).Encode();
        Assert.Null(GlideMessage.Decode(bytes.AsSpan(0, bytes.Length - 1)));
    }

    private static readonly Guid MacId = Guid.Parse("7b0c3e2a-1111-4222-8333-944455566677");

    /// <summary>The test as another computer ("Mac", its own key) calls the engine of this computer.</summary>
    private static async Task<FrameStream> CallEngineAsync(int port, System.Security.Cryptography.ECDsa key, string? code, Guid? computerId = null)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var frames = new FrameStream(client.GetStream());
        var hello = new Hello
        {
            ComputerId = computerId ?? MacId, Name = "Mac", Platform = ComputerPlatform.MacOS, PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Port = port,
        };
        try
        {
            await GlideHandshake.CallAsync(frames, hello, "127.0.0.1", code, null, CancellationToken.None,
                data => key.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            return frames;
        }
        catch
        {
            frames.Dispose();
            throw;
        }
    }

    /// <summary>The next message of the engine (pings skipped), at most 5 s.</summary>
    private static async Task<GlideMessage> NextAsync(FrameStream frames)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var message = GlideMessage.Decode(await frames.ReadAsync(timeout.Token));
            if (message is { Kind: not (MessageKind.Ping or MessageKind.Pong) } real)
            {
                return real;
            }
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the engine did not get there");
            await Task.Delay(20);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class MemoryClipboard(string text) : IClipboardBridge
    {
        public string Text { get; private set; } = text;

        public Task<string?> GetTextAsync() => Task.FromResult<string?>(Text);

        public Task SetTextAsync(string value)
        {
            Text = value;
            return Task.CompletedTask;
        }
    }

    // ---- Settings and policies -------------------------------------------------------------------------------------------

    [Fact]
    public void The_settings_check_their_values_and_the_policy_locks_them()
    {
        Assert.Equal(nameof(AppSettings.Port), Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { Port = 80 })).Field);
        Assert.Equal(nameof(AppSettings.Port), Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { Port = 65535 })).Field);
        Assert.Equal(nameof(AppSettings.SwitchDelayMilliseconds), Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { SwitchDelayMilliseconds = -1 })).Field);
        Assert.Equal(nameof(AppSettings.CornerSize), Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { CornerSize = 500 })).Field);
        SettingsService.Update(settings => settings with { ComputerName = "  Schreibtisch  " });
        Assert.Equal("Schreibtisch", SettingsService.ComputerName);
        SettingsService.Update(settings => settings with { ComputerName = "" });
        Assert.Equal("ANNA-PC", SettingsService.ComputerName);
        var id = SettingsService.ComputerId;
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(id, SettingsService.ComputerId);

        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        Assert.Throws<BusinessException>(() => SettingsService.Update(settings => settings with { Port = 25000 }));
        Assert.Throws<BusinessException>(() => ComputerService.Create(new ComputerInput { Addresses = "10.0.0.1" }));
        Assert.Throws<BusinessException>(() => PairingService.StartCode());
        // pausing still works under the lock
        SettingsService.SetSharing(false);
        Assert.False(SettingsService.Get().IsSharingEnabled);
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableNetwork");
        Assert.Throws<BusinessException>(() => GlideEngine.PairAsync("10.0.0.1", 24860, null, null).GetAwaiter().GetResult());
    }

    [Fact]
    public void An_announcement_in_the_network_lists_a_computer_but_never_this_one()
    {
        DiscoveryService.Take(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Announcement { ComputerId = Guid.NewGuid(), Name = "Laptop", Port = 25000 }, GlideProtocol.Json), "10.0.0.7");
        DiscoveryService.Take(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Announcement { ComputerId = SettingsService.ComputerId, Name = "Ich" }, GlideProtocol.Json), "10.0.0.8");
        DiscoveryService.Take("kein JSON"u8.ToArray(), "10.0.0.9");
        DiscoveryService.Take(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Announcement { App = "Fremd", ComputerId = Guid.NewGuid() }, GlideProtocol.Json), "10.0.0.10");
        var found = Assert.Single(DiscoveryService.Computers);
        Assert.Equal(("Laptop", "10.0.0.7", 25000), (found.Name, found.Address, found.Port));
    }

    /// <summary>A real handshake over a TCP connection on this machine (both sides with this computer's key, two ids).</summary>
    private static async Task<((PeerInfo Peer, VerdictOutcome FirstAnswer, bool CodeProven) Caller, PeerInfo Called, FrameStream CallerFrames, FrameStream CalledFrames)> HandshakeAsync(
        string? code, Func<IncomingCaller, CallerDecision> decide, Action<PeerInfo, string>? onWaiting = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var callerHello = new Hello { ComputerId = Guid.NewGuid(), Name = "Anrufer", PublicKey = DeviceIdentity.PublicKey, Port = port };
        var calledHello = callerHello with { ComputerId = Guid.NewGuid(), Name = "Gerufen" };
        var answer = Task.Run(async () =>
        {
            var accepted = await listener.AcceptTcpClientAsync();
            var frames = new FrameStream(accepted.GetStream());
            try
            {
                return (await GlideHandshake.AnswerAsync(frames, calledHello, "127.0.0.1", decide, CancellationToken.None), frames);
            }
            catch
            {
                frames.Dispose();
                throw;
            }
        });

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var callerFrames = new FrameStream(client.GetStream());
        try
        {
            var callerResult = await GlideHandshake.CallAsync(callerFrames, callerHello, "127.0.0.1", code, onWaiting, CancellationToken.None);
            var (called, calledFrames) = await answer;
            return (callerResult, called, callerFrames, calledFrames);
        }
        catch
        {
            callerFrames.Dispose();
            try
            {
                await answer;
            }
            catch (Exception exception) when (exception is GlideConnectionException or IOException or SocketException)
            {
            }

            throw;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>An input layer whose hooks started but that names a problem (a remote desktop session of Windows).</summary>
    private sealed class StartedWithProblem(string problem) : NullInput(problem), IInputPlatform
    {
        bool IInputPlatform.Start(IInputSink sink)
        {
            Start(sink);
            return true;
        }
    }
}
