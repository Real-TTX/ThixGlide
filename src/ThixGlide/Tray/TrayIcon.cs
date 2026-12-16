using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Tray;

/// <summary>
/// The icon in the notification area (Windows) or the menu bar (macOS), with MatDesktop's tray (TRAY-01 … TRAY-04): the menu in the order of
/// every Mat tray – "ThixGlide 1.0.0", the state in words, "ThixGlide öffnen", ThixGlide's own items (the connected computers – a click opens
/// one –, "Maus zurückholen" while it is elsewhere, "Pausieren"/"Fortsetzen", "Computer koppeln …", "Kopplungscode anzeigen …",
/// "Teilen ausschalten"/"einschalten"),
/// "Einstellungen …", "Log-Ordner öffnen", "Update installieren …" while one waits, "Beenden". The state is the dot of the icon: sharing green,
/// paused, off or a problem amber.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int ComputersInMenu = 10;

    private readonly App _app;
    private readonly MatTrayMenu _menu;
    private readonly MatTray _tray;
    private bool _updateAvailable;
    private int _refreshPosted;

    public TrayIcon(App app)
    {
        _app = app;
        _menu = new MatTrayMenu(AppInfo.ProductName, AppInfo.Version, () => _ = _app.RequestExitAsync())
        {
            Open = () => _app.ShowMainWindow(),
            Settings = () => _app.ShowMainWindow(window => window.ShowSettings()),
            LogFolder = () => Ui.OpenExternal(AppPaths.LogDirectory),
        };
        Update();
        _tray = new MatTray(app, _menu, Mark());
        _tray.MenuOpening += (_, _) => Update();
        GlideEngine.StatusChanged += OnStatus;
        SettingsService.Changed += OnSettings;
    }

    /// <summary>The model of the menu (MatTray builds the menu from it).</summary>
    public MatTrayMenu Menu => _menu;

    /// <summary>The state of the tray: sharing (green), off or a problem (amber).</summary>
    public static MatState State
    {
        get
        {
            var status = GlideEngine.Status;
            return !SettingsService.Get().IsSharingEnabled || status.Problem is not null || !status.IsRunning || status.IsPaused ? MatState.Waiting : MatState.Running;
        }
    }

    /// <summary>The mark the tray icons are drawn from: the logo on Windows, the template image (black on transparent) on macOS.</summary>
    public static Bitmap Mark(bool? template = null) =>
        new(AssetLoader.Open(new Uri((template ?? OperatingSystem.IsMacOS()) ? "avares://ThixGlide/Assets/tray-macos.png" : "avares://ThixGlide/Assets/logo-64.png")));

    public void SetUpdateAvailable(bool available)
    {
        _updateAvailable = available;
        Refresh();
    }

    /// <summary>A notification of ThixGlide's own (TRAY-04: a computer came or went, a request); a click opens the window.</summary>
    public void ShowNotification(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        MatNotification.Show(title, text, isWarning, () => _app.ShowMainWindow(navigate));

    public void Dispose()
    {
        GlideEngine.StatusChanged -= OnStatus;
        SettingsService.Changed -= OnSettings;
        _tray.Dispose();
    }

    private void OnStatus(object? sender, GlideStatus status) => PostRefresh();

    private void OnSettings(object? sender, AppSettings settings) => PostRefresh();

    /// <summary>Something changed (any thread): the menu and the icon follow, once for many changes in a row.</summary>
    private void PostRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) == 1)
        {
            return;
        }

        Ui.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            Refresh();
        });
    }

    private void Refresh()
    {
        Update();
        _tray.Refresh();
    }

    /// <summary>The model: the state, ThixGlide's own items and whether an update waits.</summary>
    private void Update()
    {
        var status = GlideEngine.Status;
        var settings = SettingsService.Get();
        _menu.State = State;
        _menu.TooltipText = !settings.IsSharingEnabled ? T("Teilen ist ausgeschaltet", "Sharing is off")
            : status.Problem is { } problem ? problem
            : status.IsPaused ? T("Pausiert – nichts gleitet herüber oder hinüber", "Paused – nothing glides in or out")
            : status.Mode == GlideMode.Sending ? F("Maus bei {0}", "Mouse on {0}", status.ActiveComputerName)
            : status.Mode == GlideMode.Receiving ? F("Gesteuert von {0}", "Controlled by {0}", status.ActiveComputerName)
            : status.Links.Count == 0 ? T("Bereit – noch kein Computer verbunden", "Ready – no computer connected yet")
            : F("{0} verbunden", "{0} connected", Texts.Count(status.Links.Count, T("Computer", "computer"), T("Computer", "computers")));
        _menu.InstallUpdate = _updateAvailable ? () => _app.ShowMainWindow(window => window.ShowSettings(Pages.SettingsPage.UpdatesTab)) : null;
        _menu.ClearOwn();
        foreach (var link in status.Links.Take(ComputersInMenu))
        {
            var id = link.ComputerId;
            var mark = status.ActiveComputerId == id ? " ●" : "";
            _menu.AddOwn($"{Short(link.Name, 30)}{mark}", () => _app.ShowMainWindow(window => window.ShowComputer(id)));
        }

        if (status.Links.Count > 0)
        {
            _menu.AddOwnSeparator();
        }

        if (status.Mode == GlideMode.Sending)
        {
            _menu.AddOwn(T("Maus zurückholen (Strg+Alt+Esc)", "Bring the mouse back (Ctrl+Alt+Esc)"), GlideEngine.ReturnHome);
        }

        if (settings.IsSharingEnabled && status.IsRunning)
        {
            _menu.AddOwn(status.IsPaused ? T("Fortsetzen", "Resume") : T("Pausieren", "Pause"), () => GlideEngine.SetPaused(!GlideEngine.IsPaused));
        }

        var canPair = settings.IsSharingEnabled && !AccessPolicy.IsConfigurationLocked && !AccessPolicy.IsNetworkDisabled;
        _menu.AddOwn(T("Computer koppeln …", "Pair a computer …"), () => _app.ShowPairDialog(), enabled: canPair);
        _menu.AddOwn(T("Kopplungscode anzeigen …", "Show pairing code …"), () => _app.ShowPairingCode(), enabled: canPair);
        _menu.AddOwn(settings.IsSharingEnabled ? T("Teilen ausschalten", "Turn sharing off") : T("Teilen einschalten", "Turn sharing on"), () => SettingsService.SetSharing(!SettingsService.Get().IsSharingEnabled));
    }

    private static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
