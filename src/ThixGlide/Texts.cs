using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide;

/// <summary>The German words of the model values (systems, edges, pairings, states).</summary>
internal static class Texts
{
    /// <summary>"vor 3 Min." / "Heute, 14:28" …</summary>
    public static string Ago(DateTimeOffset value)
    {
        var span = AppClock.UtcNow - value.ToUniversalTime();
        return span.TotalSeconds < 10 ? "gerade eben"
            : span.TotalMinutes < 1 ? $"vor {(int)span.TotalSeconds} s"
            : span.TotalMinutes < 60 ? $"vor {(int)span.TotalMinutes} Min."
            : Ui.FormatTime(value);
    }

    /// <summary>"1 Computer", "3 Computer".</summary>
    public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{Ui.FormatCount(count)} {many}";

    public static string PlatformName(ComputerPlatform platform) => platform switch
    {
        ComputerPlatform.Windows => "Windows",
        ComputerPlatform.MacOS => "macOS",
        _ => "Noch unbekannt",
    };

    public static string PlatformIcon(ComputerPlatform platform) => platform == ComputerPlatform.MacOS ? "monitor" : "monitor";

    public static string EdgeName(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => "links",
        ScreenEdge.Right => "rechts",
        ScreenEdge.Top => "oben",
        _ => "unten",
    };

    public static string MethodName(PairingMethod method) => method == PairingMethod.Code ? "Kopplungscode" : "Anfrage erlaubt";

    /// <summary>Where a computer sits relative to this one ("rechts", "links oben", "zwei rechts").</summary>
    public static string PlaceName(Computer computer, Computer self)
    {
        if (computer.Id == self.Id)
        {
            return "Dieser Computer";
        }

        var columns = computer.Column - self.Column;
        var rows = computer.Row - self.Row;
        if (Arrangement.EdgeBetween(self, computer) is { } edge)
        {
            return $"Direkt {EdgeName(edge)}";
        }

        var parts = new List<string>();
        if (rows != 0)
        {
            parts.Add(rows < 0 ? "oben" : "unten");
        }

        if (columns != 0)
        {
            parts.Add(columns < 0 ? "links" : "rechts");
        }

        return parts.Count == 0 ? "–" : $"Weiter {string.Join(" ", parts)}";
    }

    /// <summary>The state of a computer in words: connected, mouse there, paired, waiting for a pairing.</summary>
    public static string ComputerState(Computer computer, GlideStatus status)
    {
        if (ComputerService.IsSelf(computer))
        {
            return status.Mode switch
            {
                GlideMode.Sending => $"Maus bei {status.ActiveComputerName}",
                GlideMode.Receiving => $"Gesteuert von {status.ActiveComputerName}",
                _ => !status.IsRunning ? "Teilen aus" : status.IsPaused ? "Pausiert" : "Teilt",
            };
        }

        if (!computer.IsEnabled)
        {
            return "Ausgeschaltet";
        }

        if (status.Links.FirstOrDefault(link => link.ComputerId == computer.Id) is { } connected)
        {
            return status.ActiveComputerId == computer.Id ? status.Mode == GlideMode.Sending ? "Maus ist hier" : "Steuert diesen Computer"
                : connected.IsPaused ? "Verbunden · pausiert" : "Verbunden";
        }

        return !computer.HasKey ? "Noch nicht gekoppelt" : PairingService.IsTrusted(computer.Fingerprint) ? "Gekoppelt · nicht erreichbar" : "Nicht gekoppelt";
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
        SwitchKey.Control => OperatingSystem.IsMacOS() ? "Control" : "Strg",
        SwitchKey.Alt => OperatingSystem.IsMacOS() ? "Option" : "Alt",
        SwitchKey.Shift => "Umschalt",
        _ => "",
    };

    public static string CloudState(SyncState state) => !SyncService.IsConnected ? "Nur hier (keine Cloud)" : state switch
    {
        SyncState.Synced => "In der Cloud",
        SyncState.Pending => "Wartet auf die Cloud",
        _ => "Nur auf diesem Gerät",
    };
}
