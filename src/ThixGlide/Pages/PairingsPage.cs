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
    private static string[] Filters => [T("Alle", "All"), T("Mit diesem Computer", "With this computer"), T("Per Anfrage", "By request"), T("Per Kopplungscode", "By pairing code")];
    private static string[] Sorts => [T("Neueste zuerst", "Newest first"), T("Nach Name", "By name")];

    private readonly ListToolbar _toolbar = new(T("Kopplungen suchen", "Search pairings"), Filters, Sorts);
    private readonly DataTable _table;
    private readonly InfoBar _message = new();
    private readonly TextBlock _count = new();
    private readonly Button _pairButton = PageLayout.Primary("link", T("Computer koppeln …", "Pair a computer …"));
    private readonly Button _codeButton = PageLayout.Button("key", T("Kopplungscode anzeigen", "Show pairing code"));
    private readonly Button _detailsButton = PageLayout.Button("info", "Details");
    private readonly Button _deleteButton = PageLayout.Delete(T("Entfernen", "Remove"));
    private readonly Control _listView;
    private readonly PairingDetails _details = new();
    private IReadOnlyList<Pairing> _pairings = [];

    public PairingsPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Computer", "Computers"), new GridLength(3, GridUnitType.Star), row => DataTable.TwoLines(Title((Pairing)row), Fingerprints((Pairing)row), "link")),
            new TableColumn(T("Art", "Type"), new GridLength(150), row => DataTable.Badge(Texts.MethodName(((Pairing)row).Method))),
            new TableColumn(T("Erlaubt auf", "Allowed on"), new GridLength(160), row => DataTable.Text(((Pairing)row).ApprovedOn, muted: true)),
            new TableColumn(T("Seit", "Since"), new GridLength(150), row => DataTable.Text(Ui.FormatDateTime(((Pairing)row).CreateDate), muted: true)),
            new TableColumn("Cloud", new GridLength(150), row => DataTable.Text(Texts.CloudState(((Pairing)row).SyncState), muted: true)),
        ], T("Kopplungen", "Pairings"))
        {
            KeyOf = row => ((Pairing)row).Id,
            EmptyText = T("Noch keine Kopplungen. Koppel einen Computer mit seiner Adresse – mit seinem Code sofort, ohne Code fragt er einmal nach.",
                "No pairings yet. Pair a computer with its address – at once with its code; without a code it asks once."),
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
        _count.Text = list.Count == _pairings.Count
            ? Texts.Count(_pairings.Count, T("Kopplung", "pairing"), T("Kopplungen", "pairings"))
            : F("{0} von {1} Kopplungen", _pairings.Count == 1 ? "{0} of {1} pairing" : "{0} of {1} pairings", list.Count, _pairings.Count);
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
                _message.Show(F("„{0}“ ist gekoppelt.", "“{0}” is paired.", computer.Name), InfoSeverity.Success);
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
                _message.Show(T("Die Kopplung ist entfernt.", "The pairing is removed."), InfoSeverity.Success);
                Load();
            }
        };
        return PageLayout.List(T("Kopplungen", "Pairings"),
            T("Welche Computer einander vertrauen. Einmal erlaubt (oder mit dem Kopplungscode bestätigt), gilt eine Kopplung mit MatCloud auf allen Computern deines Kontos – es wird nicht noch einmal gefragt.",
                "Which computers trust each other. Once allowed (or confirmed with the pairing code), a pairing applies with MatCloud on all computers of your account – nobody is asked again."),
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
    private readonly Button _deleteButton = PageLayout.Delete(T("Entfernen", "Remove"));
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
                Closed?.Invoke(this, T("Die Kopplung ist entfernt.", "The pairing is removed."));
            }
        };
        var tabs = new TabControl { ItemsSource = new[] { PageLayout.Tab(T("Allgemein", "General"),new Border { Child = _facts }) } };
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

        Fact(T("Erster Computer", "First computer"), pairing.FirstName);
        Fact(T("Fingerabdruck", "Fingerprint"), DeviceIdentity.ShortFingerprint(pairing.FirstFingerprint), mono: true);
        Fact(T("Zweiter Computer", "Second computer"), pairing.SecondName);
        Fact(T("Fingerabdruck", "Fingerprint"), DeviceIdentity.ShortFingerprint(pairing.SecondFingerprint), mono: true);
        Fact(T("Art", "Type"), pairing.Method == PairingMethod.Code ? T("Mit dem Kopplungscode bestätigt", "Confirmed with the pairing code") : T("Anfrage erlaubt (Vergleichscode)", "Request allowed (comparison code)"));
        Fact(T("Erlaubt auf", "Allowed on"), pairing.ApprovedOn);
        Fact(T("Seit", "Since"), Ui.FormatDateTime(pairing.CreateDate));
        _deleteButton.IsEnabled = !AccessPolicy.IsConfigurationLocked;
    }

    /// <summary>Asks and removes a pairing; true when it is gone.</summary>
    public static async Task<bool> ConfirmDeleteAsync(Control owner, Pairing pairing)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(owner), T("Kopplung entfernen?", "Remove pairing?"),
                F("„{0}“ und „{1}“ vertrauen einander danach nicht mehr – auf allen Computern der Cloud. Die nächste Verbindung fragt wieder nach.",
                    "“{0}” and “{1}” no longer trust each other then – on all computers of the cloud. The next connection asks again.", pairing.FirstName, pairing.SecondName),
                T("Entfernen", "Remove"), isDestructive: true))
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
            await ConfirmDialog.ShowMessageAsync(Ui.WindowOf(owner), T("Nicht entfernt", "Not removed"), exception.Message);
            return false;
        }
    }
}
