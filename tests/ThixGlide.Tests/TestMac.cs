using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ThixGlide.Core.Business;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>The other computer ("Mac", <see cref="Id"/>): its own key, a TCP connection to the engine (paired by a code) and its own UDP socket on loopback.</summary>
internal sealed class TestMac : IDisposable
{
    public static readonly Guid Id = Guid.Parse("5d1e7c20-2222-4333-8444-a55566677788");

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private FrameStream _frames = null!;
    private AesGcm? _send;
    private AesGcm? _receive;
    private IPEndPoint _engine = null!;
    private long _lastNumber;

    public static async Task<TestMac> ConnectAsync(int port, bool moveDatagrams = true)
    {
        var mac = new TestMac();
        var (code, _) = PairingService.StartCode();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        mac._frames = new FrameStream(client.GetStream());
        mac._engine = new IPEndPoint(IPAddress.Loopback, port);
        var hello = new Hello
        {
            ComputerId = Id, Name = "Mac", Platform = ComputerPlatform.MacOS, PublicKey = Convert.ToBase64String(mac._key.ExportSubjectPublicKeyInfo()),
            Port = ((IPEndPoint)mac._udp.Client.LocalEndPoint!).Port, MoveDatagrams = moveDatagrams,
        };
        await GlideHandshake.CallAsync(mac._frames, hello, "127.0.0.1", code, null, CancellationToken.None,
            data => mac._key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        mac._send = new AesGcm(mac._frames.DatagramSendKey!, 16);
        mac._receive = new AesGcm(mac._frames.DatagramReceiveKey!, 16);
        return mac;
    }

    public Task WriteAsync(GlideMessage message) => _frames.WriteAsync(message.Encode(), CancellationToken.None);

    public void SendDatagram(MoveTotal total) => SendRaw(MoveDatagram.Seal(_send!, Id, total));

    public void SendRaw(byte[] datagram) => _udp.Send(datagram, datagram.Length, _engine);

    /// <summary>The next message of the engine on the connection (pings and pongs skipped) – null: none within <paramref name="within"/>.</summary>
    public async Task<GlideMessage?> NextOrNoneAsync(TimeSpan within)
    {
        using var timeout = new CancellationTokenSource(within);
        try
        {
            while (true)
            {
                var message = GlideMessage.Decode(await _frames.ReadAsync(timeout.Token));
                if (message is { Kind: not (MessageKind.Ping or MessageKind.Pong) } real)
                {
                    return real;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>A port nobody listens on (TCP; the UDP port of the same number is free as well, as a rule).</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the engine did not get there");
            await Task.Delay(10);
        }
    }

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
