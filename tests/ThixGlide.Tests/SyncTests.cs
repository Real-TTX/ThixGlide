using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>
/// The sync with MatCloud's general sync against <see cref="FakeCloud"/>: two computers of one account (two data folders, two keys) that see the
/// same arrangement and the same pairings – a pairing made on one is trusted on the other without asking again – while the private keys and
/// what a computer trusts without the cloud stay on it; each computer keeps the facts of its own record.
/// </summary>
public sealed class SyncTests : IDisposable
{
    private const string Server = "https://cloud.example.test";

    private readonly TestData _data = new();
    private readonly FakeCloud _cloud = new();
    private readonly Device _anna;
    private readonly Device _laptop;

    public SyncTests()
    {
        CloudClient.HandlerForTests = () => _cloud;
        _anna = new Device(Path.Combine(_data.Folder, "anna-pc"), "ANNA-PC", "192.168.178.20");
        _laptop = new Device(Path.Combine(_data.Folder, "laptop"), "LAPTOP", "192.168.178.42");
    }

    public void Dispose()
    {
        AppInfo.Pin(null);
        _data.Dispose();
    }

    [Fact]
    public async Task Two_computers_of_one_account_see_each_other_and_the_same_arrangement()
    {
        _anna.Use();
        var annaId = ComputerService.Self().Id;
        var annaKey = DeviceIdentity.Fingerprint;
        await _anna.ConnectAsync();
        await _anna.SyncAsync();

        await _laptop.ConnectAsync();
        var laptopId = ComputerService.Self().Id;
        var laptopKey = DeviceIdentity.Fingerprint;
        await _laptop.SyncAsync();
        Assert.NotEqual(annaKey, laptopKey);

        // the laptop knows ANNA-PC with its addresses and key – and put itself next to it
        var anna = ComputerService.Get(annaId)!;
        Assert.Equal(("ANNA-PC", annaKey), (anna.Name, anna.Fingerprint));
        Assert.Contains("192.168.178.20", anna.Addresses);
        await _anna.SyncAsync();
        var laptop = ComputerService.Get(laptopId)!;
        Assert.Equal(("LAPTOP", laptopKey), (laptop.Name, laptop.Fingerprint));
        Assert.NotEqual((anna.Column, anna.Row), (laptop.Column, laptop.Row));

        // arranged on ANNA-PC (the laptop to the right), seen on the laptop
        ComputerService.Move(laptopId, 1, 0);
        ComputerService.Update(laptopId, ComputerService.ToInput(ComputerService.Get(laptopId)!) with { SwapControlAndCommand = true, Description = "Rechts" });
        await _anna.SyncAsync();
        await _laptop.SyncAsync();
        var seen = ComputerService.Get(laptopId)!;
        Assert.Equal((1, 0, true, "Rechts"), (seen.Column, seen.Row, seen.SwapControlAndCommand, seen.Description));
        Assert.Equal(ScreenEdge.Right, Arrangement.EdgeBetween(ComputerService.Get(annaId)!, seen));

        // the laptop keeps the facts of its own record: an old name from the cloud does not win
        Assert.Equal(("LAPTOP", laptopKey), (seen.Name, seen.Fingerprint));
        Assert.DoesNotContain(_cloud.Items.Values, item => item.Data?.Contains("PRIVATE", StringComparison.OrdinalIgnoreCase) == true);
    }

    [Fact]
    public async Task Two_computers_swapped_on_a_third_one_stand_there_on_every_computer()
    {
        _anna.Use();
        await _anna.ConnectAsync();
        var mac = ComputerService.Create(new ComputerInput { Addresses = "192.168.178.50", Name = "MacBook Air" });
        Assert.Equal((1, 0), (mac.Column, mac.Row));
        await _anna.SyncAsync();
        await _laptop.ConnectAsync();
        var laptopId = ComputerService.Self().Id;
        await _laptop.SyncAsync();
        await _anna.SyncAsync();
        var before = ComputerService.Get(laptopId)!;
        Assert.NotEqual((1, 0), (before.Column, before.Row));

        // the laptop takes the place of the Mac: the Mac arrives there first, on the laptop's old place, and the laptop must not step aside for it
        ComputerService.Move(laptopId, 1, 0);
        await _anna.SyncAsync();
        await _laptop.SyncAsync();
        var (laptop, moved) = (ComputerService.Get(laptopId)!, ComputerService.Get(mac.Id)!);
        Assert.Equal(((1, 0), (before.Column, before.Row)), ((laptop.Column, laptop.Row), (moved.Column, moved.Row)));
    }

    [Fact]
    public async Task A_pairing_made_on_one_computer_is_trusted_on_every_computer_of_the_account()
    {
        _anna.Use();
        await _anna.ConnectAsync();
        var mac = new PeerInfo(Guid.NewGuid(), "MacBook Air", ComputerPlatform.MacOS, "QUJDRA==", DeviceIdentity.FingerprintOf("QUJDRA=="), 24860, "192.168.178.50");
        var pairing = PairingService.Trust(mac, PairingMethod.Request);
        Assert.True(PairingService.IsTrusted(mac.Fingerprint));
        await _anna.SyncAsync();

        await _laptop.ConnectAsync();
        await _laptop.SyncAsync();
        var seen = Assert.Single(PairingService.List());
        Assert.Equal((pairing.Id, PairingMethod.Request, "ANNA-PC"), (seen.Id, seen.Method, seen.ApprovedOn));
        Assert.Equal("MacBook Air", ComputerService.Get(mac.ComputerId)!.Name);

        // the pairing joins ANNA-PC and the Mac – the laptop itself is not paired with the Mac by it
        Assert.False(PairingService.IsTrusted(mac.Fingerprint));

        // removed on the laptop, gone on ANNA-PC (and its trust without the cloud with it)
        PairingService.Delete(pairing.Id);
        await _laptop.SyncAsync();
        await _anna.SyncAsync();
        Assert.Empty(PairingService.List());
        Assert.False(PairingService.IsTrusted(mac.Fingerprint));
    }

    [Fact]
    public async Task The_items_in_the_cloud_are_the_records_as_json_in_their_collections_and_never_a_private_key()
    {
        _anna.Use();
        await _anna.ConnectAsync();
        await _anna.SyncAsync();
        var item = _cloud.Items[("computers", SettingsService.ComputerId.ToString("D"))];
        Assert.Contains("\"publicKey\"", item.Data);
        Assert.Contains("\"fingerprint\"", item.Data);
        Assert.DoesNotContain("ProtectedSecrets", item.Data);
        Assert.All(_cloud.Items.Keys, key => Assert.Contains(key.Collection, new[] { "computers", "pairings" }));

        // a computer deleted here leaves a tombstone in the cloud
        var other = ComputerService.Create(new ComputerInput { Addresses = "10.0.0.3", Name = "Alt" });
        await _anna.SyncAsync();
        ComputerService.Delete(other.Id);
        await _anna.SyncAsync();
        Assert.True(_cloud.Items[("computers", other.Id.ToString("D"))].IsDeleted);
    }

    private sealed class Device(string folder, string name, string address)
    {
        public void Use()
        {
            SyncService.Stop();
            GlideStore.Close();
            AppPaths.UseDirectoryForTests(folder);
            Directory.CreateDirectory(folder);
            SettingsStore.Reset();
            AppInfo.Pin("1.0.0", "release", 1, name);
            ComputerService.UseLocalAddressesForTests(() => [address, name]);
        }

        public async Task ConnectAsync()
        {
            Use();
            ComputerService.EnsureOwnRecord();
            await SyncService.ConnectAsync(Server, FakeCloud.UserName, FakeCloud.Password, name);
            SyncService.Stop(); // the tests sync step by step
        }

        public async Task SyncAsync()
        {
            Use();
            await SyncService.SyncOnceAsync();
        }
    }
}
