using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide;

/// <summary>The words of the model values in German and English (systems, edges, pairings, states).</summary>
internal static class Texts
{
    /// <summary>"vor 3 Min." / "Heute, 14:28" …</summary>
    public static string Ago(DateTimeOffset value)
    {
        var span = AppClock.UtcNow - value.ToUniversalTime();
        return span.TotalSeconds < 10 ? T("gerade eben", "just now")
            : span.TotalMinutes < 1 ? F("vor {0} s", "{0} s ago", (int)span.TotalSeconds)
            : span.TotalMinutes < 60 ? F("vor {0} Min.", "{0} min ago", (int)span.TotalMinutes)
            : Ui.FormatTime(value);
    }

    /// <summary>"1 Computer", "3 Computer".</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{Ui.FormatCount(count)} {many}";

    public static string PlatformName(ComputerPlatform platform) => platform switch
    {
        ComputerPlatform.Windows => "Windows",
        ComputerPlatform.MacOS => "macOS",
        _ => T("Noch unbekannt", "Not known yet"),
    };

    public static string PlatformIcon(ComputerPlatform platform) => platform == ComputerPlatform.MacOS ? "monitor" : "monitor";

    public static string EdgeName(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => T("links", "left"),
        ScreenEdge.Right => T("rechts", "right"),
        ScreenEdge.Top => T("oben", "above"),
        _ => T("unten", "below"),
    };

    public static string MethodName(PairingMethod method) => method == PairingMethod.Code ? T("Kopplungscode", "Pairing code") : T("Anfrage erlaubt", "Request allowed");

    /// <summary>Where a computer sits relative to this one ("rechts", "links oben", "zwei rechts").</summary>
    public static string PlaceName(Computer computer, Computer self)
    {
        if (computer.Id == self.Id)
        {
            return T("Dieser Computer", "This computer");
        }

        var columns = computer.Column - self.Column;
        var rows = computer.Row - self.Row;
        if (Arrangement.EdgeBetween(self, computer) is { } edge)
        {
            return F("Direkt {0}", "Directly {0}", EdgeName(edge));
        }

        var parts = new List<string>();
        if (rows != 0)
        {
            parts.Add(rows < 0 ? T("oben", "above") : T("unten", "below"));
        }

        if (columns != 0)
        {
            parts.Add(columns < 0 ? T("links", "left") : T("rechts", "right"));
        }

        return parts.Count == 0 ? "–" : F("Weiter {0}", "Farther {0}", string.Join(T(" ", " and "), parts));
    }

    /// <summary>The state of a computer in words: connected, mouse there, paired, waiting for a pairing.</summary>
    public static string ComputerState(Computer computer, GlideStatus status)
    {
        if (ComputerService.IsSelf(computer))
        {
            return status.Mode switch
            {
                GlideMode.Sending => F("Maus bei {0}", "Mouse on {0}", status.ActiveComputerName),
                GlideMode.Receiving => F("Gesteuert von {0}", "Controlled by {0}", status.ActiveComputerName),
                _ => !status.IsRunning ? T("Teilen aus", "Sharing off") : status.IsPaused ? T("Pausiert", "Paused") : T("Teilt", "Sharing"),
            };
        }

        if (!computer.IsEnabled)
        {
            return T("Ausgeschaltet", "Switched off");
        }

        if (status.Links.FirstOrDefault(link => link.ComputerId == computer.Id) is { } connected)
        {
            return status.ActiveComputerId == computer.Id ? status.Mode == GlideMode.Sending ? T("Maus ist hier", "Mouse is here") : T("Steuert diesen Computer", "Controls this computer")
                : connected.IsPaused ? T("Verbunden · pausiert", "Connected · paused") : T("Verbunden", "Connected");
        }

        return !computer.HasKey ? T("Noch nicht gekoppelt", "Not paired yet") : PairingService.IsTrusted(computer.Fingerprint) ? T("Gekoppelt · nicht erreichbar", "Paired · not reachable") : T("Nicht gekoppelt", "Not paired");
    }

    /// <summary>The colour of that state (a key of the theme).</summary>
    public static string ComputerStateToken(Computer computer, GlideStatus status) =>
        ComputerService.IsSelf(computer) ? status.IsRunning && !status.IsPaused ? "Mat.Success" : "Mat.Warning"
        : !computer.IsEnabled ? "Mat.TextMuted"
        : status.Links.FirstOrDefault(link => link.ComputerId == computer.Id) is { } connected ? connected.IsPaused ? "Mat.Warning" : "Mat.Success"
        : computer.HasKey && PairingService.IsTrusted(computer.Fingerprint) ? "Mat.Warning"
        : "Mat.TextMuted";

    /// <summary>
    /// The state as a symbol (the tiles of the arrangement): sharing / connected (a tick), paused, sharing off, switched off, paired but not
    /// reachable, not paired yet.
    /// </summary>
    public static string ComputerStateIcon(Computer computer, GlideStatus status)
    {
        if (ComputerService.IsSelf(computer))
        {
            return !status.IsRunning ? "power" : status.IsPaused ? "pause" : "check-circle";
        }

        return !computer.IsEnabled ? "power"
            : status.Links.FirstOrDefault(link => link.ComputerId == computer.Id) is { } connected ? connected.IsPaused ? "pause" : "check-circle"
            : computer.HasKey && PairingService.IsTrusted(computer.Fingerprint) ? "x-circle"
            : "link";
    }

    /// <summary>The key a glide needs ("Strg", "Alt" / "Option", "Umschalt"; empty: none).</summary>
    public static string SwitchKeyName(SwitchKey key) => key switch
    {
        SwitchKey.Control => OperatingSystem.IsMacOS() ? "Control" : T("Strg", "Ctrl"),
        SwitchKey.Alt => OperatingSystem.IsMacOS() ? "Option" : "Alt",
        SwitchKey.Shift => T("Umschalt", "Shift"),
        _ => "",
    };

    public static string CloudState(SyncState state) => !SyncService.IsConnected ? T("Nur hier (keine Cloud)", "Only here (no cloud)") : state switch
    {
        SyncState.Synced => T("In der Cloud", "In the cloud"),
        SyncState.Pending => T("Wartet auf die Cloud", "Waiting for the cloud"),
        _ => T("Nur auf diesem Gerät", "Only on this device"),
    };
}
