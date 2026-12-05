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
/// "Kopplungen": which computers trust each other – every pairing of the account (with the cloud) with its two computers, how it came about,
/// where it was allowed and since when. The toolbar above (search, filter, sort), the actions below (Computer koppeln …, Kopplungscode
/// anzeigen, Details … Entfernen); a pairing's own page shows its facts and removes it. A pairing is never edited: it is made again.
/// </summary>
public sealed class PairingsPage : UserControl, IGlidePage
{
    private static readonly string[] Filters = ["Alle", "Mit diesem Computer", "Per Anfrage", "Per Kopplungscode"];
    private static readonly string[] Sorts = ["Neueste zuerst", "Nach Name"];

    private readonly ListToolbar _toolbar = new("Kopplungen suchen", Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _pairButton = PageLayout.Primary("link", "Computer koppeln …");
    private readonly Button _codeButton = PageLayout.Button("key", "Kopplungscode anzeigen");
    private readonly Button _detailsButton = PageLayout.Button("info", "Details");
    private readonly Button _deleteButton = PageLayout.Delete("Entfernen");
    private readonly Control _listView;
    private readonly PairingDetails _details = new();
    private IReadOnlyList<Pairing> _pairings = [];

    public PairingsPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn("Computer", new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(Title((Pairing)row), Fingerprints((Pairing)row), "link")),
            new TableColumn("Art", new GridLength(150), row => DataTable.Badge(Texts.MethodName(((Pairing)row).Method))),
            new TableColumn("Erlaubt auf", new GridLength(160), row => DataTable.Text(((Pairing)row).ApprovedOn, muted: true)),
            new TableColumn("Seit", new GridLength(150), row => DataTable.Text(Ui.FormatDateTime(((Pairing)row).CreateDate), muted: true)),
            new TableColumn("Cloud", new GridLength(150), row => DataTable.Text(Texts.CloudState(((Pairing)row).SyncState), muted: true)),
        ], "Kopplungen")
        {
            KeyOf = row => ((Pairing)row).Id,
            EmptyText = "Noch keine Kopplungen. Koppel einen Computer mit seiner Adresse – mit seinem Code sofort, ohne Code fragt er einmal nach.",
        };
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.RowActivated += (_, row) => ShowDetails((Pairing)row);
        _details.Closed += (_, message) =>
        {
            if (message is not null)
            {
                _message.Show(message, InfoSeverity.Success);
            }
            else
            {
                _message.Hide();
            }

            ShowList();
        };
        _toolbar.Changed += (_, _) => Show();
        _listView = BuildList();
        Content = _listView;
        DataEvents.Changed += (_, change) =>
        {
            if (change.Kind == EntityKind.Pairing)
            {
                Ui.Post(Refresh);
            }
        };
        Load();
    }

    public DataTable Table => _table;

    public InfoBar Message => _message;

    public PairingDetails Details => _details;

    public Button DeleteButton => _deleteButton;

    public IReadOnlyList<Pairing> Pairings => _pairings;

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

    public void ShowDetails(Pairing pairing)
    {
        Content = _details;
        _details.Load(pairing);
    }

    private static string Title(Pairing pairing) => $"{pairing.FirstName}  ⇄  {pairing.SecondName}";

    private static string Fingerprints(Pairing pairing) =>
        $"{DeviceIdentity.ShortFingerprint(pairing.FirstFingerprint)} · {DeviceIdentity.ShortFingerprint(pairing.SecondFingerprint)}";

    private void Load()
    {
        _pairings = PairingService.List();
        Show();
    }

    private void Show()
    {
        var own = DeviceIdentity.Fingerprint;
        IEnumerable<Pairing> shown = _pairings.Where(pairing => _toolbar.Matches(pairing.FirstName, pairing.SecondName, pairing.ApprovedOn));
        shown = _toolbar.FilterIndex switch
        {
            1 => shown.Where(pairing => pairing.Includes(own)),
            2 => shown.Where(pairing => pairing.Method == PairingMethod.Request),
            3 => shown.Where(pairing => pairing.Method == PairingMethod.Code),
            _ => shown,
        };
        shown = _toolbar.SortIndex == 1
            ? shown.OrderBy(Title, StringComparer.CurrentCultureIgnoreCase)
            : shown.OrderByDescending(pairing => pairing.CreateDate);
        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == _pairings.Count ? Texts.Count(_pairings.Count, "Kopplung", "Kopplungen") : $"{list.Count} von {_pairings.Count} Kopplungen";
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
                _message.Show($"„{computer.Name}“ ist gekoppelt.", InfoSeverity.Success);
            }

            Load();
        };
        _codeButton.Click += async (_, _) => await new PairingCodeDialog().ShowOverAsync(Ui.WindowOf(this));
        _detailsButton.Click += (_, _) =>
        {
            if (Selected() is { } pairing)
            {
                ShowDetails(pairing);
            }
        };
        _deleteButton.Click += async (_, _) =>
        {
            if (Selected() is { } pairing && await PairingDetails.ConfirmDeleteAsync(this, pairing))
            {
                _message.Show("Die Kopplung ist entfernt.", InfoSeverity.Success);
                Load();
            }
        };
        return PageLayout.List("Kopplungen",
            "Welche Computer einander vertrauen. Einmal erlaubt (oder mit dem Kopplungscode bestätigt), gilt eine Kopplung mit ThixCloud auf allen Computern deines Kontos – es wird nicht noch einmal gefragt.",
            _toolbar, _message, _table, new ActionBar { Children = { _pairButton, _codeButton, _detailsButton, _deleteButton } }, _count);
    }

    private Pairing? Selected() => _table.SelectedItems.Count == 1 ? _table.SelectedItem as Pairing : null;

    private void UpdateActions()
    {
        var one = Selected() is not null;
        var locked = AccessPolicy.IsConfigurationLocked;
        _pairButton.IsEnabled = _codeButton.IsEnabled = !locked && SettingsService.Get().IsSharingEnabled && !AccessPolicy.IsNetworkDisabled;
        _detailsButton.IsEnabled = one;
        _deleteButton.IsEnabled = one && !locked;
    }
}

/// <summary>The page of one pairing: its two computers with their fingerprints, how and where it was allowed, since when – and Entfernen.</summary>
public sealed class PairingDetails : UserControl
{
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly Grid _facts = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
    private readonly Button _deleteButton = PageLayout.Delete("Entfernen");
    private Pairing? _pairing;

    public PairingDetails()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);
        _deleteButton.Click += async (_, _) =>
        {
            if (_pairing is { } pairing && await ConfirmDeleteAsync(this, pairing))
            {
                Closed?.Invoke(this, "Die Kopplung ist entfernt.");
            }
        };
        var tabs = new TabControl { ItemsSource = new[] { PageLayout.Tab("Allgemein", new Border { Child = _facts }) } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, tabs, new ActionBar { Children = { back, _deleteButton } });
    }

    /// <summary>Closed with the message for the list (null: back without change).</summary>
    public event EventHandler<string?>? Closed;

    public Button DeleteButton => _deleteButton;

    public void Load(Pairing pairing)
    {
        _pairing = pairing;
        _message.Hide();
        _title.Text = $"{pairing.FirstName}  ⇄  {pairing.SecondName}";
        _subtitle.Text = $"{Texts.MethodName(pairing.Method)} · {Texts.CloudState(pairing.SyncState)}";
        _facts.Children.Clear();
        _facts.RowDefinitions.Clear();
        var row = 0;
        void Fact(string label, string value, bool mono = false)
        {
            _facts.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var name = new TextBlock { Text = label, Margin = new Thickness(0, 6, 28, 6) }.Themed("MatText.Muted");
            var text = new SelectableTextBlock { Text = value, Margin = new Thickness(0, 6), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            if (mono)
            {
                text.Use(SelectableTextBlock.FontFamilyProperty, "Mat.Mono");
            }

            Grid.SetRow(name, row);
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            _facts.Children.Add(name);
            _facts.Children.Add(text);
            row++;
        }

        Fact("Erster Computer", pairing.FirstName);
        Fact("Fingerabdruck", DeviceIdentity.ShortFingerprint(pairing.FirstFingerprint), mono: true);
        Fact("Zweiter Computer", pairing.SecondName);
        Fact("Fingerabdruck", DeviceIdentity.ShortFingerprint(pairing.SecondFingerprint), mono: true);
        Fact("Art", pairing.Method == PairingMethod.Code ? "Mit dem Kopplungscode bestätigt" : "Anfrage erlaubt (Vergleichscode)");
        Fact("Erlaubt auf", pairing.ApprovedOn);
        Fact("Seit", Ui.FormatDateTime(pairing.CreateDate));
        _deleteButton.IsEnabled = !AccessPolicy.IsConfigurationLocked;
    }

    /// <summary>Asks and removes a pairing; true when it is gone.</summary>
    public static async Task<bool> ConfirmDeleteAsync(Control owner, Pairing pairing)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(owner), "Kopplung entfernen?",
                $"„{pairing.FirstName}“ und „{pairing.SecondName}“ vertrauen einander danach nicht mehr – auf allen Computern der Cloud. Die nächste Verbindung fragt wieder nach.",
                "Entfernen", isDestructive: true))
        {
            return false;
        }

        try
        {
            PairingService.Delete(pairing.Id);
            return true;
        }
        catch (BusinessException exception)
        {
            await ConfirmDialog.ShowMessageAsync(Ui.WindowOf(owner), "Nicht entfernt", exception.Message);
            return false;
        }
    }
}
