using Avalonia;
using Avalonia.Controls;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Dialogs;

namespace ThixGlide.Pages;

/// <summary>
/// "Computer": every computer of the arrangement – the toolbar above the table (search, filter, sort), the actions below (Computer koppeln …,
/// Bearbeiten, Verbinden … Entfernen) and the create/update page of one (<see cref="ComputerForm"/>). A computer is added by pairing it (its
/// address and, if it shows one, its code) or by its address alone (it is paired at the first connection).
/// </summary>
public sealed class ComputersPage : UserControl, IGlidePage
{
    private static string[] Filters => [T("Alle", "All"), T("Verbunden", "Connected"), T("Gekoppelt", "Paired"), T("Nicht gekoppelt", "Not paired"), T("Ausgeschaltet", "Switched off")];
    private static string[] Sorts => [T("Nach Name", "By name"), T("Nach Platz", "By place"), T("Zuletzt geändert", "Last changed")];

    private readonly ListToolbar _toolbar = new(T("Computer suchen", "Search computers"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _pairButton = PageLayout.Primary("link", T("Computer koppeln …", "Pair a computer …"));
    private readonly Button _newButton = PageLayout.Button("plus", T("Nur hinzufügen", "Add only"));
    private readonly Button _editButton = PageLayout.Button("edit", T("Bearbeiten", "Edit"));
    private readonly Button _connectButton = PageLayout.Button("plug", T("Verbinden", "Connect"));
    private readonly Button _deleteButton = PageLayout.Delete(T("Entfernen", "Remove"));
    private readonly Control _listView;
    private readonly ComputerForm _form = new();
    private IReadOnlyList<Computer> _computers = [];
    private GlideStatus _status = GlideStatus.Stopped;

    public ComputersPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Computer", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(((Computer)row).Name,
                string.Join(", ", ((Computer)row).Addresses.Take(2)), Texts.PlatformIcon(((Computer)row).Platform))),
            new TableColumn("System", new GridLength(120), row => DataTable.Badge(Texts.PlatformName(((Computer)row).Platform))),
            new TableColumn(T("Platz", "Place"), new GridLength(140), row => DataTable.Text(Texts.PlaceName((Computer)row, Self()), muted: true)),
            new TableColumn(T("Zustand", "State"), new GridLength(200), row => DataTable.Text(Texts.ComputerState((Computer)row, _status), strong: _status.Links.Any(link => link.ComputerId == ((Computer)row).Id))),
            new TableColumn("Cloud", new GridLength(150), row => DataTable.Text(Texts.CloudState(((Computer)row).SyncState), muted: true)),
        ], T("Computer", "Computers"))
        {
            KeyOf = row => ((Computer)row).Id,
            EmptyText = T("Noch keine anderen Computer. Koppel einen mit seiner Adresse oder seinem Kopplungscode.", "No other computers yet. Pair one with its address or its pairing code."),
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowEdit((Computer)row);
        _form.Closed += (_, result) =>
        {
            if (result is not null)
            {
                _message.Show(result.Message, InfoSeverity.Success);
            }
            else
            {
                _message.Hide();
            }

            ShowList();
            if (result?.Select is { } id && _computers.FirstOrDefault(computer => computer.Id == id) is { } saved)
            {
                _table.SelectedItem = saved;
            }
        };
        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;
        DataEvents.Changed += (_, _) => Ui.Post(Refresh);
        GlideEngine.StatusChanged += (_, _) => Ui.Post(Refresh);
        Load();
    }

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public ComputerForm Form => _form;

    public ListToolbar Toolbar => _toolbar;

    public Button PairButton => _pairButton;

    public Button NewButton => _newButton;

    public Button EditButton => _editButton;

    public Button ConnectButton => _connectButton;

    public Button DeleteButton => _deleteButton;

    public IReadOnlyList<Computer> Computers => _computers;

    /// <summary>The status the page shows (the snapshots give their own).</summary>
    public GlideStatus? StatusOverride { get; set; }

    public void Refresh()
    {
        if (Content == _listView)
        {
            Load();
        }
    }

    public void ShowList()
    {
        Content = _listView;
        Load();
    }

    public void ShowNew()
    {
        Content = _form;
        _form.Load(null, new ComputerInput());
    }

    public void ShowEdit(Computer computer)
    {
        Content = _form;
        _form.Load(computer, ComputerService.ToInput(computer));
    }

    private static Computer Self() => ComputerService.Self();

    private void Load()
    {
        _status = StatusOverride ?? GlideEngine.Status;
        _computers = ComputerService.List();
        Show();
    }

    private void Show()
    {
        var self = Self();
        IEnumerable<Computer> shown = _computers.Where(computer => _toolbar.Matches(computer.Name, string.Join(" ", computer.Addresses), Texts.PlatformName(computer.Platform), computer.Description));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(computer => _status.Links.Any(link => link.ComputerId == computer.Id)),
            2 => shown.Where(computer => !ComputerService.IsSelf(computer) && PairingService.IsTrusted(computer.Fingerprint)),
            3 => shown.Where(computer => !ComputerService.IsSelf(computer) && !PairingService.IsTrusted(computer.Fingerprint)),
            4 => shown.Where(computer => !computer.IsEnabled),
            _ => shown,
        };
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(computer => computer.Row).ThenBy(computer => computer.Column),
            2 => shown.OrderByDescending(computer => computer.UpdateDate),
            _ => shown.OrderByDescending(computer => computer.Id == self.Id).ThenBy(computer => computer.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        var list = shown.ToList();
        var selected = _table.SelectedItem as Computer;
        _table.Items = list.Cast<object>().ToList();
        if (selected is not null && list.FirstOrDefault(computer => computer.Id == selected.Id) is { } again)
        {
            _table.SelectedItem = again;
        }

        _count.Text = list.Count == _computers.Count
            ? Texts.Count(_computers.Count, T("Computer", "computer"), T("Computer", "computers"))
            : F("{0} von {1} Computern", _computers.Count == 1 ? "{0} of {1} computer" : "{0} of {1} computers", list.Count, _computers.Count);
        UpdateActions();
    }

    private Control BuildList()
    {
        _pairButton.Click += async (_, _) =>
        {
            var dialog = new PairDialog();
            await dialog.ShowOverAsync(Ui.WindowOf(this));
            if (dialog.Result is { } computer)
            {
                _message.Show(F("„{0}“ ist gekoppelt und verbunden.", "“{0}” is paired and connected.", computer.Name), InfoSeverity.Success);
                Load();
            }
        };
        _newButton.Click += (_, _) => ShowNew();
        _editButton.Click += (_, _) =>
        {
            if (Selected() is { } computer)
            {
                ShowEdit(computer);
            }
        };
        _connectButton.Click += (_, _) =>
        {
            if (Selected() is not { } computer)
            {
                return;
            }

            if (!PairingService.IsTrusted(computer.Fingerprint))
            {
                _ = PairNowAsync(computer);
                return;
            }

            GlideEngine.ConnectNow(computer.Id);
            _message.Show(F("Verbinde mit „{0}“ …", "Connecting to “{0}” …", computer.Name), InfoSeverity.Info);
        };
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        return PageLayout.List(T("Computer", "Computers"),
            T("Die Computer, zu denen Maus und Tastatur gleiten können. Name, Adressen und Platz gehen mit MatCloud auf alle deine Computer – der private Schlüssel eines Computers nie.",
                "The computers mouse and keyboard can glide to. Name, addresses and place go to all your computers with MatCloud – a computer’s private key never does."),
            _toolbar, _message, _table, new ActionBar { Children = { _pairButton, _newButton, _editButton, _connectButton, _deleteButton } }, _count);
    }

    private async Task PairNowAsync(Computer computer)
    {
        var dialog = new PairDialog(computer.Addresses.FirstOrDefault() ?? "", computer.Port, computer.Name);
        await dialog.ShowOverAsync(Ui.WindowOf(this));
        if (dialog.Result is { } paired)
        {
            _message.Show(F("„{0}“ ist gekoppelt und verbunden.", "“{0}” is paired and connected.", paired.Name), InfoSeverity.Success);
        }

        Load();
    }

    private Computer? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItem as Computer : null;

    private void UpdateActions()
    {
        var selected = Selected();
        var locked = AccessPolicy.IsConfigurationLocked;
        var other = selected is not null && !ComputerService.IsSelf(selected);
        _pairButton.IsEnabled = _newButton.IsEnabled = !locked && !AccessPolicy.IsNetworkDisabled;
        _editButton.IsEnabled = selected is not null;
        _connectButton.IsEnabled = other && selected!.IsEnabled && _status.IsRunning && !_status.Links.Any(link => link.ComputerId == selected.Id);
        _deleteButton.IsEnabled = other && !locked;
    }

    private async Task DeleteAsync()
    {
        if (Selected() is not { } computer || ComputerService.IsSelf(computer))
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Computer entfernen?", "Remove computer?"),
                F("„{0}“ verschwindet aus der Anordnung – auf allen Computern der Cloud – und seine Kopplung endet. Er kann sich danach neu koppeln.",
                    "“{0}” disappears from the arrangement – on all computers of the cloud – and its pairing ends. It can pair again afterwards.", computer.Name), T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            ComputerService.Delete(computer.Id);
            _message.Show(F("„{0}“ ist entfernt.", "“{0}” is removed.", computer.Name), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }

        Load();
    }
}
