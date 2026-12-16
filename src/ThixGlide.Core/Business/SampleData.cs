using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Core.Business;

/// <summary>
/// Sample data for the snapshots, the self test and the tests: this computer "ANNA-PC" in the middle, the "MacBook Air" to its right (paired by a
/// request, connected), the "Surface" to its left (paired by code), "Wohnzimmer-PC" above (added by its address, not paired yet), a computer
/// that announced itself in the network, a waiting request – without any network. Everything lives in the data folder of the run.
/// </summary>
public static class SampleData
{
    public static readonly Guid MacBookId = Guid.Parse("8f7d1a52-55c1-4a1e-9b8e-2b4d1f0c9a11");
    public static readonly Guid SurfaceId = Guid.Parse("3c2b7e14-91aa-4f3d-8d55-0e6a7c9b4d22");
    public static readonly Guid LivingRoomId = Guid.Parse("b1e4c9d3-7a62-4c08-a5f1-6d2e8b3f7c33");
    public static readonly Guid FoundId = Guid.Parse("e5a3f2b1-0c9d-4e87-b6a4-1f3c5d7e9b44");

    // public keys of the pictures (valid P-256 keys, never used to connect)
    private const string MacBookKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqEf0/zfT/Mp/zSODhduE4bGHuT06xqx56iQXGxPdlmSkQZwBMNe3ZXmbipVvIBp33QPpRQks/6qgxTr9KptlBg==";
    private const string SurfaceKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEAlrLcJpWTrjTo9Q9shFT4dFxhWOiWUt8OfJmgnoOnV8dZSFOLD5R5MwKdHoT1C9k35AoOSqmA4EU9A4p8uwFkw==";

    private const string OfficeKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEo4zSNqN2AHLB2bQJD4ON5J56VMLsUF0tcZWqYxqTaVOX/6FyCckHcUEI7xafr9xfxO14CQZNa8yPPRYCJRTxjg==";

    /// <summary>
    /// The queue of transfers: three files from the MacBook arriving on the desktop (running), a report from the Surface in a folder, photos
    /// sent to the MacBook, an image of the clipboard, one that failed.
    /// </summary>
    public static IReadOnlyList<TransferInfo> Transfers()
    {
        var now = AppClock.UtcNow;
        var desktop = Platform.DropFolder.Desktop;
        var projects = Path.Combine(Path.GetDirectoryName(desktop) ?? desktop, "Projekte");
        return
        [
            new(Guid.Parse("a1000000-0000-4000-8000-000000000001"), TransferDirection.Download, TransferKind.Drop, MacBookId, "MacBook Air", "Präsentation.key", 3,
                186_400_000, 83_900_000, TransferState.Running, desktop, null, now.AddSeconds(-9), null, [Path.Combine(desktop, "Präsentation.key")]),
            new(Guid.Parse("a1000000-0000-4000-8000-000000000002"), TransferDirection.Download, TransferKind.Drop, SurfaceId, "Surface", "Angebot Müller.pdf", 1,
                2_480_000, 2_480_000, TransferState.Done, projects, null, now.AddMinutes(-12), now.AddMinutes(-12), [Path.Combine(projects, "Angebot Müller.pdf")]),
            new(Guid.Parse("a1000000-0000-4000-8000-000000000003"), TransferDirection.Upload, TransferKind.Drop, MacBookId, "MacBook Air", "Urlaub 2026", 48,
                412_000_000, 412_000_000, TransferState.Done, null, null, now.AddMinutes(-31), now.AddMinutes(-30), [@"C:\Users\Anna\Pictures\Urlaub 2026"]),
            new(Guid.Parse("a1000000-0000-4000-8000-000000000004"), TransferDirection.Download, TransferKind.ClipboardImage, MacBookId, "MacBook Air", "Zwischenablage.png", 1,
                1_260_000, 1_260_000, TransferState.Done, null, null, now.AddMinutes(-44), now.AddMinutes(-44), []),
            new(Guid.Parse("a1000000-0000-4000-8000-000000000005"), TransferDirection.Download, TransferKind.Drop, SurfaceId, "Surface", "Messung.csv", 1,
                96_000, 12_000, TransferState.Failed, desktop, T("„Surface“ antwortet nicht mehr.", "“Surface” is not answering anymore."), now.AddHours(-2), now.AddHours(-2), []),
        ];
    }

    /// <summary>Creates the computers and pairings (once per data folder) and the queue of transfers.</summary>
    public static void Create()
    {
        var self = ComputerService.EnsureOwnRecord();
        TransferService.Seed(Transfers());
        if (ComputerService.Others().Count > 0)
        {
            return;
        }

        var now = AppClock.Stamp();
        var macBook = new Computer
        {
            Id = MacBookId,
            Name = "MacBook Air",
            Description = "Am Schreibtisch rechts",
            Platform = ComputerPlatform.MacOS,
            Addresses = ["192.168.178.42", "MacBook-Air.local"],
            PublicKey = MacBookKey,
            Fingerprint = DeviceIdentity.FingerprintOf(MacBookKey),
            Column = self.Column + 1,
            Row = self.Row,
            SwapControlAndCommand = true,
            CreateDate = now,
            UpdateDate = now,
        };
        var surface = new Computer
        {
            Id = SurfaceId,
            Name = "Surface",
            Platform = ComputerPlatform.Windows,
            Addresses = ["192.168.178.57"],
            PublicKey = SurfaceKey,
            Fingerprint = DeviceIdentity.FingerprintOf(SurfaceKey),
            Column = self.Column - 1,
            Row = self.Row,
            ShareClipboard = false,
            CreateDate = now,
            UpdateDate = now,
        };
        var livingRoom = new Computer
        {
            Id = LivingRoomId,
            Name = "Wohnzimmer-PC",
            Platform = ComputerPlatform.Unknown,
            Addresses = ["192.168.178.30"],
            Column = self.Column,
            Row = self.Row - 1,
            IsEnabled = false,
            CreateDate = now,
            UpdateDate = now,
        };
        foreach (var computer in new[] { macBook, surface, livingRoom })
        {
            GlideStore.Save(computer);
        }

        var own = DeviceIdentity.Fingerprint;
        foreach (var (peer, method) in new[] { (macBook, PairingMethod.Request), (surface, PairingMethod.Code) })
        {
            var first = string.CompareOrdinal(own, peer.Fingerprint) < 0;
            GlideStore.Save(new Pairing
            {
                FirstFingerprint = first ? own : peer.Fingerprint,
                SecondFingerprint = first ? peer.Fingerprint : own,
                FirstName = first ? self.Name : peer.Name,
                SecondName = first ? peer.Name : self.Name,
                Method = method,
                ApprovedOn = method == PairingMethod.Request ? self.Name : peer.Name,
                CreateDate = now.AddDays(-3),
                UpdateDate = now.AddDays(-3),
            });
        }

        DataEvents.Raise(EntityKind.Computer);
    }

    /// <summary>A computer in the network of the pictures that is not in the arrangement yet.</summary>
    public static void AnnounceFound() => DiscoveryService.Take(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Announcement
    {
        ComputerId = FoundId,
        Name = "Büro-Laptop",
        Platform = ComputerPlatform.Windows,
        Port = GlideProtocol.DefaultPort,
        Fingerprint = "",
    }, GlideProtocol.Json), "192.168.178.61");

    /// <summary>The status of the pictures: the MacBook and the Surface connected, the mouse on the MacBook.</summary>
    public static GlideStatus Status(GlideMode mode = GlideMode.Sending) => new(true, mode, mode == GlideMode.Local ? null : MacBookId,
        mode == GlideMode.Local ? "" : "MacBook Air",
        [
            new LinkInfo(MacBookId, "MacBook Air", ComputerPlatform.MacOS, "192.168.178.42", AppClock.UtcNow.AddMinutes(-42), true, RoundTrip: 3.2),
            new LinkInfo(SurfaceId, "Surface", ComputerPlatform.Windows, "192.168.178.57", AppClock.UtcNow.AddMinutes(-7), false, RoundTrip: 14.4),
        ], null);

    /// <summary>A request of the pictures, as it waits for an answer.</summary>
    public static PairingRequest Request() => new(Guid.Parse("0d6c2f5e-0000-4000-8000-000000000001"),
        new PeerInfo(FoundId, "Büro-Laptop", ComputerPlatform.Windows, OfficeKey, DeviceIdentity.FingerprintOf(OfficeKey), GlideProtocol.DefaultPort, "192.168.178.61"),
        "482 913", AppClock.UtcNow);
}
