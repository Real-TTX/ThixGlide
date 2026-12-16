using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;
using ThixGlide.Dialogs;

namespace ThixGlide.Pages;

/// <summary>
/// "Übersicht": where mouse and keyboard are, the numbers (connected, paired), the arrangement of the computers as tiles to drag, the computers
/// found in the network that are not paired yet, and the actions: Computer koppeln …, Kopplungscode anzeigen, Maus zurückholen, Pausieren /
/// Fortsetzen, and – with a gap – Teilen aus / ein.
/// </summary>
public sealed class OverviewPage : UserControl, IGlidePage
{
    private readonly InfoBar _message = new();
    private readonly StatTile _mouseTile = new("arrow-up", T("Maus und Tastatur", "Mouse and keyboard"));
    private readonly StatTile _connectedTile = new("link", T("Verbunden", "Connected"));
    private readonly StatTile _pairedTile = new("shield", T("Gekoppelt", "Paired"));
    private readonly StatTile _thisTile = new("monitor", T("Dieser Computer", "This computer"));
    private readonly ArrangementView _arrangement = new();
    private readonly StackPanel _found = new() { Spacing = 8 };
    private readonly Border _foundCard = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly Button _pairButton = PageLayout.Primary("plus", T("Computer koppeln …", "Pair a computer …"));
    private readonly Button _codeButton = PageLayout.Button("key", T("Kopplungscode anzeigen", "Show pairing code"));
    private readonly Button _homeButton = PageLayout.Button("home", T("Maus zurückholen", "Bring the mouse back"));
    private readonly Button _pauseButton = PageLayout.Button("pause", T("Pausieren", "Pause"));
    private readonly Button _sharingButton = PageLayout.Button("power", T("Teilen ausschalten", "Turn sharing off"));
    private GlideStatus _status = GlideStatus.Stopped;
    private bool _stateNote;

    public OverviewPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _foundCard.Themed("MatCard");
        _arrangement.Moved += (_, move) =>
        {
            try
            {
                ComputerService.Move(move.ComputerId, move.Column, move.Row);
                _message.Hide();
            }
            catch (BusinessException exception)
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }

            Refresh();
        };
        _arrangement.Activated += (_, computer) => App.Instance.MainWindow?.ShowComputer(computer.Id);
        _arrangement.PairRequested += async (_, request) => await PairAsync(new PairDialog(request.Computer.Addresses.FirstOrDefault() ?? "",
            request.Computer.Port, request.Computer.Name, requestNow: !request.WithCode));
        _arrangement.CodeRequested += async (_, _) => await new PairingCodeDialog().ShowOverAsync(Ui.WindowOf(this));

        _pairButton.Click += async (_, _) => await PairAsync(new PairDialog());
        _codeButton.Click += async (_, _) => await new PairingCodeDialog().ShowOverAsync(Ui.WindowOf(this));
        _homeButton.Click += (_, _) => GlideEngine.ReturnHome();
        _pauseButton.Click += (_, _) => GlideEngine.SetPaused(!GlideEngine.IsPaused);
        _sharingButton.Click += (_, _) => SettingsService.SetSharing(!SettingsService.Get().IsSharingEnabled);
        ActionBar.SetSeparated(_sharingButton, true);

        var tiles = new TilePanel { MinTileWidth = 190, Children = { _mouseTile, _connectedTile, _pairedTile, _thisTile } };
        var arrangementCard = new Border
        {
            Margin = new Thickness(0, 16, 0, 0),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = T("Anordnung", "Arrangement") }.Themed("MatText.SectionTitle"),
                    new TextBlock { Text = T("Stell die Computer so, wie sie auf deinem Tisch stehen: Die Maus gleitet über den Rand zum Nachbarn. Zum Verschieben ziehen, Doppelklick öffnet einen Computer.", "Place the computers the way they stand on your desk: the mouse glides over the edge to the neighbor. Drag to move, double-click opens a computer."), TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Themed("MatText.Muted"),
                    _arrangement,
                },
            },
        }.Themed("MatCard");
        _foundCard.Child = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = T("Im Netzwerk gefunden", "Found in the network") }.Themed("MatText.SectionTitle"),
                _found,
            },
        };

        var body = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = T("Übersicht", "Overview") }.Themed("MatText.PageTitle"),
                new TextBlock { Text = T("Eine Maus und eine Tastatur für alle deine Computer – über den Rand des Bildschirms.", "One mouse and one keyboard for all your computers – over the edge of the screen."), Margin = new Thickness(0, 4, 0, 14) }.Themed("MatText.Muted"),
                _message,
                tiles,
                arrangementCard,
                _foundCard,
                new ActionBar { Margin = new Thickness(0, 18, 0, 0), Children = { _pairButton, _codeButton, _homeButton, _pauseButton, _sharingButton } },
            },
        };
        Content = new ScrollViewer { Content = new Border { Padding = PageLayout.PageMargin, Child = body } };

        GlideEngine.StatusChanged += (_, _) => Ui.Post(Refresh);
        DiscoveryService.Changed += (_, _) => Ui.Post(Refresh);
        DataEvents.Changed += (_, _) => Ui.Post(Refresh);
        SettingsService.Changed += (_, _) => Ui.Post(Refresh);
        PairingService.RequestReceived += (_, _) => Ui.Post(Refresh);
        PairingService.RequestEnded += (_, _) => Ui.Post(Refresh);
        Refresh();
    }

    public ArrangementView Arrangement => _arrangement;

    public InfoBar Message => _message;

    public Button PairButton => _pairButton;

    public Button CodeButton => _codeButton;

    public Button HomeButton => _homeButton;

    public Button PauseButton => _pauseButton;

    public Button SharingButton => _sharingButton;

    public StackPanel Found => _found;

    /// <summary>The status the page shows (the snapshots give their own).</summary>
    public GlideStatus? StatusOverride { get; set; }

    public void Refresh()
    {
        _status = StatusOverride ?? GlideEngine.Status;
        var settings = SettingsService.Get();
        var computers = ComputerService.List();
        var self = computers.FirstOrDefault(ComputerService.IsSelf) ?? ComputerService.Self();
        var others = computers.Where(computer => !ComputerService.IsSelf(computer)).ToList();
        var paired = others.Count(computer => PairingService.IsTrusted(computer.Fingerprint));
        var locked = AccessPolicy.IsConfigurationLocked;

        _mouseTile.Value = _status.Mode switch
        {
            GlideMode.Sending => _status.ActiveComputerName,
            GlideMode.Receiving => T("Hier (gesteuert)", "Here (controlled)"),
            _ => T("Hier", "Here"),
        };
        _mouseTile.SetDetail(_status.Mode switch
        {
            GlideMode.Sending => T("Strg+Alt+Esc holt sie zurück", "Ctrl+Alt+Esc brings them back"),
            GlideMode.Receiving => F("Maus und Tastatur von {0}", "Mouse and keyboard of {0}", _status.ActiveComputerName),
            _ => !_status.IsRunning ? T("Teilen ist aus", "Sharing is off")
                : _status.IsPaused ? T("Pausiert – nichts gleitet", "Paused – nothing glides")
                : settings.SwitchKey != SwitchKey.None ? F("{0} halten und zum Rand bewegen", "Hold {0} and move to the edge", Texts.SwitchKeyName(settings.SwitchKey))
                : T("Zum Rand bewegen, um hinüberzugleiten", "Move to the edge to glide over"),
        });
        _connectedTile.Value = _status.Links.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _connectedTile.SetDetail(_status.Links.Count == 0 ? T("Noch kein Computer verbunden", "No computer connected yet") : string.Join(", ", _status.Links.Select(link => link.Name)),
            _status.Links.Count > 0 ? "check-circle" : null, "Mat.Success");
        _pairedTile.Value = paired.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _pairedTile.SetDetail(SyncService.IsConnected ? T("Mit MatCloud auf allen Computern", "On all computers with MatCloud") : T("Auf diesem Computer", "On this computer"));
        _thisTile.Value = self.Name;
        _thisTile.SetDetail($"{Texts.PlatformName(self.Platform)} · {self.Addresses.FirstOrDefault() ?? "–"} · Port {settings.Port}");

        _arrangement.IsReadOnly = locked;
        _arrangement.Show(computers, _status);

        var requests = PairingService.PendingRequests;
        var note = _status.Problem is { } problem ? (problem, InfoSeverity.Warning)
            : requests.Count > 0 ? (F("„{0}“ möchte Maus und Tastatur teilen – bitte im Fenster der Anfrage erlauben oder ablehnen.", "“{0}” wants to share mouse and keyboard – please allow or refuse it in the window of the request.", requests[0].Peer.Name), InfoSeverity.Info)
            : !settings.IsSharingEnabled ? (T("Teilen ist ausgeschaltet: ThixGlide verbindet sich mit niemandem.", "Sharing is off: ThixGlide connects to no one."), InfoSeverity.Info)
            : _status.IsPaused ? (T("Pausiert: Die Maus bleibt auf diesem Computer, und keine andere kommt herein. Die Verbindungen bleiben – „Fortsetzen“ gleitet wieder.", "Paused: the mouse stays on this computer, and no other comes in. The connections stay – “Resume” glides again."), InfoSeverity.Info)
            : ((string, InfoSeverity)?)null;
        if (note is { } shown)
        {
            _message.Show(shown.Item1, shown.Item2);
            _stateNote = true;
        }
        else if (_stateNote)
        {
            // a note about the state goes when the state is fine again; a message of an action stays
            _message.Hide();
            _stateNote = false;
        }

        ShowFound(computers);
        _pairButton.IsEnabled = _codeButton.IsEnabled = !locked && settings.IsSharingEnabled && !AccessPolicy.IsNetworkDisabled;
        _homeButton.IsVisible = _status.Mode == GlideMode.Sending;
        _pauseButton.IsVisible = settings.IsSharingEnabled && _status.IsRunning;
        var pauseLabel = (IconLabel)_pauseButton.Content!;
        (pauseLabel.Icon, pauseLabel.Text) = _status.IsPaused ? ("play", T("Fortsetzen", "Resume")) : ("pause", T("Pausieren", "Pause"));
        Avalonia.Automation.AutomationProperties.SetName(_pauseButton, pauseLabel.Text);
        ((IconLabel)_sharingButton.Content!).Text = settings.IsSharingEnabled ? T("Teilen ausschalten", "Turn sharing off") : T("Teilen einschalten", "Turn sharing on");
        Avalonia.Automation.AutomationProperties.SetName(_sharingButton, settings.IsSharingEnabled ? T("Teilen ausschalten", "Turn sharing off") : T("Teilen einschalten", "Turn sharing on"));
    }

    /// <summary>
    /// The computers in the network that are not in the arrangement (or not paired): each with "Kopplung anfordern" (asks at once – no address
    /// to type) and "Mit Code …"; the same in its context menu.
    /// </summary>
    private void ShowFound(IReadOnlyList<Computer> computers)
    {
        _found.Children.Clear();
        var found = DiscoveryService.Computers
            .Where(candidate => computers.FirstOrDefault(computer => computer.Id == candidate.ComputerId) is not { } known || !PairingService.IsTrusted(known.Fingerprint))
            .ToList();
        _foundCard.IsVisible = found.Count > 0;
        var canPair = !AccessPolicy.IsConfigurationLocked && SettingsService.Get().IsSharingEnabled && !AccessPolicy.IsNetworkDisabled;
        foreach (var candidate in found)
        {
            async Task Request() => await PairAsync(new PairDialog(candidate.Address, candidate.Port, candidate.Name, requestNow: true));
            async Task WithCode() => await PairAsync(new PairDialog(candidate.Address, candidate.Port, candidate.Name));
            var request = PageLayout.Primary("link", T("Kopplung anfordern", "Request pairing"));
            request.IsEnabled = canPair;
            request.Click += async (_, _) => await Request();
            var code = PageLayout.Button("key", T("Mit Code …", "With code …"));
            code.IsEnabled = canPair;
            code.Click += async (_, _) => await WithCode();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { request, code } };
            var menu = new ContextMenu();
            menu.Items.Add(ArrangementView.Item("link", T("Kopplung anfordern", "Request pairing"), canPair, () => _ = Request()));
            menu.Items.Add(ArrangementView.Item("key", T("Mit Kopplungscode koppeln …", "Pair with a pairing code …"), canPair, () => _ = WithCode()));
            var row = new DockPanel
            {
                ContextMenu = menu,
                Children =
                {
                    actions,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new MatIcon { Icon = Texts.PlatformIcon(candidate.Platform), Size = 20 },
                            DataTable.TwoLines(candidate.Name, $"{Texts.PlatformName(candidate.Platform)} · {candidate.Address}"),
                        },
                    },
                },
            };
            DockPanel.SetDock(actions, Dock.Right);
            ToolTip.SetTip(row, F("{0} – Rechtsklick für mehr", "{0} – right-click for more", candidate.Name));
            _found.Children.Add(row);
        }
    }

    private async Task PairAsync(PairDialog dialog)
    {
        await dialog.ShowOverAsync(Ui.WindowOf(this));
        if (dialog.Result is { } computer)
        {
            _message.Show(F("„{0}“ ist gekoppelt und verbunden. Stell ihn in der Anordnung an seinen Platz.", "“{0}” is paired and connected. Put it in its place in the arrangement.", computer.Name), InfoSeverity.Success);
        }

        Refresh();
    }
}
