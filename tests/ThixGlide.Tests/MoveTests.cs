using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ThixGlide.Core.Business;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>
/// Moves as totals and datagrams: what a datagram holds and who can open it, a burst of moves made one, and the engine against a second computer
/// ("Mac") with its own TCP connection and UDP socket – datagrams lost, late, ahead of their Enter, a click after them, the mouse at rest, and
/// the Wi-Fi kept awake.
/// </summary>
public sealed class MoveTests : IDisposable
{
    private static readonly Guid MacId = Guid.Parse("5d1e7c20-2222-4333-8444-a55566677788");

    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public void A_datagram_holds_its_total_and_only_its_key_opens_it()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var aes = new AesGcm(MoveDatagram.KeyOf(key), 16);
        using var other = new AesGcm(MoveDatagram.KeyOf(RandomNumberGenerator.GetBytes(32)), 16);
        var total = new MoveTotal(42, -1_234_567_890_123, 77);
        var datagram = MoveDatagram.Seal(aes, MacId, total);
        Assert.Equal(MoveDatagram.Length, datagram.Length);
        Assert.Equal(MacId, MoveDatagram.SenderOf(datagram));
        Assert.Equal(total, MoveDatagram.Open(aes, datagram));
        Assert.Null(MoveDatagram.Open(other, datagram));

        // the sender or the number changed (in the clear, but authenticated), the movement changed, cut short: nothing
        foreach (var index in new[] { 5, 27, 30, 50 })
        {
            var changed = datagram.ToArray();
            changed[index] ^= 1;
            Assert.Null(MoveDatagram.Open(aes, changed));
        }

        Assert.Null(MoveDatagram.SenderOf(datagram.AsSpan(0, 40)));
        Assert.Null(MoveDatagram.SenderOf("kein ThixGlide, aber genau sechzig Bytes lang ......................."u8[..MoveDatagram.Length]));

        // the key of the datagrams is not the key of the frames
        Assert.NotEqual(key, MoveDatagram.KeyOf(key));

        // totals and stamped pings on the link; a pong of an older version has no stamp
        Assert.Equal(GlideMessage.TotalOf(total), GlideMessage.Decode(GlideMessage.TotalOf(total).Encode()));
        Assert.Equal(123_456_789L, GlideMessage.Decode(GlideMessage.Stamped(MessageKind.Ping, 123_456_789).Encode())!.Value.Stamp);
        Assert.Equal(0L, GlideMessage.Decode(GlideMessage.Simple(MessageKind.Pong).Encode())!.Value.Stamp);
        Assert.Equal((5, -3), new MoveTotal(9, 12, 4).Since(new MoveTotal(8, 7, 7)));
    }

    [Fact]
    public void Moves_waiting_one_after_the_other_go_out_as_one()
    {
        var burst = new List<byte[]>();
        GlideLink.AddToBurst(burst, GlideMessage.Move(5, -3).Encode());
        GlideLink.AddToBurst(burst, GlideMessage.Move(2, 1).Encode());
        GlideLink.AddToBurst(burst, GlideMessage.Click(PointerButton.Left, true).Encode());
        GlideLink.AddToBurst(burst, GlideMessage.Move(1, 1).Encode());
        GlideLink.AddToBurst(burst, GlideMessage.TotalOf(new MoveTotal(3, 10, 0)).Encode());
        GlideLink.AddToBurst(burst, GlideMessage.TotalOf(new MoveTotal(4, 12, 1)).Encode());
        Assert.Equal(
            [GlideMessage.Move(7, -2), GlideMessage.Click(PointerButton.Left, true), GlideMessage.Move(1, 1), GlideMessage.TotalOf(new MoveTotal(4, 12, 1))],
            burst.Select(bytes => GlideMessage.Decode(bytes)!.Value));
    }

    [Fact]
    public async Task Datagrams_move_the_pointer_here_lost_late_or_ahead_of_their_enter()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            using var mac = await Mac.ConnectAsync(port);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // the first datagram of the Mac arrives: the engine says so on the connection
            mac.SendDatagram(new MoveTotal(1, 0, 0));
            Assert.Equal(MessageKind.DatagramsArrive, (await mac.NextAsync()).Kind);

            // the Mac sent Enter and then a move – the datagram is faster than the connection: it waits for the Enter
            mac.SendDatagram(new MoveTotal(2, -5, 0));
            await Task.Delay(150);
            Assert.DoesNotContain(_data.Input.Typed, entry => entry.StartsWith("move", StringComparison.Ordinal));
            await mac.WriteAsync(GlideMessage.Enter(ScreenEdge.Right, 0.4));
            await WaitForAsync(() => _data.Input.Typed.Contains("move 1912,432"));
            Assert.Equal(["move 1917,432", "move 1912,432"], Moves());

            // one lost (4), the next holds its movement as well; the lost one comes late: nothing
            mac.SendDatagram(new MoveTotal(3, -15, 0));
            await WaitForAsync(() => _data.Input.Typed.Contains("move 1902,432"));
            mac.SendDatagram(new MoveTotal(5, -35, -10));
            await WaitForAsync(() => _data.Input.Typed.Contains("move 1882,422"));
            mac.SendDatagram(new MoveTotal(4, -25, 0));
            mac.SendDatagram(new MoveTotal(5, -35, -10)); // the same one again
            await Task.Delay(150);
            Assert.Equal(["move 1917,432", "move 1912,432", "move 1902,432", "move 1882,422"], Moves());

            // the total on the connection before a click: the click lands where the pointer is (the datagram of it was lost)
            await mac.WriteAsync(GlideMessage.TotalOf(new MoveTotal(7, -40, -10)));
            await mac.WriteAsync(GlideMessage.Click(PointerButton.Left, true));
            await WaitForAsync(() => _data.Input.Typed.Contains("button Left down"));
            var typed = _data.Input.Typed.ToList();
            Assert.Equal(typed.IndexOf("move 1877,422") + 1, typed.IndexOf("button Left down"));

            // a datagram that is not the Mac's (another key) moves nothing
            using var stranger = new AesGcm(RandomNumberGenerator.GetBytes(32), 16);
            mac.SendRaw(MoveDatagram.Seal(stranger, MacId, new MoveTotal(100, 500, 500)));
            await Task.Delay(150);
            Assert.Equal("move 1877,422", Moves()[^1]);
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task This_mouse_over_there_moves_by_datagrams_and_the_connection_gets_the_total_before_a_click_and_at_rest()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            using var mac = await Mac.ConnectAsync(port);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // the engine tries datagrams; the Mac says they arrive
            Assert.NotNull(await mac.NextDatagramAsync(_ => true));
            await mac.WriteAsync(GlideMessage.Simple(MessageKind.DatagramsArrive));
            await Task.Delay(100);

            // over the right edge: Enter on the connection (nothing moved yet: no total before it)
            _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);

            // moves go as datagrams – the total of all of them
            _data.Input.Sink.OnCapturedMove(5, -3);
            _data.Input.Sink.OnCapturedMove(2, 1);
            var moved = await mac.NextDatagramAsync(total => (total.X, total.Y) == (7, -2));
            Assert.NotNull(moved);

            // a click: the total goes on the connection first (a lost datagram must not move the click)
            _data.Input.Sink.OnCapturedButton(PointerButton.Right, true);
            var before = await mac.NextAsync();
            Assert.Equal(MessageKind.MoveTotal, before.Kind);
            Assert.Equal((7L, -2L), (before.Total.X, before.Total.Y));
            Assert.Equal(GlideMessage.Click(PointerButton.Right, true), await mac.NextAsync());

            // a move and rest: the datagram, then the same total on the connection
            _data.Input.Sink.OnCapturedMove(10, 0);
            Assert.NotNull(await mac.NextDatagramAsync(total => (total.X, total.Y) == (17, -2)));
            var atRest = await mac.NextAsync();
            Assert.Equal(MessageKind.MoveTotal, atRest.Kind);
            Assert.Equal((17L, -2L), (atRest.Total.X, atRest.Total.Y));

            // resting over there: datagrams go on and on (the Wi-Fi of the Mac stays awake), with new numbers, nothing moved
            var first = await mac.NextDatagramAsync(_ => true);
            var second = await mac.NextDatagramAsync(_ => true);
            Assert.True(second!.Value.Number > first!.Value.Number);
            Assert.Equal((17L, -2L), (second.Value.X, second.Value.Y));
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task An_older_thixglide_gets_its_moves_on_the_connection_and_no_datagrams()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        try
        {
            GlideEngine.Start();
            using var mac = await Mac.ConnectAsync(port, moveDatagrams: false);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);
            _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(MessageKind.Enter, (await mac.NextAsync()).Kind);
            _data.Input.Sink.OnCapturedMove(5, -3);
            Assert.Equal(GlideMessage.Move(5, -3), await mac.NextAsync());
            _data.Input.Sink.OnCapturedButton(PointerButton.Left, true);
            Assert.Equal(GlideMessage.Click(PointerButton.Left, true), await mac.NextAsync());
            Assert.Null(await mac.NextDatagramAsync(_ => true, TimeSpan.FromMilliseconds(400)));
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    private List<string> Moves() => _data.Input.Typed.Where(entry => entry.StartsWith("move", StringComparison.Ordinal)).ToList();

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the engine did not get there");
            await Task.Delay(10);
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

    /// <summary>The other computer: its own key, a TCP connection to the engine (paired by a code) and its own UDP socket on loopback.</summary>
    private sealed class Mac : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private FrameStream _frames = null!;
        private AesGcm? _send;
        private AesGcm? _receive;
        private IPEndPoint _engine = null!;
        private long _lastNumber;

        public static async Task<Mac> ConnectAsync(int port, bool moveDatagrams = true)
        {
            var mac = new Mac();
            var (code, _) = PairingService.StartCode();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            mac._frames = new FrameStream(client.GetStream());
            mac._engine = new IPEndPoint(IPAddress.Loopback, port);
            var hello = new Hello
            {
                ComputerId = MacId, Name = "Mac", Platform = ComputerPlatform.MacOS, PublicKey = Convert.ToBase64String(mac._key.ExportSubjectPublicKeyInfo()),
                Port = ((IPEndPoint)mac._udp.Client.LocalEndPoint!).Port, MoveDatagrams = moveDatagrams,
            };
            await GlideHandshake.CallAsync(mac._frames, hello, "127.0.0.1", code, null, CancellationToken.None,
                data => mac._key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            mac._send = new AesGcm(mac._frames.DatagramSendKey!, 16);
            mac._receive = new AesGcm(mac._frames.DatagramReceiveKey!, 16);
            return mac;
        }

        public Task WriteAsync(GlideMessage message) => _frames.WriteAsync(message.Encode(), CancellationToken.None);

        public void SendDatagram(MoveTotal total) => SendRaw(MoveDatagram.Seal(_send!, MacId, total));

        public void SendRaw(byte[] datagram) => _udp.Send(datagram, datagram.Length, _engine);

        /// <summary>The next message of the engine on the connection (pings and pongs skipped), at most 5 s.</summary>
        public async Task<GlideMessage> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var message = GlideMessage.Decode(await _frames.ReadAsync(timeout.Token));
                if (message is { Kind: not (MessageKind.Ping or MessageKind.Pong) } real)
                {
                    return real;
                }
            }
        }

        /// <summary>The next datagram of the engine that opens with the key of this connection and matches (null: none in time).</summary>
        public async Task<MoveTotal?> NextDatagramAsync(Func<MoveTotal, bool> wanted, TimeSpan? within = null)
        {
            using var timeout = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var result = await _udp.ReceiveAsync(timeout.Token);
                    if (MoveDatagram.Open(_receive!, result.Buffer) is not { } total)
                    {
                        continue;
                    }

                    // the numbers of the engine only count up
                    Assert.True(total.Number > _lastNumber);
                    _lastNumber = total.Number;
                    if (wanted(total))
                    {
                        return total;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _frames?.Dispose();
            _udp.Dispose();
            _send?.Dispose();
            _receive?.Dispose();
            _key.Dispose();
        }
    }
}
