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
    private readonly TextBox _address = FormFields.TextBox("192.168.178.42 oder MacBook-Air.local");
    private readonly NumericUpDown _port = new() { Minimum = SettingsService.MinPort, Maximum = SettingsService.MaxPort, Value = GlideProtocol.DefaultPort, FormatString = "0", MinWidth = 140 };
    private readonly TextBox _code = FormFields.TextBox("6 Ziffern – leer: der andere Computer fragt", mono: true);
    private readonly InfoBar _message = new();
    private readonly Border _waiting = new() { IsVisible = false, Margin = new Thickness(0, 0, 0, 16) };
    private readonly SelectableTextBlock _comparison = BigCode("Vergleichscode");
    private readonly TextBlock _waitingText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _pairButton = PageLayout.Primary("link", "Koppeln");
    private readonly Button _cancelButton = PageLayout.Named(new Button { Content = new IconLabel { Icon = "x", Text = "Abbrechen" }, IsCancel = true }, "Abbrechen");
    private readonly StackPanel _fields = new();
    private CancellationTokenSource? _running;

    /// <summary>
    /// The dialog to pair a computer: its address (and port), optionally its pairing code. With <paramref name="requestNow"/> (a computer seen
    /// in the network or the arrangement: "Kopplung anfordern") it asks at once – no address to type; the fields show only if that fails.
    /// </summary>
    public PairDialog(string address = "", int port = GlideProtocol.DefaultPort, string? name = null, bool requestNow = false)
        : base("Computer koppeln", 520)
    {
        IsRequestingNow = requestNow && address.Length > 0;
        _address.Text = address;
        _port.Value = port;
        _code.MaxLength = 7;
        AutomationProperties.SetName(_address, "Adresse");
        AutomationProperties.SetName(_port, "Port");
        AutomationProperties.SetName(_code, "Kopplungscode");
        _waiting.Themed("MatCard");
        _waiting.Child = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Vergleichscode" }.Themed("MatText.Muted"),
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
            ? $"ThixGlide fragt „{name ?? address}“ ({address}), ob ihr Maus und Tastatur teilen dürft. Dort erscheint die Anfrage mit demselben Vergleichscode wie hier."
            : name is null
                ? "Die Adresse des anderen Computers – dort muss ThixGlide laufen. Mit dem Kopplungscode, den er gerade zeigt, ist er sofort gekoppelt; ohne Code fragt er einmal nach."
                : $"„{name}“ wurde im Netzwerk gefunden. Mit seinem Kopplungscode ist er sofort gekoppelt; ohne Code fragt er einmal nach.";
        _fields.Children.Add(FormFields.Field("Adresse", _address, nameof(ComputerInput.Addresses)));
        _fields.Children.Add(FormFields.Field("Port", _port, nameof(ComputerInput.Port)));
        _fields.Children.Add(FormFields.Field("Kopplungscode (optional)", _code, "Code", "Auf dem anderen Computer: Übersicht › Kopplungscode anzeigen."));
        _fields.IsVisible = !IsRequestingNow;
        _pairButton.IsVisible = !IsRequestingNow;
        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading(name is null ? "Computer koppeln" : $"„{name}“ koppeln"),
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
        _message.Show(code.Length > 0 ? "Verbinde und prüfe den Code …" : "Verbinde …", InfoSeverity.Info);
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
            _message.Show("Abgebrochen.", InfoSeverity.Info);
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
        _message.Show($"„{peer}“ fragt jetzt – bitte dort erlauben.", InfoSeverity.Info);
        _comparison.Text = comparison;
        _waitingText.Text = $"Auf „{peer}“ muss derselbe Code stehen. Steht dort ein anderer, sitzt jemand dazwischen: dann ablehnen.";
        _waiting.IsVisible = true;
    }
}

/// <summary>"Kopplungscode anzeigen": six digits for five minutes; the other computer types them in and is paired at once.</summary>
public sealed class PairingCodeDialog : GlideDialog
{
    private readonly SelectableTextBlock _code = BigCode("Kopplungscode");
    private readonly TextBlock _until = new TextBlock().Themed("MatText.Muted");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    public PairingCodeDialog()
        : base("Kopplungscode", 460)
    {
        var (code, _) = PairingService.ActiveCode ?? PairingService.StartCode();
        _code.Text = $"{code[..3]} {code[3..]}";
        var newCode = PageLayout.Button("refresh", "Neuer Code");
        newCode.Click += (_, _) =>
        {
            var (fresh, _) = PairingService.StartCode();
            _code.Text = $"{fresh[..3]} {fresh[3..]}";
            Tick();
        };
        var close = PageLayout.Named(new Button { Content = new IconLabel { Icon = "check", Text = "Fertig" }, IsCancel = true, IsDefault = true }, "Fertig");
        close.Click += (_, _) => Close();
        var addresses = string.Join(", ", ComputerService.Self().Addresses.Take(3));
        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading($"„{SettingsService.ComputerName}“ koppeln"),
                Muted($"Gib diesen Code auf dem anderen Computer unter „Computer koppeln“ ein – mit der Adresse {addresses}. Er gilt fünf Minuten und einmal."),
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
            _until.Text = "Benutzt oder abgelaufen – „Neuer Code“ zeigt einen neuen.";
            _code.Opacity = 0.4;
            return;
        }

        _code.Opacity = 1;
        var left = active.Until - AppClock.UtcNow;
        _until.Text = $"Gültig noch {(int)left.TotalMinutes}:{left.Seconds:00} Minuten.";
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
        : base("Anfrage", 500)
    {
        _request = request;
        var peer = request.Peer;
        var code = BigCode("Vergleichscode");
        code.Text = request.ComparisonCode;
        var allow = PageLayout.Primary("check", "Erlauben");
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
        var refuse = PageLayout.Named(new Button { Content = new IconLabel { Icon = "x", Text = "Ablehnen" }, IsCancel = true }, "Ablehnen");
        refuse.Click += (_, _) =>
        {
            PairingService.Refuse(_request.Id);
            Close();
        };
        var facts = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), Margin = new Thickness(0, 0, 0, 16) };
        AddFact(facts, 0, "Adresse", peer.Address);
        AddFact(facts, 1, "System", Texts.PlatformName(peer.Platform));
        AddFact(facts, 2, "Schlüssel", DeviceIdentity.ShortFingerprint(peer.Fingerprint));

        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children =
            {
                Heading($"„{peer.Name}“ möchte Maus und Tastatur teilen"),
                Muted("Erlaubst du es, sind die beiden Computer gekoppelt – mit der Cloud auf allen Computern deines Kontos. Erlaube nur, wenn auf dem anderen Bildschirm derselbe Code steht."),
                _message,
                facts,
                new TextBlock { Text = "Vergleichscode" }.Themed("MatText.Muted"),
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
