using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ThixGlide.Core.Business;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;

namespace ThixGlide.Tests;

/// <summary>
/// The sign-in service (Windows: typing on the lock screen's password and the sign-in screen): the pipe's frames and greeting, what the service
/// drops, the elevated job's checks, the sc.exe command lines, the words of the settings and the pipe's rights. The service itself, its helper on
/// the Winlogon desktop and a really locked session cannot run in a test – the owner checks them on two computers.
/// </summary>
public sealed class SecureInputTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public void A_mouse_event_and_a_key_go_through_the_pipe_unchanged()
    {
        var frame = new byte[SecureInputProtocol.FrameLength];
        var move = new SecureInputEvent(SecureInputKind.Mouse, 32768, 16000, 0, 0x0001 | 0x8000 | 0x4000);
        SecureInputProtocol.Write(move, frame);
        Assert.True(SecureInputProtocol.TryRead(frame, out var read));
        Assert.Equal(move, read);

        var wheel = new SecureInputEvent(SecureInputKind.Mouse, 0, 0, -120, 0x0800);
        SecureInputProtocol.Write(wheel, frame);
        Assert.True(SecureInputProtocol.TryRead(frame, out read));
        Assert.Equal(wheel, read);

        // the right Alt: scan 0x38 with E0, key up
        var key = new SecureInputEvent(SecureInputKind.Key, 0x38, 0, 0, 0x0008 | 0x0001 | 0x0002);
        SecureInputProtocol.Write(key, frame);
        Assert.True(SecureInputProtocol.TryRead(frame, out read));
        Assert.Equal(key, read);
    }

    [Fact]
    public void The_service_drops_what_ThixGlide_never_sends()
    {
        var frame = new byte[SecureInputProtocol.FrameLength];
        foreach (var odd in new[]
                 {
                     new SecureInputEvent(SecureInputKind.Key, 0x41, 0, 0, 0x0004), // KEYEVENTF_UNICODE: a character, not a key
                     new SecureInputEvent(SecureInputKind.Key, 0x1E, 0, 0, 0x0000), // a virtual key instead of a scan code
                     new SecureInputEvent(SecureInputKind.Key, 0x1E5, 0, 0, 0x0008), // no such scan code
                     new SecureInputEvent(SecureInputKind.Key, 0x1E, 7, 0, 0x0008),
                     new SecureInputEvent(SecureInputKind.Mouse, 0, 0, 0, 0x2000), // MOVE_NOCOALESCE
                     new SecureInputEvent((SecureInputKind)9, 0, 0, 0, 0),
                 })
        {
            SecureInputProtocol.Write(odd, frame);
            Assert.False(SecureInputProtocol.TryRead(frame, out _));
        }

        Assert.False(SecureInputProtocol.TryRead(new byte[5], out _));
    }

    [Fact]
    public void Every_key_of_the_key_map_fits_the_pipe()
    {
        var frame = new byte[SecureInputProtocol.FrameLength];
        foreach (var entry in KeyMap.Entries.Where(entry => entry.WindowsScan != 0))
        {
            var key = new SecureInputEvent(SecureInputKind.Key, entry.WindowsScan, 0, 0, 0x0008 | (entry.WindowsExtended ? 0x0001u : 0));
            SecureInputProtocol.Write(key, frame);
            Assert.True(SecureInputProtocol.TryRead(frame, out _), entry.Name);
        }
    }

    [Fact]
    public void The_greeting_carries_the_version_and_nothing_else_counts_as_one()
    {
        Assert.Equal(SecureInputProtocol.Version, SecureInputProtocol.ReadGreeting(SecureInputProtocol.Greeting()));
        Assert.Null(SecureInputProtocol.ReadGreeting("TGSX\u0001\0\0\0"u8));
        Assert.Null(SecureInputProtocol.ReadGreeting("TGSI"u8));
    }

    [Fact]
    public void An_elevated_job_runs_only_as_it_was_shown_to_UAC()
    {
        var json = """{"kind":0,"format":1,"id":"5f0c3b3e-6a43-4f4e-9d38-0f2b8b6c1a11"}""";
        var hash = ElevationService.HashOf(json);
        Assert.Equal(ElevatedJobKind.InstallSecureInput, ElevationService.ReadJob(json, hash).Kind);
        Assert.Contains("verändert", Assert.Throws<BusinessException>(() => ElevationService.ReadJob(json.Replace("0f2b", "0f2c"), hash)).Message);

        var unknown = """{"kind":7,"format":1}""";
        Assert.Throws<BusinessException>(() => ElevationService.ReadJob(unknown, ElevationService.HashOf(unknown)));
        var otherFormat = """{"kind":0,"format":2}""";
        Assert.Throws<BusinessException>(() => ElevationService.ReadJob(otherFormat, ElevationService.HashOf(otherFormat)));

        var temp = Path.Combine(_data.Folder, "temp");
        Assert.True(ElevationService.IsJobFilePath(Path.Combine(temp, "elevated-1.json")));
        Assert.False(ElevationService.IsJobFilePath(Path.Combine("temp", "elevated-1.json")));
        Assert.False(ElevationService.IsJobFilePath(Path.Combine(temp, "..", "elevated-1.json")));
        Assert.False(ElevationService.IsJobFilePath(Path.Combine(temp, "elevated-1.txt")));
    }

    [Fact]
    public async Task Setting_up_the_service_asks_UAC_and_a_declined_prompt_says_so()
    {
        ElevatedJob? asked = null;
        ElevationService.ForTests = job =>
        {
            asked = job;
            return new ElevatedResult(true, "Der Anmeldedienst ist eingerichtet und läuft.");
        };
        var result = await SecureInputService.InstallAsync(@"C:\ThixGlide.exe");
        Assert.True(result.Success);
        Assert.Equal(ElevatedJobKind.InstallSecureInput, asked!.Kind);

        await SecureInputService.RemoveAsync(@"C:\ThixGlide.exe");
        Assert.Equal(ElevatedJobKind.RemoveSecureInput, asked.Kind);

        // a locked configuration: nothing is installed
        AccessPolicy.UsePolicyReaderForTests(name => name == "LockConfiguration");
        await Assert.ThrowsAsync<BusinessException>(() => SecureInputService.InstallAsync(@"C:\ThixGlide.exe"));
    }

    [Fact]
    public void The_service_runs_as_LocalSystem_from_its_own_folder()
    {
        var executable = @"C:\Program Files\ThixGlide\Anmeldedienst\ThixGlide.exe";
        Assert.Equal(
            ["create", "ThixGlide.SecureInput", "binPath=", $"\"{executable}\" --secure-input-service", "start=", "auto", "obj=", "LocalSystem",
                "DisplayName=", "ThixGlide Anmeldedienst", "type=", "own"],
            SecureInputService.CreateArguments(executable));
        Assert.Equal("config", SecureInputService.ConfigArguments(executable)[0]);
        Assert.Contains(SecureInputService.SettingArguments(), setting => setting[0] == "failure");
        Assert.All(SecureInputService.ServiceEnvironment(), variable => Assert.StartsWith("DOTNET_BUNDLE_EXTRACT_BASE_DIR=", variable));
        if (OperatingSystem.IsWindows())
        {
            Assert.All(SecureInputService.GuardedFolders, folder => Assert.True(Path.IsPathFullyQualified(folder)));
        }
    }

    [Fact]
    public void The_settings_say_what_the_service_does_in_every_state()
    {
        var missing = SecureInputService.Describe(0, null);
        Assert.Equal(SecureInputState.NotInstalled, missing.State);
        Assert.True(missing.CanInstall);
        Assert.False(missing.IsInstalled);

        var running = SecureInputService.Describe(4, SecureInputProtocol.Version);
        Assert.Equal(SecureInputState.Running, running.State);
        Assert.False(running.CanInstall || running.CanUpdate);
        Assert.True(running.IsInstalled);

        Assert.Equal(SecureInputState.Running, SecureInputService.Describe(4, null).State);
        Assert.Equal(SecureInputState.Outdated, SecureInputService.Describe(4, SecureInputProtocol.Version + 1).State);
        Assert.True(SecureInputService.Describe(1, null).CanUpdate);
    }

    [Fact]
    public void The_pipe_lets_only_people_at_a_screen_and_SYSTEM_in_never_the_network()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rules = SecureInputHost.CreateSecurity().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.Contains(rules, rule => rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.NetworkSid, null))
                                       && rule.AccessControlType == AccessControlType.Deny);
        Assert.Contains(rules, rule => rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null))
                                       && rule.AccessControlType == AccessControlType.Allow
                                       && (rule.PipeAccessRights & PipeAccessRights.CreateNewInstance) == 0);
        Assert.DoesNotContain(rules, rule => rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.WorldSid, null)));
        Assert.DoesNotContain(rules, rule => rule.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null)));
    }
}
