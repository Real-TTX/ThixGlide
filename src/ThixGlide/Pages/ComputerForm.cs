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
    private readonly TextBox _name = FormFields.TextBox("z. B. MacBook Air");
    private readonly TextBox _description = FormFields.TextBox("z. B. Am Schreibtisch rechts");
    private readonly CheckBox _enabled = FormFields.Check("Eingeschaltet – die Maus gleitet zu diesem Computer");
    private readonly NumericUpDown _column = new() { Minimum = -ComputerService.MaxGrid, Maximum = ComputerService.MaxGrid, FormatString = "0", MinWidth = 140 };
    private readonly NumericUpDown _row = new() { Minimum = -ComputerService.MaxGrid, Maximum = ComputerService.MaxGrid, FormatString = "0", MinWidth = 140 };
    private readonly TextBox _addresses = new() { AcceptsReturn = true, MinHeight = 76, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Watermark = "Eine Adresse pro Zeile: 192.168.178.42, MacBook-Air.local" };
    private readonly NumericUpDown _port = new() { Minimum = SettingsService.MinPort, Maximum = SettingsService.MaxPort, FormatString = "0", MinWidth = 140 };
    private readonly TextBlock _connection = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly CheckBox _swap = FormFields.Check("Strg und Cmd tauschen");
    private readonly CheckBox _clipboard = FormFields.Check("Zwischenablage mitnehmen (Text, Bilder, Dateien)");
    private readonly CheckBox _files = FormFields.Check("Dateien über den Rand ziehen");
    private readonly SelectableTextBlock _fingerprint = new();
    private readonly TextBlock _pairing = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button _unpairButton = PageLayout.Button("x-circle", "Kopplung entfernen");
    private readonly MatFormField _addressesField;
    private readonly MatFormField _portField;
    private readonly MatFormField _enabledField;
    private readonly TabItem _securityTab;
    private readonly Button _saveButton = PageLayout.Primary("save", "Speichern");
    private readonly Button _connectButton = PageLayout.Button("plug", "Verbinden");
    private readonly Button _deleteButton = PageLayout.Delete("Entfernen");
    private Computer? _computer;

    public ComputerForm()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_name, "Name");
        AutomationProperties.SetName(_addresses, "Adressen");
        AutomationProperties.SetName(_column, "Spalte");
        AutomationProperties.SetName(_row, "Zeile");
        AutomationProperties.SetName(_port, "Port");
        _fingerprint.Use(SelectableTextBlock.FontFamilyProperty, "Mat.Mono");
        _addressesField = FormFields.Field("Adressen", _addresses, nameof(ComputerInput.Addresses), "IP-Adressen oder Namen im Netzwerk – die erste, die antwortet, gilt. Adressen, die der Computer meldet, kommen dazu.");
        _portField = FormFields.Field("Port", _port, nameof(ComputerInput.Port));
        _enabledField = FormFields.Field("Zustand", _enabled, nameof(ComputerInput.IsEnabled));

        var place = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 16,
            Children =
            {
                FormFields.Field("Spalte", _column, nameof(ComputerInput.Column), "Rechts = größer"),
                FormFields.Field("Zeile", _row, nameof(ComputerInput.Row), "Unten = größer"),
            },
        };
        var general = FormFields.Column(
            FormFields.Field("Name", _name, nameof(ComputerInput.Name)),
            FormFields.Field("Beschreibung", _description, nameof(ComputerInput.Description)),
            _enabledField,
            place);
        var connection = FormFields.Column(_addressesField, _portField, FormFields.Field("Jetzt", _connection, "State"));
        var options = FormFields.Column(
            FormFields.Field("Tastatur", _swap, nameof(ComputerInput.SwapControlAndCommand),
                "Für eine Windows-Tastatur an einem Mac (oder umgekehrt): Strg wirkt dort als Cmd – Kopieren bleibt Strg+C."),
            FormFields.Field("Zwischenablage", _clipboard, nameof(ComputerInput.ShareClipboard),
                $"Kopierter Text, ein Bild oder kopierte Dateien (zusammen bis {TransferService.MaxClipboardBytes / 1_000_000} MB) gehen mit, wenn die Maus hinübergleitet, und kommen mit zurück."),
            FormFields.Field("Dateien", _files, nameof(ComputerInput.ShareFiles),
                "Dateien mit gedrückter Maustaste über den Rand ziehen: Beim Loslassen werden sie übertragen – auf den Desktop oder in den Ordner unter dem Zeiger, sonst in „Downloads“. Der Fortschritt steht unter „Übertragungen“."));
        _unpairButton.Click += async (_, _) => await UnpairAsync();
        var security = FormFields.Column(
            FormFields.Field("Fingerabdruck des Schlüssels", _fingerprint, "Fingerprint", "Derselbe Fingerabdruck steht auf dem anderen Computer unter Einstellungen › Erweitert."),
            FormFields.Field("Kopplung", _pairing, "Pairing"),
            new ActionBar { Children = { _unpairButton } });
        _securityTab = PageLayout.Tab("Sicherheit", security);
        _tabs.ItemsSource = new[] { PageLayout.Tab("Allgemein", general), PageLayout.Tab("Verbindung", connection), PageLayout.Tab("Optionen", options), _securityTab };

        _saveButton.IsDefault = true;
        _saveButton.Click += (_, _) =>
        {
            if (Save() is { } saved)
            {
                Closed?.Invoke(this, new FormResult($"„{saved.Name}“ ist gespeichert.", saved.Id));
            }
        };
        _connectButton.Click += (_, _) =>
        {
            if (_computer is { } computer)
            {
                GlideEngine.ConnectNow(computer.Id);
                _message.Show($"Verbinde mit „{computer.Name}“ …", InfoSeverity.Info);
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
        _title.Text = computer is null ? "Computer hinzufügen" : computer.Name;
        _subtitle.Text = computer is null
            ? "Nur mit seiner Adresse – gekoppelt wird er bei der ersten Verbindung (er fragt dann einmal nach). Schneller: „Computer koppeln …“ mit seinem Code."
            : isSelf ? $"Dieser Computer · {Texts.PlatformName(computer.Platform)}" : $"{Texts.PlatformName(computer.Platform)} · {Texts.CloudState(computer.SyncState)}";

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

        _fingerprint.Text = computer.HasKey ? DeviceIdentity.ShortFingerprint(computer.Fingerprint) : "Noch unbekannt – kommt mit der ersten Verbindung";
        ToolTip.SetTip(_fingerprint, computer.HasKey ? computer.Fingerprint : null);
        if (ComputerService.IsSelf(computer))
        {
            _pairing.Text = "Dieser Computer – die anderen prüfen diesen Fingerabdruck bei jeder Verbindung.";
            return;
        }

        _pairing.Text = PairingService.PairingWith(computer.Fingerprint) is { } pairing
            ? $"Gekoppelt seit {Ui.FormatDateTime(pairing.CreateDate)} · {Texts.MethodName(pairing.Method)} auf „{pairing.ApprovedOn}“"
            : PairingService.IsTrusted(computer.Fingerprint) ? "Gekoppelt (nur auf diesem Computer)" : "Nicht gekoppelt – die erste Verbindung fragt einmal nach.";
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

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Kopplung entfernen?",
                $"„{computer.Name}“ ist danach nicht mehr gekoppelt – auf allen Computern der Cloud. Die nächste Verbindung fragt wieder nach.", "Entfernen", isDestructive: true))
        {
            return;
        }

        try
        {
            PairingService.Unpair(computer.Fingerprint);

            _message.Show($"Die Kopplung mit „{computer.Name}“ ist entfernt.", InfoSeverity.Success);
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

        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), "Computer entfernen?",
                $"„{computer.Name}“ verschwindet aus der Anordnung – auf allen Computern der Cloud – und seine Kopplung endet.", "Entfernen", isDestructive: true))
        {
            return;
        }

        try
        {
            ComputerService.Delete(computer.Id);
            Closed?.Invoke(this, new FormResult($"„{computer.Name}“ ist entfernt.", null));
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }
}
