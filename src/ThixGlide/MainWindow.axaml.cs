using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Platform;
using ThixGlide.Pages;

namespace ThixGlide;

/// <summary>
/// The main window: Übersicht, Computer, Kopplungen, Übertragungen, the settings and About in one window (DESK-03/04). The middle of the title bar shows where
/// mouse and keyboard are – a click brings them back (while they are elsewhere) or switches sharing on and off. Closing the window only hides
/// it: ThixGlide keeps running in the tray / menu bar (with "Anwendung ins Tray minimieren" off it ends: CloseToTrayOrExit). Keys: Ctrl/Cmd+1 … 4
/// the sections, +N pair a computer, +, settings, +B fold the menu, F5 refresh.
/// </summary>
public partial class MainWindow : MatWindow
{
    private readonly Lazy<OverviewPage> _overview = new(() => new OverviewPage());
    private readonly Lazy<ComputersPage> _computers = new(() => new ComputersPage());
    private readonly Lazy<PairingsPage> _pairings = new(() => new PairingsPage());
    private readonly Lazy<TransfersPage> _transfers = new(() => new TransfersPage());
    private readonly Lazy<SettingsPage> _settings = new(() => new SettingsPage());
    private readonly Lazy<AboutPage> _about = new(() => new AboutPage());
    private readonly DispatcherTimer _sizeTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly MatNavItem _navOverview;
    private readonly MatNavItem _navComputers;
    private readonly MatNavItem _navPairings;
    private readonly MatNavItem _navTransfers;
    private readonly MatNavItem _navSettings;

    public MainWindow()
    {
        InitializeComponent();
        UseOwnTitleBar();
        var settings = SettingsService.Get();
        Width = settings.WindowWidth;
        Height = settings.WindowHeight;

        TitleBar.Logo = Ui.Logo;
        TitleBar.CloseRequested += (_, e) =>
        {
            e.Handled = true;
            CloseToTrayOrExit();
        };

        var command = Ui.CommandKey.Name;
        _navOverview = new MatNavItem("dashboard", T("Übersicht", "Overview"), $"{command}+1");
        _navComputers = new MatNavItem("monitor", T("Computer", "Computers"), $"{command}+2");
        _navPairings = new MatNavItem("link", T("Kopplungen", "Pairings"), $"{command}+3");
        _navTransfers = new MatNavItem("download", T("Übertragungen", "Transfers"), $"{command}+4");
        _navSettings = new MatNavItem("settings", T("Einstellungen", "Settings"), $"{command}+,");
        Sidebar.Items.AddRange([_navOverview, _navComputers, _navPairings, _navTransfers]);
        Sidebar.Settings = _navSettings;
        Sidebar.Version = AppInfo.Version;
        Sidebar.Channel = AppInfo.Channel;
        Sidebar.TitleBar = TitleBar;
        Sidebar.IsFolded = settings.IsSidebarCollapsed;
        Sidebar.FoldShortcut = $"{command}+B";
        Sidebar.ItemInvoked += (_, item) => OnNavInvoked(item);
        Sidebar.AboutRequested += (_, _) => ShowAbout();
        Sidebar.UpdateRequested += (_, _) => ShowAbout();
        Sidebar.FoldChanged += (_, folded) =>
        {
            SettingsService.Remember(current => current with { IsSidebarCollapsed = folded });
            ApplySidebar();
        };
        AddToMenuFoot();

        StatusButton.Click += (_, _) =>
        {
            var status = GlideEngine.Status;
            if (status.Mode == GlideMode.Sending)
            {
                GlideEngine.ReturnHome();
            }
            else if (!SettingsService.Get().IsSharingEnabled)
            {
                SettingsService.SetSharing(true);
            }
            else
            {
                GlideEngine.SetPaused(!status.IsPaused);
            }
        };
        _sizeTimer.Tick += (_, _) =>
        {
            _sizeTimer.Stop();
            if (WindowState == WindowState.Normal)
            {
                SettingsService.Remember(current => current with { WindowWidth = Width, WindowHeight = Height });
            }
        };
        Resized += (_, _) =>
        {
            _sizeTimer.Stop();
            _sizeTimer.Start();
        };

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => LastActivity = DateTime.UtcNow, RoutingStrategies.Tunnel, handledEventsToo: true);
        UpdateCoordinator.Checked += (_, _) => Ui.Post(ApplySidebar);
        SyncService.StatusChanged += (_, _) => Ui.Post(RefreshCloudStatus);
        SettingsService.Changed += (_, _) => Ui.Post(() =>
        {
            RefreshCloudStatus();
            RefreshStatus();
        });
        GlideEngine.StatusChanged += (_, _) => Ui.Post(RefreshStatus);
        ApplySidebar();
        RefreshStatus();
        ShowOverview();
    }

    /// <summary>Set by App when the application ends: then the window really closes.</summary>
    public bool IsExiting { get; set; }

    /// <summary>When the window was last typed or clicked in (a full auto update waits while it is in use).</summary>
    public DateTime LastActivity { get; private set; } = DateTime.MinValue;

    public bool IsSidebarCollapsed => Sidebar.IsFolded;

    public Button SidebarToggle => Sidebar.FoldButton;

    /// <summary>The version at the foot of the menu (<c>Version 1.0.0 · release</c>, SETUP-07): it opens About.</summary>
    public Button VersionButton => Sidebar.VersionButton;

    public TextBlock CloudText { get; private set; } = null!;

    /// <summary>The words in the middle of the title bar (tests).</summary>
    public string StatusLine => StatusText.Text ?? "";

    public Button PauseButton => StatusButton;

    public OverviewPage OverviewPage => _overview.Value;

    public ComputersPage ComputersPage => _computers.Value;

    public PairingsPage PairingsPage => _pairings.Value;

    public TransfersPage TransfersPage => _transfers.Value;

    public SettingsPage SettingsPage => _settings.Value;

    public object? CurrentPage => PageHost.Content;

    private Button CloudStatus { get; set; } = null!;

    private Ellipse CloudDot { get; set; } = null!;

    public void ToggleSidebar() => Sidebar.IsFolded = !Sidebar.IsFolded;

    /// <summary>Tray, second start, Dock: show the window in front.</summary>
    public void ShowFromTray()
    {
        var wasHidden = !IsVisible;
        TrayBehavior.ApplyDock(windowShown: true);
        Show();
        if (wasHidden && PageHost.Content is IGlidePage page)
        {
            page.Refresh();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        WindowActivation.BringToFront(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    public void ShowOverview() => Select(_navOverview, _overview.Value);

    public void ShowComputers() => Select(_navComputers, _computers.Value);

    /// <summary>The page of one computer (from the arrangement, a notification).</summary>
    public void ShowComputer(Guid id)
    {
        Select(_navComputers, _computers.Value);
        if (ComputerService.Get(id) is { } computer)
        {
            _computers.Value.ShowEdit(computer);
        }
    }

    public void ShowPairings() => Select(_navPairings, _pairings.Value);

    public void ShowTransfers() => Select(_navTransfers, _transfers.Value);

    public void ShowSettings(string? tab = null)
    {
        Select(_navSettings, _settings.Value);
        if (tab is not null)
        {
            _settings.Value.SelectTab(tab);
        }
    }

    public void ShowAbout()
    {
        Sidebar.Select(null);
        PageHost.Content = _about.Value;
    }

    /// <summary>The person closes the window. Not so when ThixGlide ends, and when the system logs off or restarts: a window that stays open would refuse that for the whole computer.</summary>
    internal static bool HidesInsteadOfClosing(WindowCloseReason reason, bool isExiting) =>
        !isExiting && reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The X (and Alt+F4) only hides: ThixGlide keeps running in the tray / menu bar and the mouse keeps gliding – unless "Anwendung
        // ins Tray minimieren" is off: then it ends.
        if (HidesInsteadOfClosing(e.CloseReason, IsExiting))
        {
            e.Cancel = true;
            CloseToTrayOrExit();
        }

        base.OnClosing(e);
    }

    /// <summary>
    /// Raised when closing the window should end ThixGlide ("Anwendung ins Tray minimieren" is off); App ends it. Tests listen here instead of
    /// ending the test host.
    /// </summary>
    public event EventHandler? ExitRequested;

    /// <summary>The X, Alt+F4 and Cmd+W: into the tray when "Anwendung ins Tray minimieren" is on (macOS: out of the Dock as well), else ThixGlide ends.</summary>
    public void CloseToTrayOrExit()
    {
        if (!TrayBehavior.MinimizeToTray)
        {
            ExitRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        Hide();
        TrayBehavior.ApplyDock(windowShown: false);
    }

    private void Select(MatNavItem item, Control page)
    {
        Sidebar.Select(item);
        PageHost.Content = page;
        if (page is IGlidePage glidePage)
        {
            glidePage.Refresh();
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        LastActivity = DateTime.UtcNow;
        if (e.Key == Key.F5 && PageHost.Content is IGlidePage page)
        {
            e.Handled = true;
            page.Refresh();
            return;
        }

        if (!e.KeyModifiers.HasFlag(Ui.CommandKey.Modifier))
        {
            return;
        }

        Action? show = e.Key switch
        {
            Key.D1 => ShowOverview,
            Key.D2 => ShowComputers,
            Key.D3 => ShowPairings,
            Key.D4 => ShowTransfers,
            Key.N when !AccessPolicy.IsConfigurationLocked => () => _ = PairAsync(),
            Key.OemComma => () => ShowSettings(),
            Key.B when !e.KeyModifiers.HasFlag(KeyModifiers.Shift) => ToggleSidebar,
            _ => null,
        };
        if (show is not null)
        {
            e.Handled = true;
            show();
        }
    }

    private void OnNavInvoked(MatNavItem item)
    {
        if (item == _navSettings)
        {
            ShowSettings();
        }
        else if (item == _navComputers)
        {
            ShowComputers();
        }
        else if (item == _navPairings)
        {
            ShowPairings();
        }
        else if (item == _navTransfers)
        {
            ShowTransfers();
        }
        else
        {
            ShowOverview();
        }
    }

    // ---- The middle of the title bar ------------------------------------------------------------------------------------

    /// <summary>"Maus hier · 2 verbunden", "Maus bei MacBook Air – zurückholen", "Pausiert – fortsetzen", "Teilen aus – einschalten".</summary>
    private void RefreshStatus()
    {
        var status = GlideEngine.Status;
        var sharing = SettingsService.Get().IsSharingEnabled;
        var connected = status.Links.Count == 0 ? T("niemand verbunden", "no one connected") : F("{0} verbunden", "{0} connected", status.Links.Count);
        (StatusIcon.Icon, StatusText.Text, var tip, var name) = status.Mode switch
        {
            GlideMode.Sending => ("home", F("Maus bei {0} – zurückholen", "Mouse on {0} – bring it back", status.ActiveComputerName),
                T("Maus und Tastatur zurück auf diesen Computer (Strg+Alt+Esc)", "Mouse and keyboard back to this computer (Ctrl+Alt+Esc)"), T("Maus zurückholen", "Bring the mouse back")),
            GlideMode.Receiving => ("arrow-up", F("Gesteuert von {0}", "Controlled by {0}", status.ActiveComputerName),
                F("Pausieren: die Maus von {0} geht zurück, nichts gleitet mehr", "Pause: the mouse of {0} goes back, nothing glides anymore", status.ActiveComputerName), T("Pausieren", "Pause")),
            _ when !sharing => ("power", T("Teilen aus – einschalten", "Sharing off – turn it on"), T("Maus und Tastatur wieder mit den anderen Computern teilen", "Share mouse and keyboard with the other computers again"), T("Teilen einschalten", "Turn sharing on")),
            _ when status.IsPaused => ("play", F("Pausiert · {0} – fortsetzen", "Paused · {0} – resume", connected), T("Fortsetzen: die Maus gleitet wieder über den Rand", "Resume: the mouse glides over the edge again"), T("Fortsetzen", "Resume")),
            _ => ("arrow-up", F("Maus hier · {0}", "Mouse here · {0}", connected), T("Pausieren: nichts gleitet herüber oder hinüber (die Verbindungen bleiben)", "Pause: nothing glides in or out (the connections stay)"), T("Pausieren", "Pause")),
        };
        ToolTip.SetTip(StatusButton, tip);
        AutomationProperties.SetName(StatusButton, name);
        Title = "ThixGlide";
    }

    /// <summary>"Computer koppeln" (Ctrl/Cmd+N).</summary>
    private async Task PairAsync()
    {
        var dialog = new Dialogs.PairDialog();
        await dialog.ShowOverAsync(this);
        if (dialog.Result is not null)
        {
            ShowOverview();
        }
    }

    // ---- The foot of the menu ---------------------------------------------------------------------------------------------

    /// <summary>The cloud state at the foot of the menu (above the version); a waiting update is MatNav's own link.</summary>
    private void AddToMenuFoot()
    {
        CloudDot = new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -2, -1) };
        CloudText = new TextBlock { FontSize = MatTokens.Type.FsSm, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170 };
        CloudStatus = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 9,
                Children = { new Panel { Children = { new MatIcon { Icon = "cloud", Size = 18 }, CloudDot } }, CloudText },
            },
        }.Themed("MatButton.Ghost");
        CloudStatus.Click += (_, _) => ShowSettings(SettingsPage.CloudTab);
        Sidebar.Foot = new StackPanel { Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { CloudStatus } };
    }

    private void ApplySidebar()
    {
        var folded = IsSidebarCollapsed;
        CloudText.IsVisible = !folded;
        CloudStatus.HorizontalContentAlignment = folded ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Sidebar.UpdateVersion = UpdateService.LastResult is { IsUpdateAvailable: true, Manifest: { } manifest } ? manifest.Version : null;
        RefreshCloudStatus();
    }

    private void RefreshCloudStatus()
    {
        var cloud = SettingsService.Get().Cloud;
        var status = SyncService.Status;
        (CloudText.Text, var dot) = status.State switch
        {
            CloudState.Online => (F("Synchronisiert · {0}", "Synced · {0}", cloud.UserName), "Mat.Success"),
            CloudState.Syncing => (T("Synchronisiere …", "Syncing …"), "Mat.Accent"),
            CloudState.Connecting => (T("Verbinde …", "Connecting …"), "Mat.Accent"),
            CloudState.Offline => (T("Cloud nicht erreichbar", "Cloud not reachable"), "Mat.Warning"),
            CloudState.SignedOut => (T("Abgemeldet – neu anmelden", "Signed out – sign in again"), "Mat.Danger"),
            _ => cloud.IsConnected ? (T("Cloud verbunden", "Cloud connected"), "Mat.Success") : (T("Mit MatCloud verbinden", "Connect to MatCloud"), (string?)null),
        };
        CloudDot.IsVisible = dot is not null;
        if (dot is not null)
        {
            CloudDot.Use(Shape.FillProperty, dot);
        }

        var tip = status.LastSync is { } last ? F("{0} (zuletzt {1:T})", "{0} (last {1:T})", status.Message, last) : status.Message;
        ToolTip.SetTip(CloudStatus, IsSidebarCollapsed ? $"{CloudText.Text}\n{tip}" : tip);
        AutomationProperties.SetName(CloudStatus, CloudText.Text);
    }
}

/// <summary>A page of the window: shown again (switching to it, F5, back from the tray) it reads what it shows anew.</summary>
public interface IGlidePage
{
    void Refresh();
}
