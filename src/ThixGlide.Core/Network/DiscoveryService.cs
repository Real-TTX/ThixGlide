using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Network;

/// <summary>A computer that announced itself in the local network.</summary>
public sealed record DiscoveredComputer(Guid ComputerId, string Name, ComputerPlatform Platform, string Address, int Port, string Fingerprint, DateTimeOffset LastSeen);

/// <summary>The announcement (UDP broadcast, JSON): who this computer is and where it listens. No secret – the handshake proves the key.</summary>
public sealed record Announcement
{
    public string App { get; init; } = "ThixGlide";

    public int Version { get; init; } = GlideProtocol.Version;

    public Guid ComputerId { get; init; }

    public string Name { get; init; } = "";

    public ComputerPlatform Platform { get; init; }

    public int Port { get; init; }

    public string Fingerprint { get; init; } = "";
}

/// <summary>
/// Finding computers in the local network: every 5 s a broadcast on the UDP port next to the TCP port, and a list of those that answered in the
/// last 20 s (with the address they came from). The list only offers – pairing still needs a request or a code.
/// </summary>
public static class DiscoveryService
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, DiscoveredComputer> Found = [];
    private static UdpClient? _socket;
    private static CancellationTokenSource? _stop;

    public static event EventHandler? Changed;

    /// <summary>The computers seen in the last 20 s (not this one), by name.</summary>
    public static IReadOnlyList<DiscoveredComputer> Computers
    {
        get
        {
            lock (Gate)
            {
                var limit = AppClock.UtcNow - Lifetime;
                return Found.Values.Where(found => found.LastSeen >= limit).OrderBy(found => found.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }
    }

    public static DiscoveredComputer? Find(Guid computerId)
    {
        lock (Gate)
        {
            return Found.TryGetValue(computerId, out var found) && found.LastSeen >= AppClock.UtcNow - Lifetime ? found : null;
        }
    }

    public static void Start(int tcpPort)
    {
        Stop();
        UdpClient socket;
        try
        {
            socket = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, tcpPort + 1));
            _socket = socket;
        }
        catch (SocketException exception)
        {
            Log.Warning($"Discovery: UDP port {tcpPort + 1} is not free ({exception.Message})");
            return;
        }

        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        BackgroundWork.Run(() => ReceiveAsync(socket, token), token);
        BackgroundWork.Run(() => AnnounceAsync(socket, tcpPort, token), token);
    }

    public static void Stop()
    {
        _stop?.Cancel();
        _stop = null;
        _socket?.Dispose();
        _socket = null;
        lock (Gate)
        {
            Found.Clear();
        }
    }

    /// <summary>An announcement as it arrived (tests, the receive loop).</summary>
    internal static void Take(byte[] bytes, string address)
    {
        Announcement? announcement;
        try
        {
            announcement = JsonSerializer.Deserialize<Announcement>(bytes, GlideProtocol.Json);
        }
        catch (JsonException)
        {
            return;
        }

        if (announcement is null || announcement.App != "ThixGlide" || announcement.ComputerId == Guid.Empty || announcement.ComputerId == SettingsService.ComputerId)
        {
            return;
        }

        var found = new DiscoveredComputer(announcement.ComputerId, announcement.Name.Trim(), announcement.Platform, address,
            announcement.Port is > 0 and < 65536 ? announcement.Port : GlideProtocol.DefaultPort, announcement.Fingerprint, AppClock.UtcNow);
        bool isNew;
        lock (Gate)
        {
            isNew = !Found.TryGetValue(found.ComputerId, out var known) || known with { LastSeen = found.LastSeen } != found;
            Found[found.ComputerId] = found;
        }

        if (isNew)
        {
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    internal static void ClearForTests()
    {
        lock (Gate)
        {
            Found.Clear();
        }
    }

    private static async Task ReceiveAsync(UdpClient socket, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveAsync(token);
                Take(result.Buffer, result.RemoteEndPoint.Address.ToString());
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(1000, CancellationToken.None);
            }
        }
    }

    private static async Task AnnounceAsync(UdpClient socket, int tcpPort, CancellationToken token)
    {
        var target = new IPEndPoint(IPAddress.Broadcast, tcpPort + 1);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var announcement = new Announcement
                {
                    ComputerId = SettingsService.ComputerId,
                    Name = SettingsService.ComputerName,
                    Platform = ComputerService.CurrentPlatform,
                    Port = tcpPort,
                    Fingerprint = DeviceIdentity.Fingerprint,
                };
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(announcement, GlideProtocol.Json), target, token);
                var before = Computers.Count;
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                if (Computers.Count != before)
                {
                    Changed?.Invoke(null, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
    }
}
