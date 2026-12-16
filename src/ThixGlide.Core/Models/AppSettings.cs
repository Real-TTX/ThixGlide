namespace ThixGlide.Core.Models;

public enum ThemeChoice
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>The key that has to be held for the mouse to glide over an edge (<see cref="AppSettings.SwitchKey"/>).</summary>
public enum SwitchKey
{
    /// <summary>No key: the mouse glides as soon as it reaches the edge.</summary>
    None = 0,
    Control = 1,

    /// <summary>Alt (macOS: Option).</summary>
    Alt = 2,
    Shift = 3,
}

/// <summary>The settings of this computer (settings.json). Only <see cref="Business.SettingsService"/> writes them.</summary>
public sealed record AppSettings
{
    public ThemeChoice Theme { get; init; } = ThemeChoice.System;

    /// <summary>The language of the program: null = the system (German for a German system, else English), "de" or "en" (MatDesign docs/LANGUAGES.md). Takes effect at the next start.</summary>
    public string? Language { get; init; }

    // ---- This computer ----------------------------------------------------------------------------------------------

    /// <summary>The id of this installation (the key of its <see cref="Computer"/>); made at the first start.</summary>
    public Guid ComputerId { get; init; }

    /// <summary>The name the other computers see (empty: the name of the computer).</summary>
    public string ComputerName { get; init; } = "";

    // ---- Sharing ----------------------------------------------------------------------------------------------------

    /// <summary>Mouse and keyboard glide to the other computers (off: ThixGlide only waits; nobody connects, nothing is sent).</summary>
    public bool IsSharingEnabled { get; init; } = true;

    /// <summary>The TCP port ThixGlide listens on (UDP: the next one, for finding computers in the network).</summary>
    public int Port { get; init; } = Network.GlideProtocol.DefaultPort;

    /// <summary>Announce this computer in the local network and list the others that do.</summary>
    public bool IsDiscoveryEnabled { get; init; } = true;

    /// <summary>The pointer has to rest this long at an edge before it glides over (0: at once).</summary>
    public int SwitchDelayMilliseconds { get; init; }

    /// <summary>The corners (this many pixels of an edge from its ends) do not switch – the hot corners of the system stay usable.</summary>
    public int CornerSize { get; init; } = 8;

    /// <summary>
    /// The mouse of this computer glides over an edge only while this key is held (None: always) – no glide by accident (a game, a scroll bar at
    /// the edge). It counts for every edge this mouse crosses, also on the other computers.
    /// </summary>
    public SwitchKey SwitchKey { get; init; } = SwitchKey.None;

    /// <summary>While the mouse is at another computer, the pointer of this one is hidden (Windows).</summary>
    public bool HidePointerWhileAway { get; init; } = true;

    /// <summary>Accept requests from computers that are not paired yet (off: only paired computers and pairing codes).</summary>
    public bool AcceptRequests { get; init; } = true;

    /// <summary>A notification when a computer connects or goes.</summary>
    public bool NotifyOnConnection { get; init; } = true;

    /// <summary>
    /// The pairings this computer made without the cloud (fingerprint of the other computer → its name). The synced <see cref="Pairing"/>
    /// records count too; these keep a pairing when the cloud is not connected.
    /// </summary>
    public IReadOnlyDictionary<string, string> TrustedComputers { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// When the arrangement was last changed by hand – here or on a connected computer (null: never). Connected computers compare it: the
    /// newer arrangement counts on both.
    /// </summary>
    public DateTimeOffset? ArrangementChangedOn { get; init; }

    // ---- Updates --------------------------------------------------------------------------------------------------

    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Full auto update: install new versions without asking (on by default, the setup offers it).</summary>
    public bool InstallUpdatesAutomatically { get; init; } = true;

    /// <summary>
    /// "Anwendung ins Tray minimieren" (installer.json, Einstellungen › Allgemein): on, the icon in the tray (macOS: the menu bar, in the Dock
    /// only while the window is open) and closing the window only hides it; off, no tray icon, closing the window ends ThixGlide and a start
    /// in the background shows the window. On by default: mouse and keyboard glide only while ThixGlide runs – closing the window must not end that.
    /// </summary>
    public bool MinimizeToTray { get; init; } = true;

    // ---- Remembered -----------------------------------------------------------------------------------------------

    /// <summary>Size of the main window (device-independent pixels).</summary>
    public double WindowWidth { get; init; } = 1180;

    public double WindowHeight { get; init; } = 820;

    /// <summary>The menu at the left of the main window is folded to its icons.</summary>
    public bool IsSidebarCollapsed { get; init; }

    /// <summary>The secrets of this device (the private key of this installation), protected for this user (Windows DPAPI; macOS: the Keychain, here empty).</summary>
    public IReadOnlyDictionary<string, string> ProtectedSecrets { get; init; } = new Dictionary<string, string>();

    public CloudSettings Cloud { get; init; } = new();
}

/// <summary>The connection to MatCloud. The device token is stored protected (DPAPI / Keychain), not in here.</summary>
public sealed record CloudSettings
{
    /// <summary>The address of the cloud, e.g. https://cloud.example.com. Empty = not connected.</summary>
    public string ServerUrl { get; init; } = "";

    public string UserName { get; init; } = "";

    public string DisplayName { get; init; } = "";

    public string DeviceName { get; init; } = "";

    public long DeviceId { get; init; }

    /// <summary>The highest revision of the account this computer has applied.</summary>
    public long LastRevision { get; init; }

    /// <summary>The device token, protected for this user (Windows DPAPI); on macOS it lives in the Keychain.</summary>
    public string ProtectedToken { get; init; } = "";

    public bool IsConnected => ServerUrl.Length > 0 && DeviceId > 0;
}
