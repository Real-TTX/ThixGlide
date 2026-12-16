using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Business;

/// <summary>
/// Reading and changing the settings of this computer. Every change is checked here (values, policy) before it is
/// saved; the UI only offers. <see cref="Changed"/> tells the app (theme, sharing, tray) what is new.
/// </summary>
public static class SettingsService
{
    public const int MinPort = 1024;
    public const int MaxPort = 65534;
    public const int MaxSwitchDelay = 2000;
    public const int MaxCornerSize = 200;
    public const int MaxComputerNameLength = 64;

    private static readonly object IdGate = new();

    /// <summary>Raised after every saved change (any thread).</summary>
    public static event EventHandler<AppSettings>? Changed;

    public static AppSettings Get() => SettingsStore.Read();

    /// <summary>The id of this installation, made at the first need.</summary>
    public static Guid ComputerId
    {
        get
        {
            var id = SettingsStore.Read().ComputerId;
            if (id != Guid.Empty)
            {
                return id;
            }

            lock (IdGate)
            {
                return Save(settings => settings.ComputerId == Guid.Empty ? settings with { ComputerId = Guid.NewGuid() } : settings).ComputerId;
            }
        }
    }

    /// <summary>The name of this computer as the others see it.</summary>
    public static string ComputerName
    {
        get
        {
            var name = SettingsStore.Read().ComputerName.Trim();
            return name.Length > 0 ? name : AppInfo.MachineName;
        }
    }

    /// <summary>Changes general settings (not the cloud connection: <see cref="SyncService"/>; not the secrets: <see cref="SecretService"/>).</summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var changed = change(current);
        var next = changed with
        {
            ComputerId = current.ComputerId,
            Cloud = current.Cloud,
            ProtectedSecrets = current.ProtectedSecrets,
            TrustedComputers = current.TrustedComputers,
            ArrangementChangedOn = current.ArrangementChangedOn,
            ComputerName = changed.ComputerName.Trim(),
        };
        Validate(next);
        return Save(_ => next);
    }

    /// <summary>"Teilen" on or off (tray, title bar): allowed under the configuration lock – it only pauses.</summary>
    public static AppSettings SetSharing(bool enabled) => Save(settings => settings with { IsSharingEnabled = enabled });

    /// <summary>Things the app remembers by itself (window, menu): no configuration lock.</summary>
    public static AppSettings Remember(Func<AppSettings, AppSettings> change)
    {
        var current = SettingsStore.Read();
        var next = change(current);
        return Save(_ => current with
        {
            WindowWidth = Math.Clamp(next.WindowWidth, 720, 4000),
            WindowHeight = Math.Clamp(next.WindowHeight, 480, 3000),
            IsSidebarCollapsed = next.IsSidebarCollapsed,
        });
    }

    /// <summary>The cloud part (only <see cref="SyncService"/>).</summary>
    internal static AppSettings UpdateCloud(Func<CloudSettings, CloudSettings> change) =>
        Save(settings => settings with { Cloud = change(settings.Cloud) });

    /// <summary>The protected secrets (only <see cref="SecretService"/>).</summary>
    internal static AppSettings UpdateSecrets(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> change) =>
        Save(settings => settings with { ProtectedSecrets = change(settings.ProtectedSecrets) });

    /// <summary>The computers this computer trusts without the cloud (only <see cref="PairingService"/>).</summary>
    internal static AppSettings UpdateTrustedComputers(Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> change) =>
        Save(settings => settings with { TrustedComputers = change(settings.TrustedComputers) });

    /// <summary>The moment of the arrangement (only <see cref="ComputerService"/>).</summary>
    internal static AppSettings UpdateArrangementChangedOn(DateTimeOffset changedOn) =>
        Save(settings => settings with { ArrangementChangedOn = changedOn });

    private static AppSettings Save(Func<AppSettings, AppSettings> change)
    {
        var saved = SettingsStore.Update(change);
        Changed?.Invoke(null, saved);
        return saved;
    }

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Theme) || !Enum.IsDefined(settings.SwitchKey))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice does not exist."));
        }

        if (settings.Port is < MinPort or > MaxPort)
        {
            throw new BusinessException(F("Der Port liegt zwischen {0} und {1} (der nächste dient der Suche im Netzwerk).",
                "The port is between {0} and {1} (the next one is used to find computers in the network).", MinPort, MaxPort), nameof(AppSettings.Port));
        }

        if (settings.SwitchDelayMilliseconds is < 0 or > MaxSwitchDelay)
        {
            throw new BusinessException(F("Die Verzögerung liegt zwischen 0 und {0} Millisekunden.", "The delay is between 0 and {0} milliseconds.", MaxSwitchDelay),
                nameof(AppSettings.SwitchDelayMilliseconds));
        }

        if (settings.CornerSize is < 0 or > MaxCornerSize)
        {
            throw new BusinessException(F("Die Ecken sind zwischen 0 und {0} Pixel groß.", "The corners are between 0 and {0} pixels in size.", MaxCornerSize), nameof(AppSettings.CornerSize));
        }

        if (settings.ComputerName.Length > MaxComputerNameLength)
        {
            throw new BusinessException(F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxComputerNameLength),
                nameof(AppSettings.ComputerName));
        }
    }
}
