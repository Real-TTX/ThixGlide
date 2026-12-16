using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Platform.Windows;

namespace ThixGlide.Core.Business;

public enum SecureInputState
{
    /// <summary>Not on this system (macOS has no secure desktop of this kind).</summary>
    NotSupported,
    NotInstalled,
    Stopped,
    Running,

    /// <summary>Installed and running, but it speaks another protocol than this ThixGlide: "Aktualisieren".</summary>
    Outdated,
}

/// <summary>The state of the sign-in service in words for Einstellungen › Teilen.</summary>
public sealed record SecureInputStatus(SecureInputState State, string Message)
{
    public bool IsInstalled => State is SecureInputState.Stopped or SecureInputState.Running or SecureInputState.Outdated;

    public bool CanInstall => State == SecureInputState.NotInstalled;

    public bool CanUpdate => State is SecureInputState.Stopped or SecureInputState.Outdated;
}

/// <summary>
/// Windows: the <b>sign-in service</b> ("ThixGlide Anmeldedienst", LocalSystem, "ThixGlide.exe --secure-input-service" in
/// %ProgramFiles%\ThixGlide\Anmeldedienst). Windows lets no program of the user type into the secure desktop – the lock screen once it asks for
/// the password, the sign-in screen, UAC, Ctrl+Alt+Del: SendInput is refused there, so a mouse that glided to a locked computer stopped at the
/// first click. The service is the way of Mouse without Borders and VNC: the app sends what it would type over the pipe
/// <see cref="PipeName"/>; the service starts a helper in the app's Windows session as SYSTEM on "winsta0\winlogon"
/// (<see cref="SecureInputHost"/>, <see cref="SecureInputHelper"/>), which types it there – <b>only while that session is locked</b> and the input
/// desktop is Winlogon (never into a UAC prompt of an unlocked session: no program of the user gains rights through it). Installed once with UAC
/// (<see cref="ElevationService"/>): the job checks that the folders are writable by administrators only and copies its own program file.
/// </summary>
public static class SecureInputService
{
    public const string ServiceName = "ThixGlide.SecureInput";

    public const string PipeName = "ThixGlide.SecureInput";

    public const string ServiceArgument = "--secure-input-service";

    public const string HelperArgument = "--secure-input-helper";

    public const string DisplayName = "ThixGlide Anmeldedienst";

    public const string Description =
        "Maus und Tastatur eines anderen Computers (ThixGlide) auch auf dem Sperr- und Anmeldebildschirm – nur solange die Sitzung gesperrt ist.";

    private static readonly TimeSpan ScTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(20);
    private static int _neededReported;

    /// <summary>
    /// Once per run: a mouse of another computer is here, the secure desktop is in front and the service is missing – the app says how to set it up.
    /// </summary>
    public static event EventHandler? Needed;

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>%ProgramFiles%\ThixGlide\Anmeldedienst – writable by administrators only.</summary>
    public static string ServiceFolder => Path.Combine(ProgramFilesFolder, "ThixGlide", "Anmeldedienst");

    public static string ServiceExecutable => Path.Combine(ServiceFolder, "ThixGlide.exe");

    /// <summary>The service's own data (its log), next to its program: never in the user's folder.</summary>
    public static string ServiceDataFolder => Path.Combine(ServiceFolder, "data");

    internal static IReadOnlyList<string> GuardedFolders => [ServiceFolder, Path.GetDirectoryName(ServiceFolder)!, ProgramFilesFolder];

    /// <summary>Tests: the status instead of asking Windows.</summary>
    internal static Func<SecureInputStatus>? StatusForTests { get; set; }

    private static string ProgramFilesFolder => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    /// <summary>The state of the service (up to half a second when it runs: it is asked for its protocol – not on the UI thread).</summary>
    public static SecureInputStatus GetStatus()
    {
        if (StatusForTests is { } status)
        {
            return status();
        }

        if (!OperatingSystem.IsWindows())
        {
            return new SecureInputStatus(SecureInputState.NotSupported, T("Auf diesem System braucht ThixGlide keinen Anmeldedienst.", "On this system ThixGlide needs no sign-in service."));
        }

        var (state, _) = SecureDesktopNative.QueryService(ServiceName);
        return Describe(state, state == 4 ? SecureInputClient.ProbeVersion() : null);
    }

    /// <summary>
    /// The words for the settings (pure): <paramref name="serviceState"/> as the SCM says it (0 not installed, 1 stopped, 4 running, -1 unknown …),
    /// <paramref name="protocol"/> the version the running service greeted with (null: it did not answer).
    /// </summary>
    internal static SecureInputStatus Describe(int serviceState, int? protocol) => serviceState switch
    {
        0 => new SecureInputStatus(SecureInputState.NotInstalled,
            T("Nicht eingerichtet: ist dieser Computer gesperrt, endet die Maus eines anderen Computers an der Kennwort-Eingabe.",
                "Not set up: when this computer is locked, the mouse of another computer stops at the password field.")),
        4 when protocol is { } version && version != SecureInputProtocol.Version =>
            new SecureInputStatus(SecureInputState.Outdated, F("Der Anmeldedienst spricht eine andere Version ({0}) – bitte aktualisieren.",
                "The sign-in service speaks another version ({0}) – please update it.", version)),
        4 => new SecureInputStatus(SecureInputState.Running,
            T("Eingerichtet: auf dem Sperr- und Anmeldebildschirm dieses Computers gehen Maus und Tastatur eines anderen Computers.",
                "Set up: the mouse and keyboard of another computer work on the lock and sign-in screen of this computer.")),
        -1 => new SecureInputStatus(SecureInputState.Stopped, T("Der Zustand des Anmeldedienstes ist unbekannt.", "The state of the sign-in service is unknown.")),
        _ => new SecureInputStatus(SecureInputState.Stopped, T("Der Anmeldedienst ist eingerichtet, läuft aber nicht – „Aktualisieren“ startet ihn.",
            "The sign-in service is set up but not running – “Update” starts it.")),
    };

    /// <summary>Installs (or replaces and starts) the service – one UAC prompt.</summary>
    public static Task<ElevatedResult> InstallAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureConfigurationEditable();
        return ElevationService.RunAsync(new ElevatedJob(ElevatedJobKind.InstallSecureInput), executablePath, cancellationToken);
    }

    /// <summary>Removes the service and its folder – one UAC prompt.</summary>
    public static Task<ElevatedResult> RemoveAsync(string executablePath, CancellationToken cancellationToken = default) =>
        ElevationService.RunAsync(new ElevatedJob(ElevatedJobKind.RemoveSecureInput), executablePath, cancellationToken);

    /// <summary>The input layer found the secure desktop in front and no service to type there (once per run, see <see cref="Needed"/>).</summary>
    internal static void ReportNeeded()
    {
        if (Interlocked.Exchange(ref _neededReported, 1) == 0)
        {
            Log.Warning("The secure desktop (lock screen with the password, sign-in, UAC) is in front and the sign-in service is not there: " +
                        "Windows refuses what ThixGlide types");
            Needed?.Invoke(null, EventArgs.Empty);
        }
    }

    // ---- The elevated side ----------------------------------------------------------------------------------------------------------------

    /// <summary>The elevated side of a job (after <see cref="ElevationService.RunHost"/> checked it). Nothing of the job but its kind is used.</summary>
    internal static ElevatedResult RunElevated(ElevatedJob job)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ElevatedResult(false, T("Auf diesem System braucht ThixGlide keinen Anmeldedienst.", "On this system ThixGlide needs no sign-in service."));
        }

        try
        {
            return job.Kind switch
            {
                ElevatedJobKind.InstallSecureInput => Install(),
                ElevatedJobKind.RemoveSecureInput => Remove(),
                _ => new ElevatedResult(false, T("Diesen Auftrag gibt es nicht.", "This job does not exist.")),
            };
        }
        catch (OperationCanceledException exception)
        {
            Log.Error($"The sign-in service job {job.Kind} timed out", exception);
            return new ElevatedResult(false, T("sc.exe antwortete nicht rechtzeitig – bitte später noch einmal versuchen.", "sc.exe did not answer in time – please try again later."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or BusinessException
                                              or System.ComponentModel.Win32Exception)
        {
            Log.Error($"The sign-in service job {job.Kind} failed", exception);
            return new ElevatedResult(false, exception.Message);
        }
    }

    /// <summary>The sc.exe arguments that create the service (sc wants "option=" and the value as two arguments).</summary>
    internal static IReadOnlyList<string> CreateArguments(string executable) => ["create", .. ServiceOptions(executable)];

    internal static IReadOnlyList<string> ConfigArguments(string executable) => ["config", .. ServiceOptions(executable)];

    /// <summary>Description, restart after a failure (5 s, 30 s, 2 min), an unrestricted service SID.</summary>
    internal static IReadOnlyList<IReadOnlyList<string>> SettingArguments() =>
    [
        ["description", ServiceName, Description],
        ["failure", ServiceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/120000"],
        ["failureflag", ServiceName, "1"],
        ["sidtype", ServiceName, "unrestricted"],
    ];

    /// <summary>The single file's native libraries are extracted into the admin-only folder, never C:\Windows\Temp (the helper inherits it).</summary>
    internal static IReadOnlyList<string> ServiceEnvironment() => [$"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Path.Combine(ServiceFolder, ".net")}"];

    private static IReadOnlyList<string> ServiceOptions(string executable) =>
    [
        ServiceName, "binPath=", $"\"{executable}\" {ServiceArgument}", "start=", "auto", "obj=", "LocalSystem", "DisplayName=", DisplayName, "type=", "own",
    ];

    [SupportedOSPlatform("windows")]
    private static ElevatedResult Install()
    {
        Directory.CreateDirectory(ServiceFolder);
        foreach (var folder in GuardedFolders)
        {
            if (!IsWritableOnlyByAdministrators(folder))
            {
                return new ElevatedResult(false, F("Der Ordner {0} ist nicht nur für Administratoren beschreibbar – der Anmeldedienst wird dort nicht eingerichtet.",
                    "The folder {0} can be written by more than administrators – the sign-in service is not set up there.", folder));
            }
        }

        var exists = SecureDesktopNative.QueryService(ServiceName).State != 0;
        if (exists)
        {
            StopService();
        }

        CopyOwnProgram(ServiceExecutable);
        var created = Sc(exists ? ConfigArguments(ServiceExecutable) : CreateArguments(ServiceExecutable));
        if (created.ExitCode == 1073)
        {
            created = Sc(ConfigArguments(ServiceExecutable));
        }

        EnsureSucceeded(created, T("einrichten", "set up"));
        foreach (var setting in SettingArguments())
        {
            var result = Sc(setting);
            if (result.ExitCode != 0)
            {
                Log.Warning($"sc {setting[0]} answered {result.ExitCode}: {result.Output.Trim()}");
            }
        }

        using (var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{ServiceName}", writable: true)
                         ?? throw new IOException($"The service {ServiceName} has no registry key."))
        {
            key.SetValue("Environment", ServiceEnvironment().ToArray(), RegistryValueKind.MultiString);
        }

        var started = Sc(["start", ServiceName]);
        if (started.ExitCode is not (0 or 1056))
        {
            EnsureSucceeded(started, T("starten", "started"));
        }

        return new ElevatedResult(true, T("Der Anmeldedienst ist eingerichtet und läuft.", "The sign-in service is set up and running."));
    }

    [SupportedOSPlatform("windows")]
    private static ElevatedResult Remove()
    {
        if (SecureDesktopNative.QueryService(ServiceName).State != 0)
        {
            StopService();
            var deleted = Sc(["delete", ServiceName]);
            if (deleted.ExitCode is not (0 or 1060 or 1072))
            {
                EnsureSucceeded(deleted, T("entfernen", "removed"));
            }
        }

        if (Directory.Exists(ServiceFolder))
        {
            Retry(() => Directory.Delete(ServiceFolder, recursive: true), $"{ServiceFolder} is still in use");
        }

        var parent = Path.GetDirectoryName(ServiceFolder)!;
        if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent);
        }

        return new ElevatedResult(true, T("Der Anmeldedienst ist entfernt.", "The sign-in service is removed."));
    }

    [SupportedOSPlatform("windows")]
    private static void StopService()
    {
        var stopped = Sc(["stop", ServiceName]);
        if (stopped.ExitCode is not (0 or 1062 or 1060))
        {
            Log.Warning($"sc stop answered {stopped.ExitCode}: {stopped.Output.Trim()}");
        }

        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < StopTimeout)
        {
            if (SecureDesktopNative.QueryService(ServiceName).State is 0 or 1)
            {
                return;
            }

            Thread.Sleep(250);
        }

        throw new BusinessException(T("Der Anmeldedienst hält nicht an – bitte später noch einmal versuchen.", "The sign-in service does not stop – please try again later."));
    }

    /// <summary>Copies the program of THIS (elevated) process – the image UAC showed, never a path from the job.</summary>
    private static void CopyOwnProgram(string target)
    {
        var own = Environment.ProcessPath ?? throw new InvalidOperationException("The program path of this process is unknown.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + ".new";
        using (var source = new FileStream(own, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var copy = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(copy);
        }

        Retry(() => File.Move(temporary, target, overwrite: true), $"{target} is still in use");
    }

    private static ProcessResult Sc(IReadOnlyList<string> arguments)
    {
        var result = ProcessRunner.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments, ScTimeout);
        Log.Info($"sc {string.Join(' ', arguments.Take(2))}: {result.ExitCode}");
        return result;
    }

    private static void EnsureSucceeded(ProcessResult result, string what)
    {
        if (result.ExitCode != 0)
        {
            throw new BusinessException(F("Der Anmeldedienst ließ sich nicht {0} (sc.exe: {1} {2}).", "The sign-in service could not be {0} (sc.exe: {1} {2}).",
                what, result.ExitCode, result.Output.Trim()));
        }
    }

    /// <summary>
    /// No allow entry grants a right to write, delete or change the folder to anyone but Administrators, SYSTEM, TrustedInstaller and CREATOR
    /// OWNER – a SYSTEM service never runs from a folder a user can write.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool IsWritableOnlyByAdministrators(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        var adminLike = new[]
        {
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // TrustedInstaller
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null),
        };
        const FileSystemRights genericAll = (FileSystemRights)0x10000000;
        const FileSystemRights genericWrite = (FileSystemRights)0x40000000;
        const FileSystemRights writeRights = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions
                                             | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles
                                             | genericAll | genericWrite;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writeRights) != 0
                                                                 && !adminLike.Contains((SecurityIdentifier)rule.IdentityReference))
            {
                return false;
            }
        }

        return true;
    }

    private static void Retry(Action action, string what)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 20)
            {
                if (attempt == 1)
                {
                    Log.Info($"{what}: waiting ({exception.Message})");
                }

                Thread.Sleep(500);
            }
        }
    }
}
