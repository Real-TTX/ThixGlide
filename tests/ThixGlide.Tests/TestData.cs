using MatCloud.Contract;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Network;
using ThixGlide.Core.Platform;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ThixGlide.Tests;

/// <summary>
/// Every test gets its own data folder (its own computer: settings, key, store), a token store in memory, no machine policies, the addresses of
/// "this computer" from the test and an input layer that records instead of typing (<see cref="NullInput"/>). Nothing a test does touches the
/// real settings, the Keychain, the registry, a browser, the mouse or the keyboard; the engine is stopped at the end.
/// </summary>
internal sealed class TestData : IDisposable
{
    public TestData()
    {
        Folder = Path.Combine(Path.GetTempPath(), "thixglide-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        GlideEngine.Stop();
        GlideStore.Close();
        AppPaths.UseDirectoryForTests(Folder);
        SettingsStore.Reset();
        TokenStore.UseMemoryForTests(true);
        DeviceIdentity.Reset();
        CloudHandoff.Folder = Path.Combine(Folder, "handoff"); // never the sign-in a real ThixLauncher left
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        CloudClient.HandlerForTests = null;
        Ui.OpenExternalForTests = _ => { }; // never a real browser or folder
        FileSystemActions.ForTests = (_, _) => { };
        SyncService.ResetForTests();
        PairingService.ResetForTests();
        DiscoveryService.ClearForTests();
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        ComputerService.UseLocalAddressesForTests(() => ["192.168.178.20", "ANNA-PC"]);
        DropFolder.ForTests = (_, _) => Path.Combine(Folder, "Desktop"); // never the real screen, desktop or Downloads
        TransferService.DefaultFolderForTests = Path.Combine(Folder, "Downloads");
        TransferService.Seed([]);
        GlideEngine.Drag = null;
        InputPlatforms.UseForTests(() => Input);
        SecureInputService.StatusForTests = () => SecureInputService.Describe(0, null); // never the real service control manager
        AppInfo.Pin("1.0.0", "release", 1, "ANNA-PC");
    }

    public string Folder { get; }

    /// <summary>The input layer the engine gets: it records what it would type.</summary>
    public NullInput Input { get; } = new();

    public void Dispose()
    {
        GlideEngine.Stop();
        GlideEngine.SetPaused(false);
        SyncService.Stop();
        ProcessRunner.ForTests = null;
        GlideStore.Close();
        CloudClient.HandlerForTests = null;
        Ui.OpenExternalForTests = null;
        FileSystemActions.ForTests = null;
        AccessPolicy.UsePolicyReaderForTests(null);
        ComputerService.UseLocalAddressesForTests(null);
        InputPlatforms.UseForTests(null);
        SecureInputService.StatusForTests = null;
        ElevationService.ForTests = null;
        DropFolder.ForTests = null;
        TransferService.DefaultFolderForTests = null;
        TransferService.Seed([]);
        GlideEngine.Drag = null;
        PairingService.ResetForTests();
        DiscoveryService.ClearForTests();
        TokenStore.UseMemoryForTests(false);
        DeviceIdentity.Reset();
        CloudHandoff.Folder = CloudHandoff.DefaultFolder();
        SettingsStore.Reset();
        AppPaths.UseDirectoryForTests(null);
        AppClock.Pin(null);
        AppInfo.Pin(null);
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // a file still open by a failed test: the temp folder cleans itself
        }
    }
}
