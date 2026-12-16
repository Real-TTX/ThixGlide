using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Dialogs;

/// <summary>The frame of ThixGlide's small dialogs: a heading, a text, the content, the actions (positive to negative); Esc cancels.</summary>
public abstract class GlideDialog : MatWindow
{
    protected GlideDialog(string title, double width = 480)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        this.Use(BackgroundProperty, "Mat.Surface");
    }

    protected static TextBlock Heading(string text) =>
        new() { Text = text, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };

    protected static TextBlock Muted(string text) =>
        new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }.Use(TextBlock.ForegroundProperty, "Mat.TextMuted");

    /// <summary>A code in big digits (pairing code, comparison code).</summary>
    protected static SelectableTextBlock BigCode(string name) => new SelectableTextBlock
    {
        FontSize = MatTokens.Type.Fs3xl,
        FontWeight = FontWeight.SemiBold,
        LetterSpacing = 4,
        HorizontalAlignment = HorizontalAlignment.Left,
    }.Use(SelectableTextBlock.FontFamilyProperty, "Mat.Mono").Use(SelectableTextBlock.ForegroundProperty, "Mat.AccentText").Named(name);

    /// <summary>Shows the dialog over its owner, or alone in the middle of the screen when ThixGlide has no window open (tray).</summary>
    public async Task ShowOverAsync(Window? owner)
    {
        if (owner is { IsVisible: true })
        {
            await ShowDialog(owner);
            return;
        }

        var closed = new TaskCompletionSource();
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        Closed += (_, _) => closed.TrySetResult();
        Show();
        Activate();
        await closed.Task;
    }
}

internal static class DialogExtensions
{
    public static T Named<T>(this T control, string name) where T : Control
    {
        AutomationProperties.SetName(control, name);
        return control;
    }
}

/// <summary>
/// "Computer koppeln": the address of the other computer (or one found in the network), its port and – optionally – the pairing code it shows.
/// With the code it is paired at once; without, the other computer asks its person, and both show the same comparison code meanwhile.
/// </summary>
public sealed class PairDialog : GlideDialog
{
    private readonly TextBox _address = FormFields.TextBox(T("192.168.178.42 oder MacBook-Air.local", "192.168.178.42 or MacBook-Air.local"));
    private readonly NumericUpDown _port = new() { Minimum = SettingsService.MinPort, Maximum = SettingsService.MaxPort, Value = GlideProtocol.DefaultPort, FormatString = "0", MinWidth = 140 };
    private readonly TextBox _code = FormFields.TextBox(T("6 Ziffern – leer: der andere Computer fragt", "6 digits – empty: the other computer asks"), mono: true);
    private readonly InfoBar _message = new();
    private readonly Border _waiting = new() { IsVisible = false, Margin = new Thickness(0, 0, 0, 16) };
    private readonly SelectableTextBlock _comparison = BigCode(T("Vergleichscode", "Comparison code"));
    private readonly TextBlock _waitingText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _pairButton = PageLayout.Primary("link", T("Koppeln", "Pair"));
    private readonly Button _cancelButton = PageLayout.Named(new Button { Content = new IconLabel { Icon = "x", Text = T("Abbrechen", "Cancel") }, IsCancel = true }, T("Abbrechen", "Cancel"));
    private readonly StackPanel _fields = new();
    private CancellationTokenSource? _running;

    /// <summary>
    /// The dialog to pair a computer: its address (and port), optionally its pairing code. With <paramref name="requestNow"/> (a computer seen
    /// in the network or the arrangement: "Kopplung anfordern") it asks at once – no address to type; the fields show only if that fails.
    /// </summary>
    public PairDialog(string address = "", int port = GlideProtocol.DefaultPort, string? name = null, bool requestNow = false)
        : base(T("Computer koppeln", "Pair a computer"), 520)
    {
        IsRequestingNow = requestNow && address.Length > 0;
        _address.Text = address;
        _port.Value = port;
        _code.MaxLength = 7;
        AutomationProperties.SetName(_address, T("Adresse", "Address"));
        AutomationProperties.SetName(_port, "Port");
        AutomationProperties.SetName(_code, T("Kopplungscode", "Pairing code"));
        _waiting.Themed("MatCard");
        _waiting.Child = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = T("Vergleichscode", "Comparison code") }.Themed("MatText.Muted"),
                _comparison,
                _waitingText,
            },
        };

        _pairButton.IsDefault = true;
        _pairButton.Click += async (_, _) => await PairAsync();
        _cancelButton.Click += (_, _) =>
        {
            if (_running is { } running)
            {
                running.Cancel();
                return;
            }

            Close();
        };

        var intro = IsRequestingNow
            ? F("ThixGlide fragt „{0}“ ({1}), ob ihr Maus und Tastatur teilen dürft. Dort erscheint die Anfrage mit demselben Vergleichscode wie hier.",
                "ThixGlide asks “{0}” ({1}) whether you may share mouse and keyboard. The request appears there with the same comparison code as here.", name ?? address, address)
            : name is null
                ? T("Die Adresse des anderen Computers – dort muss ThixGlide laufen. Mit dem Kopplungscode, den er gerade zeigt, ist er sofort gekoppelt; ohne Code fragt er einmal nach.",
                    "The address of the other computer – ThixGlide must run there. With the pairing code it shows right now it is paired at once; without a code it asks once.")
                : F("„{0}“ wurde im Netzwerk gefunden. Mit seinem Kopplungscode ist er sofort gekoppelt; ohne Code fragt er einmal nach.",
                    "“{0}” was found in the network. With its pairing code it is paired at once; without a code it asks once.", name);
        _fields.Children.Add(FormFields.Field(T("Adresse", "Address"), _address, nameof(ComputerInput.Addresses)));
        _fields.Children.Add(FormFields.Field("Port", _port, nameof(ComputerInput.Port)));
        _fields.Children.Add(FormFields.Field(T("Kopplungscode (optional)", "Pairing code (optional)"), _code, "Code", T("Auf dem anderen Computer: Übersicht › Kopplungscode anzeigen.", "On the other computer: Overview › Show pairing code.")));
        _fields.IsVisible = !IsRequestingNow;
        _pairButton.IsVisible = !IsRequestingNow;
        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading(name is null ? T("Computer koppeln", "Pair a computer") : F("„{0}“ koppeln", "Pair “{0}”", name)),
                Muted(intro),
                _message,
                _fields,
                _waiting,
                new ActionBar { Margin = new Thickness(0, 6, 0, 0), Children = { _pairButton, _cancelButton } },
            },
        };
        Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            if (IsRequestingNow)
            {
                await PairAsync();
                return;
            }

            (_address.Text?.Length > 0 ? _code : _address).Focus();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>The computer that was paired (null: cancelled).</summary>
    public Computer? Result { get; private set; }

    /// <summary>The dialog asks at once (no address to type).</summary>
    public bool IsRequestingNow { get; }

    /// <summary>Address, port and code are shown (asking at once: only after it did not work).</summary>
    public bool AreFieldsShown => _fields.IsVisible;

    public TextBox AddressBox => _address;

    public TextBox CodeBox => _code;

    public InfoBar Message => _message;

    public Button PairButton => _pairButton;

    public string ComparisonCode => _comparison.Text ?? "";

    public async Task PairAsync()
    {
        FormErrors.ShowError(this, null, "");
        _message.Hide();
        _pairButton.IsEnabled = false;
        _address.IsEnabled = _port.IsEnabled = _code.IsEnabled = false;
        _running = new CancellationTokenSource();
        var code = (_code.Text ?? "").Trim();
        _message.Show(code.Length > 0 ? T("Verbinde und prüfe den Code …", "Connecting and checking the code …") : T("Verbinde …", "Connecting …"), InfoSeverity.Info);
        try
        {
            Result = await GlideEngine.PairAsync(_address.Text ?? "", (int)(_port.Value ?? GlideProtocol.DefaultPort), code.Length > 0 ? code : null,
                (peer, comparison) => Ui.Post(() => ShowWaiting(peer, comparison)), _running.Token);
            Close();
        }
        catch (BusinessException exception)
        {
            _waiting.IsVisible = false;
            _message.Hide();
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }
        catch (OperationCanceledException)
        {
            _waiting.IsVisible = false;
            _message.Show(T("Abgebrochen.", "Canceled."), InfoSeverity.Info);
        }
        finally
        {
            _running?.Dispose();
            _running = null;
            _pairButton.IsEnabled = true;
            _address.IsEnabled = _port.IsEnabled = _code.IsEnabled = true;

            // asked at once and it did not work (refused, not reachable, cancelled): address and code to try again
            _fields.IsVisible = _pairButton.IsVisible = true;
        }
    }

    internal void ShowWaiting(string peer, string comparison)
    {
        _message.Show(F("„{0}“ fragt jetzt – bitte dort erlauben.", "“{0}” is asking now – please allow it there.", peer), InfoSeverity.Info);
        _comparison.Text = comparison;
        _waitingText.Text = F("Auf „{0}“ muss derselbe Code stehen. Steht dort ein anderer, sitzt jemand dazwischen: dann ablehnen.",
            "“{0}” must show the same code. If it shows another one, someone is in between: then refuse.", peer);
        _waiting.IsVisible = true;
    }
}

/// <summary>"Kopplungscode anzeigen": six digits for five minutes; the other computer types them in and is paired at once.</summary>
public sealed class PairingCodeDialog : GlideDialog
{
    private readonly SelectableTextBlock _code = BigCode(T("Kopplungscode", "Pairing code"));
    private readonly TextBlock _until = new TextBlock().Themed("MatText.Muted");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public PairingCodeDialog()
        : base(T("Kopplungscode", "Pairing code"), 460)
    {
        var (code, _) = PairingService.ActiveCode ?? PairingService.StartCode();
        _code.Text = $"{code[..3]} {code[3..]}";
        var newCode = PageLayout.Button("refresh", T("Neuer Code", "New code"));
        newCode.Click += (_, _) =>
        {
            var (fresh, _) = PairingService.StartCode();
            _code.Text = $"{fresh[..3]} {fresh[3..]}";
            Tick();
        };
        var close = PageLayout.Named(new Button { Content = new IconLabel { Icon = "check", Text = T("Fertig", "Done") }, IsCancel = true, IsDefault = true }, T("Fertig", "Done"));
        close.Click += (_, _) => Close();
        var addresses = string.Join(", ", ComputerService.Self().Addresses.Take(3));
        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading(F("„{0}“ koppeln", "Pair “{0}”", SettingsService.ComputerName)),
                Muted(F("Gib diesen Code auf dem anderen Computer unter „Computer koppeln“ ein – mit der Adresse {0}. Er gilt fünf Minuten und einmal.",
                    "Enter this code on the other computer under “Pair a computer” – with the address {0}. It is valid for five minutes and once.", addresses)),
                _code,
                _until,
                new ActionBar { Margin = new Thickness(0, 20, 0, 0), Children = { close, newCode } },
            },
        };
        _timer.Tick += (_, _) => Tick();
        PairingService.CodeChanged += OnCodeChanged;
        Opened += (_, _) =>
        {
            Tick();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            PairingService.CodeChanged -= OnCodeChanged;
        };
    }

    public string Code => (_code.Text ?? "").Replace(" ", "", StringComparison.Ordinal);

    private void OnCodeChanged(object? sender, EventArgs e) => Ui.Post(Tick);

    private void Tick()
    {
        if (PairingService.ActiveCode is not { } active)
        {
            _until.Text = T("Benutzt oder abgelaufen – „Neuer Code“ zeigt einen neuen.", "Used or expired – “New code” shows a new one.");
            _code.Opacity = 0.4;
            return;
        }

        _code.Opacity = 1;
        var left = active.Until - AppClock.UtcNow;
        _until.Text = F("Gültig noch {0}:{1:00} Minuten.", "Valid for {0}:{1:00} more minutes.", (int)left.TotalMinutes, left.Seconds);
    }
}

/// <summary>
/// A computer asks to connect: its name, address, system and key, and the comparison code – the other screen shows the same digits. "Erlauben"
/// pairs it (with the cloud on every computer of the account), "Ablehnen" says no.
/// </summary>
public sealed class PairingRequestDialog : GlideDialog
{
    private readonly PairingRequest _request;
    private readonly InfoBar _message = new();

    public PairingRequestDialog(PairingRequest request)
        : base(T("Anfrage", "Request"), 500)
    {
        _request = request;
        var peer = request.Peer;
        var code = BigCode(T("Vergleichscode", "Comparison code"));
        code.Text = request.ComparisonCode;
        var allow = PageLayout.Primary("check", T("Erlauben", "Allow"));
        allow.Click += (_, _) =>
        {
            try
            {
                PairingService.Approve(_request.Id);
                Answered = true;
                Close();
            }
            catch (BusinessException exception)
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        };
        var refuse = PageLayout.Named(new Button { Content = new IconLabel { Icon = "x", Text = T("Ablehnen", "Refuse") }, IsCancel = true }, T("Ablehnen", "Refuse"));
        refuse.Click += (_, _) =>
        {
            PairingService.Refuse(_request.Id);
            Close();
        };
        var facts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), Margin = new Thickness(0, 0, 0, 16) };
        AddFact(facts, 0, T("Adresse", "Address"), peer.Address);
        AddFact(facts, 1, "System", Texts.PlatformName(peer.Platform));
        AddFact(facts, 2, T("Schlüssel", "Key"), DeviceIdentity.ShortFingerprint(peer.Fingerprint));

        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading(F("„{0}“ möchte Maus und Tastatur teilen", "“{0}” wants to share mouse and keyboard", peer.Name)),
                Muted(T("Erlaubst du es, sind die beiden Computer gekoppelt – mit der Cloud auf allen Computern deines Kontos. Erlaube nur, wenn auf dem anderen Bildschirm derselbe Code steht.",
                    "If you allow it, the two computers are paired – with the cloud on all computers of your account. Only allow it when the other screen shows the same code.")),
                _message,
                facts,
                new TextBlock { Text = T("Vergleichscode", "Comparison code") }.Themed("MatText.Muted"),
                code,
                new ActionBar { Margin = new Thickness(0, 20, 0, 0), Children = { allow, refuse } },
            },
        };
        PairingService.RequestEnded += OnEnded;
        Closed += (_, _) => PairingService.RequestEnded -= OnEnded;
        Opened += (_, _) => refuse.Focus();
    }

    public Guid RequestId => _request.Id;

    /// <summary>"Erlauben" was pressed.</summary>
    public bool Answered { get; private set; }

    private void OnEnded(object? sender, Guid id)
    {
        if (id == _request.Id && !Answered)
        {
            Ui.Post(Close);
        }
    }

    private static void AddFact(Grid grid, int row, string label, string value)
    {
        var name = new TextBlock { Text = label, Margin = new Thickness(0, 3, 20, 3) }.Themed("MatText.Muted");
        var text = new SelectableTextBlock { Text = value, Margin = new Thickness(0, 3) };
        Grid.SetRow(name, row);
        Grid.SetRow(text, row);
        Grid.SetColumn(text, 1);
        grid.Children.Add(name);
        grid.Children.Add(text);
    }
}
