using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;
using ThixGlide.Dialogs;

namespace ThixGlide.Pages;

/// <summary>What a form says when it closes: the message for the list and the row to select.</summary>
public sealed record FormResult(string Message, Guid? Select);

/// <summary>
/// The create/update page of a computer: tabs Allgemein (name, description, on/off, place in the arrangement) | Verbindung (addresses, port,
/// the state now) | Optionen (Ctrl and Cmd swapped, the clipboard) | Sicherheit (the fingerprint of its key, the pairing, "Kopplung entfernen").
/// What does not apply hides: this computer has no addresses to type and no pairing; a new computer has no key yet. Buttons Speichern,
/// Verbinden, Zurück … Entfernen.
/// </summary>
public sealed class ComputerForm : UserControl
{
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TextBox _name = FormFields.TextBox(T("z. B. MacBook Air", "e.g. MacBook Air"));
    private readonly TextBox _description = FormFields.TextBox(T("z. B. Am Schreibtisch rechts", "e.g. On the right of the desk"));
    private readonly CheckBox _enabled = FormFields.Check(T("Eingeschaltet – die Maus gleitet zu diesem Computer", "Switched on – the mouse glides to this computer"));
    private readonly NumericUpDown _column = new() { Minimum = -ComputerService.MaxGrid, Maximum = ComputerService.MaxGrid, FormatString = "0", MinWidth = 140 };
    private readonly NumericUpDown _row = new() { Minimum = -ComputerService.MaxGrid, Maximum = ComputerService.MaxGrid, FormatString = "0", MinWidth = 140 };
    private readonly TextBox _addresses = new() { AcceptsReturn = true, MinHeight = 76, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Watermark = T("Eine Adresse pro Zeile: 192.168.178.42, MacBook-Air.local", "One address per line: 192.168.178.42, MacBook-Air.local") };
    private readonly NumericUpDown _port = new() { Minimum = SettingsService.MinPort, Maximum = SettingsService.MaxPort, FormatString = "0", MinWidth = 140 };
    private readonly TextBlock _connection = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly CheckBox _swap = FormFields.Check(T("Strg und Cmd tauschen", "Swap Ctrl and Cmd"));
    private readonly CheckBox _clipboard = FormFields.Check(T("Zwischenablage mitnehmen (Text, Bilder, Dateien)", "Take the clipboard along (text, images, files)"));
    private readonly CheckBox _files = FormFields.Check(T("Dateien über den Rand ziehen", "Drag files over the edge"));
    private readonly SelectableTextBlock _fingerprint = new();
    private readonly TextBlock _pairing = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _unpairButton = PageLayout.Button("x-circle", T("Kopplung entfernen", "Remove pairing"));
    private readonly MatFormField _addressesField;
    private readonly MatFormField _portField;
    private readonly MatFormField _enabledField;
    private readonly TabItem _securityTab;
    private readonly Button _saveButton = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _connectButton = PageLayout.Button("plug", T("Verbinden", "Connect"));
    private readonly Button _deleteButton = PageLayout.Delete(T("Entfernen", "Remove"));
    private Computer? _computer;

    public ComputerForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        AutomationProperties.SetName(_addresses, T("Adressen", "Addresses"));
        AutomationProperties.SetName(_column, T("Spalte", "Column"));
        AutomationProperties.SetName(_row, T("Zeile", "Row"));
        AutomationProperties.SetName(_port, "Port");
        _fingerprint.Use(SelectableTextBlock.FontFamilyProperty, "Mat.Mono");
        _addressesField = FormFields.Field(T("Adressen", "Addresses"), _addresses, nameof(ComputerInput.Addresses), T("IP-Adressen oder Namen im Netzwerk – die erste, die antwortet, gilt. Adressen, die der Computer meldet, kommen dazu.",
            "IP addresses or names in the network – the first one that answers counts. Addresses the computer reports are added."));
        _portField = FormFields.Field("Port", _port, nameof(ComputerInput.Port));
        _enabledField = FormFields.Field(T("Zustand", "State"), _enabled, nameof(ComputerInput.IsEnabled));

        var place = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 16,
            Children =
            {
                FormFields.Field(T("Spalte", "Column"), _column, nameof(ComputerInput.Column), T("Rechts = größer", "Right = larger")),
                FormFields.Field(T("Zeile", "Row"), _row, nameof(ComputerInput.Row), T("Unten = größer", "Down = larger")),
            },
        };
        var general = FormFields.Column(
            FormFields.Field("Name", _name, nameof(ComputerInput.Name)),
            FormFields.Field(T("Beschreibung", "Description"), _description, nameof(ComputerInput.Description)),
            _enabledField,
            place);
        var connection = FormFields.Column(_addressesField, _portField, FormFields.Field(T("Jetzt", "Now"), _connection, "State"));
        var options = FormFields.Column(
            FormFields.Field(T("Tastatur", "Keyboard"), _swap, nameof(ComputerInput.SwapControlAndCommand),
                T("Für eine Windows-Tastatur an einem Mac (oder umgekehrt): Strg wirkt dort als Cmd – Kopieren bleibt Strg+C.",
                    "For a Windows keyboard on a Mac (or the other way round): Ctrl acts as Cmd there – copying stays Ctrl+C.")),
            FormFields.Field(T("Zwischenablage", "Clipboard"), _clipboard, nameof(ComputerInput.ShareClipboard),
                F("Kopierter Text, ein Bild oder kopierte Dateien (zusammen bis {0} MB) gehen mit, wenn die Maus hinübergleitet, und kommen mit zurück.",
                    "Copied text, an image or copied files (up to {0} MB together) go along when the mouse glides over, and come back with it.", TransferService.MaxClipboardBytes / 1_000_000)),
            FormFields.Field(T("Dateien", "Files"), _files, nameof(ComputerInput.ShareFiles),
                T("Dateien mit gedrückter Maustaste über den Rand ziehen: Beim Loslassen werden sie übertragen – auf den Desktop oder in den Ordner unter dem Zeiger, sonst in „Downloads“. Der Fortschritt steht unter „Übertragungen“.",
                    "Drag files over the edge with the mouse button held: when you let go, they are transferred – to the desktop or into the folder under the pointer, otherwise into “Downloads”. The progress is shown under “Transfers”.")));
        _unpairButton.Click += async (_, _) => await UnpairAsync();
        var security = FormFields.Column(
            FormFields.Field(T("Fingerabdruck des Schlüssels", "Fingerprint of the key"), _fingerprint, "Fingerprint", T("Derselbe Fingerabdruck steht auf dem anderen Computer unter Einstellungen › Erweitert.",
                "The other computer shows the same fingerprint under Settings › Advanced.")),
            FormFields.Field(T("Kopplung", "Pairing"), _pairing, "Pairing"),
            new ActionBar { Children = { _unpairButton } });
        _securityTab = PageLayout.Tab(T("Sicherheit", "Security"), security);
        _tabs.ItemsSource = new[] { PageLayout.Tab(T("Allgemein", "General"), general), PageLayout.Tab(T("Verbindung", "Connection"), connection), PageLayout.Tab(T("Optionen", "Options"), options), _securityTab };

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) =>
        {
            if (Save() is { } saved)
            {
                Closed?.Invoke(this, new FormResult(F("„{0}“ ist gespeichert.", "“{0}” is saved.", saved.Name), saved.Id));
            }
        };
        _connectButton.Click += (_, _) =>
        {
            if (_computer is { } computer)
            {
                GlideEngine.ConnectNow(computer.Id);
                _message.Show(F("Verbinde mit „{0}“ …", "Connecting to “{0}” …", computer.Name), InfoSeverity.Info);
            }
        };
        var back = PageLayout.Back();
        back.Click += (_, _) => Closed?.Invoke(this, null);
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _saveButton, _connectButton, back, _deleteButton } });
        GlideEngine.StatusChanged += (_, _) => Ui.Post(ShowConnection);
    }

    public event EventHandler<FormResult?>? Closed;

    public TabControl Tabs => _tabs;

    public InfoBar Message => _message;

    public TextBox NameBox => _name;

    public TextBox AddressesBox => _addresses;

    public NumericUpDown ColumnBox => _column;

    public NumericUpDown RowBox => _row;

    public CheckBox SwapBox => _swap;

    public Button SaveButton => _saveButton;

    public Button DeleteButton => _deleteButton;

    public TabItem SecurityTab => _securityTab;

    public MatFormField AddressesField => _addressesField;

    public void Load(Computer? computer, ComputerInput input)
    {
        _computer = computer;
        _message.Hide();
        FormErrors.ShowError(this, null, "");
        var isSelf = computer is not null && ComputerService.IsSelf(computer);
        _name.Text = input.Name;
        _description.Text = input.Description;
        _enabled.IsChecked = input.IsEnabled;
        _column.Value = input.Column;
        _row.Value = input.Row;
        _addresses.Text = input.Addresses;
        _port.Value = input.Port;
        _swap.IsChecked = input.SwapControlAndCommand;
        _clipboard.IsChecked = input.ShareClipboard;
        _files.IsChecked = input.ShareFiles;
        _title.Text = computer is null ? T("Computer hinzufügen", "Add computer") : computer.Name;
        _subtitle.Text = computer is null
            ? T("Nur mit seiner Adresse – gekoppelt wird er bei der ersten Verbindung (er fragt dann einmal nach). Schneller: „Computer koppeln …“ mit seinem Code.",
                "With its address only – it is paired at the first connection (it asks once then). Faster: “Pair a computer …” with its code.")
            : isSelf ? F("Dieser Computer · {0}", "This computer · {0}", Texts.PlatformName(computer.Platform)) :$"{Texts.PlatformName(computer.Platform)} · {Texts.CloudState(computer.SyncState)}";

        // this computer: its addresses and port are its own facts, its pairing does not exist
        _addressesField.IsVisible = _portField.IsVisible = !isSelf;
        _enabledField.IsVisible = !isSelf;
        _securityTab.IsVisible = computer is not null;
        _unpairButton.IsVisible = computer is not null && !isSelf && PairingService.IsTrusted(computer.Fingerprint);
        _deleteButton.IsVisible = computer is not null && !isSelf;
        _connectButton.IsVisible = computer is not null && !isSelf;
        var locked = AccessPolicy.IsConfigurationLocked;
        _saveButton.IsEnabled = _deleteButton.IsEnabled = _unpairButton.IsEnabled = !locked;
        _tabs.SelectedIndex = 0;
        ShowSecurity();
        ShowConnection();
        Dispatcher.UIThread.Post(() => (computer is null ? _addresses : _name).Focus(), DispatcherPriority.Loaded);
        if (computer is null)
        {
            _tabs.SelectedIndex = 1;
        }
    }

    public ComputerInput Read() => new()
    {
        Name = _name.Text ?? "",
        Description = _description.Text ?? "",
        Addresses = _addresses.Text ?? "",
        Port = (int)(_port.Value ?? GlideProtocol.DefaultPort),
        Column = (int)(_column.Value ?? 0),
        Row = (int)(_row.Value ?? 0),
        IsEnabled = _enabled.IsChecked == true,
        SwapControlAndCommand = _swap.IsChecked == true,
        ShareClipboard = _clipboard.IsChecked == true,
        ShareFiles = _files.IsChecked == true,
    };

    public Computer? Save()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        try
        {
            var input = Read();
            var computer = _computer is null ? ComputerService.Create(input) : ComputerService.Update(_computer.Id, input);
            _computer = computer;
            return computer;
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
            return null;
        }
    }

    private void ShowSecurity()
    {
        if (_computer is not { } computer)
        {
            return;
        }

        _fingerprint.Text = computer.HasKey ? DeviceIdentity.ShortFingerprint(computer.Fingerprint) : T("Noch unbekannt – kommt mit der ersten Verbindung", "Not known yet – comes with the first connection");
        ToolTip.SetTip(_fingerprint, computer.HasKey ? computer.Fingerprint : null);
        if (ComputerService.IsSelf(computer))
        {
            _pairing.Text = T("Dieser Computer – die anderen prüfen diesen Fingerabdruck bei jeder Verbindung.", "This computer – the others check this fingerprint on every connection.");
            return;
        }

        _pairing.Text = PairingService.PairingWith(computer.Fingerprint) is { } pairing
            ? F("Gekoppelt seit {0} · {1} auf „{2}“", "Paired since {0} · {1} on “{2}”", Ui.FormatDateTime(pairing.CreateDate), Texts.MethodName(pairing.Method), pairing.ApprovedOn)
            : PairingService.IsTrusted(computer.Fingerprint) ? T("Gekoppelt (nur auf diesem Computer)", "Paired (only on this computer)") : T("Nicht gekoppelt – die erste Verbindung fragt einmal nach.", "Not paired – the first connection asks once.");
    }

    private void ShowConnection()
    {
        if (_computer is not { } computer)
        {
            _connection.Text = "–";
            return;
        }

        var status = GlideEngine.Status;
        _connection.Text = Texts.ComputerState(computer, status);
        _connectButton.IsEnabled = !ComputerService.IsSelf(computer) && computer.IsEnabled && status.IsRunning &&
                                   PairingService.IsTrusted(computer.Fingerprint) && !status.Links.Any(link => link.ComputerId == computer.Id);
    }

    private async Task UnpairAsync()
    {
        if (_computer is not { } computer || !PairingService.IsTrusted(computer.Fingerprint))
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Kopplung entfernen?", "Remove pairing?"),
                F("„{0}“ ist danach nicht mehr gekoppelt – auf allen Computern der Cloud. Die nächste Verbindung fragt wieder nach.",
                    "“{0}” is then no longer paired – on all computers of the cloud. The next connection asks again.", computer.Name), T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            PairingService.Unpair(computer.Fingerprint);

            _message.Show(F("Die Kopplung mit „{0}“ ist entfernt.", "The pairing with “{0}” is removed.", computer.Name), InfoSeverity.Success);
            Load(ComputerService.Get(computer.Id), ComputerService.ToInput(ComputerService.Get(computer.Id) ?? computer));
            _tabs.SelectedItem = _securityTab;
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private async Task DeleteAsync()
    {
        if (_computer is not { } computer)
        {
            return;
        }

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Computer entfernen?", "Remove computer?"),
                F("„{0}“ verschwindet aus der Anordnung – auf allen Computern der Cloud – und seine Kopplung endet.",
                    "“{0}” disappears from the arrangement – on all computers of the cloud – and its pairing ends.", computer.Name), T("Entfernen", "Remove"), isDestructive: true))
        {
            return;
        }

        try
        {
            ComputerService.Delete(computer.Id);
            Closed?.Invoke(this, new FormResult(F("„{0}“ ist entfernt.", "“{0}” is removed.", computer.Name), null));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
