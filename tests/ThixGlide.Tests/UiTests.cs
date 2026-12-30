using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Pages;
using static ThixGlide.Tests.UiLoop;

[assembly: AvaloniaTestApplication(typeof(ThixGlide.Tests.UiTestApp))]

namespace ThixGlide.Tests;

/// <summary>
/// The real app (App.axaml, themes, pages) rendered headless with Skia: real pixels, no screen needed. Avalonia.Headless makes an app per test and takes it
/// down after it: the fonts first, then what still waits on the dispatcher. An error of that late work ended the take-down halfway – Avalonia stayed in the
/// services of that test, and every UI test after it got its disposed fonts ("The given key 'fonts:SystemFonts' was not present"). So a test closes its windows
/// (<see cref="CloseWindows"/>, by <see cref="TestData"/>), and an error on the dispatcher is collected instead of thrown out of it.
/// </summary>
public static class UiTestApp
{
    private static readonly List<Window> Windows = [];
    private static readonly System.Collections.Concurrent.ConcurrentQueue<Exception> Errors = new();
    private static Thread? _appThread;

    static UiTestApp()
    {
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => Windows.Add(window));
        Window.WindowClosedEvent.AddClassHandler<Window>((window, _) => Windows.Remove(window));
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithLoop()
            .AfterPlatformServicesSetup(_ => SynchronizationContext.SetSynchronizationContext(null)) // never the one of a test before
            .AfterSetup(_ =>
            {
                _appThread = Thread.CurrentThread;
                Windows.Clear();
                Dispatcher.UIThread.UnhandledException += (_, args) =>
                {
                    Errors.Enqueue(args.Exception);
                    args.Handled = true;
                };
            });

    /// <summary>
    /// What a test before left running in the background may ask for the UI thread just while Avalonia sets up the next app. Until that one has a platform, the
    /// answer is a dispatcher without a loop, and the whole test has it: no timer fires, and what waits fails (PlatformNotSupportedException). So a platform on
    /// such a dispatcher is thrown away, with all that already held on to it, and set up anew.
    /// </summary>
    private static AppBuilder WithLoop(this AppBuilder builder)
    {
        var setUp = builder.WindowingSubsystemInitializer!;
        return builder.UseWindowingSubsystem(() =>
        {
            for (var attempt = 0; attempt < 100; attempt++) // the second one does it, unless something asks without a break
            {
                var scope = EnterScope(null);
                setUp();
                if (Dispatcher.UIThread.SupportsRunLoops)
                {
                    return;
                }

                scope.Dispose();
                ResetBeforeUnitTests(null);
            }

            throw new InvalidOperationException("Something asks for the UI thread without a break while the app of a test is set up");
        }, builder.WindowingSubsystemName!);
    }

    // Avalonia.Headless does the same before every test; there is no public way to it.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern IDisposable EnterScope(AvaloniaLocator? locator);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern void ResetBeforeUnitTests(Dispatcher? dispatcher);

    /// <summary>Closes what a UI test left open and runs what that leaves on the dispatcher (nothing to do in the other tests).</summary>
    internal static void CloseWindows()
    {
        if (Application.Current is null)
        {
            Windows.Clear(); // no UI test: the app of the last one is gone, and its windows with it
            return;
        }

        foreach (var window in Windows.ToList())
        {
            if (window is MainWindow main)
            {
                main.IsExiting = true;
            }

            window.Close();
        }

        Windows.Clear();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// A test begins. Avalonia reports a UI test as done before it takes its app down, and meanwhile every thread counts as the UI thread: the next test
    /// drew the pages of that app at the same time ("Call from invalid thread"). So a test waits until the app is gone, and what failed until then is not its
    /// own (that work had no data and no fonts any more). A UI test runs on the thread of the app and has its own.
    /// </summary>
    internal static void BeginTest()
    {
        if (Thread.CurrentThread != _appThread && !SpinWait.SpinUntil(() => Application.Current is null, TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException("The app of the UI test before is still there");
        }

        Errors.Clear();
    }

    /// <summary>An error on the dispatcher fails the test it belongs to.</summary>
    internal static void ThrowErrors()
    {
        var errors = Errors.ToList();
        Errors.Clear();
        if (errors.Count > 0)
        {
            throw new AggregateException("Errors on the dispatcher during the test", errors);
        }
    }
}

/// <summary>
/// The main window driven like a person would (the arrangement, a computer added and edited with its errors at their fields, a pairing removed,
/// the dialogs of pairing, the settings of sharing, the sections and their keys) and screenshots of every page in light and dark (set
/// THIXGLIDE_SCREENSHOTS to a folder to keep them; docs/images has the ones of the README, from the snapshot command).
/// </summary>
public sealed class UiTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXGLIDE_SCREENSHOTS");

    [Fact]
    public async Task Work_that_fails_after_a_UI_test_leaves_the_next_one_its_fonts()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(UiTestApp).Assembly);
        await session.Dispatch(() =>
        {
            new Window().Show();
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("late"), DispatcherPriority.Background);
        }, CancellationToken.None);
        await session.Dispatch(() => new Window().Show(), CancellationToken.None);
    }

    [Fact]
    public async Task The_next_test_begins_only_when_the_app_of_a_UI_test_is_down()
    {
        using (new TestData())
        {
            // the first one of a run takes longer than the late work below
        }

        using var late = new ManualResetEventSlim();
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(UiTestApp).Assembly);
        await session.Dispatch(() => Dispatcher.UIThread.Post(() =>
        {
            Thread.Sleep(300);
            late.Set();
        }, DispatcherPriority.Background), CancellationToken.None);

        using var data = new TestData();
        Assert.True(late.IsSet);
        Assert.Null(Application.Current);
    }

    [AvaloniaFact]
    public void Anwendung_ins_Tray_minimieren_turned_off_takes_the_tray_icon_away_and_closing_ends_ThixGlide()
    {
        using var data = new TestData();
        var icon = new Avalonia.Controls.TrayIcon();
        Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, [icon]);
        var window = Open();
        var exits = 0;
        window.ExitRequested += (_, _) => exits++;
        try
        {
            // on by default (the mouse glides only while ThixGlide runs): the icon is there, the X only hides
            Assert.True(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.CloseToTrayOrExit();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(0, exits);

            // turned off in Einstellungen › Allgemein: no icon, the X ends ThixGlide instead of hiding into a tray that is not there
            window.ShowFromTray();
            window.ShowSettings();
            Settle(window);
            var page = window.SettingsPage;
            Assert.True(page.TraySwitch.IsChecked);
            Assert.Contains("Schließen beendet ThixGlide", page.TrayRow.Description);
            page.TraySwitch.IsChecked = false;
            Settle(window);
            Assert.False(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.False(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.Equal(1, exits);
            Assert.True(window.IsVisible);

            // on again: the icon comes back, the X hides
            page.TraySwitch.IsChecked = true;
            Settle(window);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(1, exits);
        }
        finally
        {
            Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, []);
            icon.Dispose();
        }
    }

    [AvaloniaFact]
    public void The_overview_shows_where_the_mouse_is_and_the_arrangement_moves_a_computer()
    {
        using var data = new TestData();
        SampleData.Create();
        var window = Open();
        var overview = window.OverviewPage;
        overview.StatusOverride = SampleData.Status();
        overview.Refresh();
        Settle(window);

        Assert.Equal(4, overview.Arrangement.Tiles.Count);
        var texts = TextsOf(overview);
        Assert.Contains("MacBook Air", texts);
        Assert.Contains("Strg+Alt+Esc holt sie zurück", texts);
        Assert.True(overview.HomeButton.IsVisible);
        Save(window, "overview");

        // a tile shows its state as a symbol in the corner; the words and the details are in its tooltip (they did not fit into the tile)
        var macBook = overview.Arrangement.Tiles.First(tile => tile.Computer.Id == SampleData.MacBookId).Tile;
        Assert.DoesNotContain("Maus ist hier", TextsOf(macBook));
        Assert.Equal("MacBook Air, Maus ist hier", Avalonia.Automation.AutomationProperties.GetName(macBook));
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(macBook).OfType<MatDesktop.MatIcon>(), icon => icon.Icon == "check-circle");
        var tip = Assert.IsAssignableFrom<Visual>(ToolTip.GetTip(macBook));
        Assert.Contains("Maus ist hier", TextsOf(tip));
        Assert.Contains("macOS · 192.168.178.42", TextsOf(tip));
        Assert.Contains("Antwortzeit 3 ms", TextsOf(tip));
        Assert.Contains("Geht mit: Zwischenablage, Dateien", TextsOf(tip));
        var livingRoom = overview.Arrangement.Tiles.First(tile => tile.Computer.Id == SampleData.LivingRoomId).Tile;
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(livingRoom).OfType<MatDesktop.MatIcon>(), icon => icon.Icon == "power");

        // pausing: the button pauses the engine; paused, the page says so and the button goes on
        Assert.True(overview.PauseButton.IsVisible);
        Assert.Equal("Pausieren", Avalonia.Automation.AutomationProperties.GetName(overview.PauseButton));
        Click(overview.PauseButton);
        Assert.True(GlideEngine.IsPaused);
        GlideEngine.SetPaused(false);
        overview.StatusOverride = SampleData.Status(GlideMode.Local) with { IsPaused = true };
        overview.Refresh();
        Settle(window);
        Assert.Equal("Fortsetzen", Avalonia.Automation.AutomationProperties.GetName(overview.PauseButton));
        Assert.Contains("Pausiert – nichts gleitet", TextsOf(overview));
        var me = ComputerService.Self();
        var selfTile = overview.Arrangement.Tiles.First(tile => tile.Computer.Id == me.Id).Tile;
        Assert.Contains(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(selfTile).OfType<MatDesktop.MatIcon>(), icon => icon.Icon == "pause");
        overview.StatusOverride = SampleData.Status();
        overview.Refresh();
        Settle(window);

        // drag: the Surface to the right of the MacBook
        var surface = overview.Arrangement.Tiles.First(tile => tile.Computer.Id == SampleData.SurfaceId).Tile;
        var start = surface.TranslatePoint(new Point(40, 40), window)!.Value;
        var macTile = overview.Arrangement.Tiles.First(tile => tile.Computer.Id == SampleData.MacBookId).Tile;
        var target = macTile.TranslatePoint(new Point(40 + ArrangementView.TileWidth + ArrangementView.Gap, 40), window)!.Value;
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Point(20, 0));
        window.MouseMove(target);
        window.MouseUp(target, MouseButton.Left);
        Settle(window);
        var moved = ComputerService.Get(SampleData.SurfaceId)!;
        var self = ComputerService.Self();
        Assert.Equal((self.Column + 2, self.Row), (moved.Column, moved.Row));

        // a computer in the network that is not paired yet: "Kopplung anfordern" asks at once (no address to type), "Mit Code …" – also on a right click
        SampleData.AnnounceFound();
        Settle(window);
        Assert.Contains("Büro-Laptop", TextsOf(overview.Found));
        var foundButtons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(overview.Found).OfType<Button>()
            .Select(button => Avalonia.Automation.AutomationProperties.GetName(button)).ToList();
        Assert.Equal(["Kopplung anfordern", "Mit Code …"], foundButtons);
        var foundRow = Assert.IsType<DockPanel>(Assert.Single(overview.Found.Children));
        Assert.Equal(["Kopplung anfordern", "Mit Kopplungscode koppeln …"], foundRow.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header as string));

        // the context menu of a tile: a computer not paired yet can be asked, this one shows its code, a paired one only opens
        string[] MenuOf(Guid id) => overview.Arrangement.Tiles.First(tile => tile.Computer.Id == id).Tile.ContextMenu!.Items.OfType<MenuItem>()
            .Where(item => item.IsEnabled).Select(item => item.Header as string ?? "").ToArray();
        Assert.Equal(["Kopplung anfordern", "Mit Kopplungscode koppeln …", "Öffnen"], MenuOf(SampleData.LivingRoomId));
        Assert.Equal(["Kopplungscode anzeigen", "Öffnen"], MenuOf(self.Id));
        Assert.Equal(["Öffnen"], MenuOf(SampleData.MacBookId));

        // sharing off: the page says so and the button says "einschalten"
        Click(overview.SharingButton);
        Settle(window);
        Assert.False(SettingsService.Get().IsSharingEnabled);
        Assert.Contains("Teilen ist ausgeschaltet: ThixGlide verbindet sich mit niemandem.", TextsOf(overview.Message));
        Assert.Equal("Teilen einschalten", Avalonia.Automation.AutomationProperties.GetName(overview.SharingButton));
        Assert.False(overview.PairButton.IsEnabled);
        window.Close();
    }

    [AvaloniaFact]
    public void A_computer_is_added_by_its_address_edited_with_errors_at_their_fields_and_removed()
    {
        using var data = new TestData();
        var window = Open();
        window.ShowComputers();
        Settle(window);
        var page = window.ComputersPage;
        Assert.Single(page.Computers); // this computer
        Click(page.NewButton);
        Settle(window);
        var form = page.Form;
        Assert.True(form.AddressesField.IsEffectivelyVisible);
        Assert.False(form.SecurityTab.IsVisible); // no key yet

        // no address: the error at its field
        form.AddressesBox.Text = "";
        Click(form.SaveButton);
        Settle(window);
        Assert.Equal("Bitte die Adresse des Computers angeben (IP-Adresse oder Name im Netzwerk).", FieldError(form, nameof(ComputerInput.Addresses)));

        form.AddressesBox.Text = "192.168.178.42";
        form.NameBox.Text = "MacBook Air";
        Click(form.SaveButton);
        Settle(window);
        Assert.Contains("„MacBook Air“ ist gespeichert.", TextsOf(page.Message));
        var mac = page.Computers.Single(computer => computer.Name == "MacBook Air");
        Assert.Equal(1, mac.Column);

        // edited: onto the place of this computer – refused at the field of the column
        page.ShowEdit(mac);
        Settle(window);
        form.ColumnBox.Value = 0;
        Click(form.SaveButton);
        Settle(window);
        Assert.StartsWith("An dieser Stelle steht schon", FieldError(form, nameof(ComputerInput.Column)));
        form.ColumnBox.Value = -1;
        form.SwapBox.IsChecked = true;
        Click(form.SaveButton);
        Settle(window);
        Assert.Equal((-1, true), (ComputerService.Get(mac.Id)!.Column, ComputerService.Get(mac.Id)!.SwapControlAndCommand));

        // this computer: no addresses to type, no removal
        page.ShowEdit(ComputerService.Self());
        Settle(window);
        Assert.False(form.AddressesField.IsVisible);
        Assert.False(form.DeleteButton.IsVisible);
        Save(window, "computer-self");
        page.ShowList();
        Settle(window);

        // filter: not paired
        page.Toolbar.FilterIndex = 3;
        Settle(window);
        Assert.Single(page.Table.Items);
        page.Toolbar.FilterIndex = 0;
        Settle(window);
        Assert.Equal(2, page.Table.Items.Count);
        window.Close();
    }

    [AvaloniaFact]
    public void The_pairings_list_shows_who_trusts_whom_and_its_page_tells_how()
    {
        using var data = new TestData();
        SampleData.Create();
        var window = Open();
        window.ShowPairings();
        Settle(window);
        var page = window.PairingsPage;
        Assert.Equal(2, page.Table.Items.Count);
        Assert.Contains("Kopplungscode", TextsOf(page));
        Assert.Contains("Anfrage erlaubt", TextsOf(page));
        Save(window, "pairings");

        page.ShowDetails(page.Pairings.First(pairing => pairing.Method == PairingMethod.Code));
        Settle(window);
        Assert.Contains("Mit dem Kopplungscode bestätigt", TextsOf(page.Details));
        Assert.Contains("Surface", TextsOf(page.Details));
        Assert.True(page.Details.DeleteButton.IsEnabled);
        Save(window, "pairing");
        window.Close();
    }

    [AvaloniaFact]
    public void The_transfers_list_shows_what_went_where_and_how_far_and_clears_the_finished_ones()
    {
        using var data = new TestData();
        SampleData.Create();
        var window = Open();
        window.KeyPressQwerty(PhysicalKey.Digit4, CommandModifier);
        Settle(window);
        var page = Assert.IsType<TransfersPage>(window.CurrentPage);
        Assert.Equal(5, page.Table.Items.Count);
        var texts = TextsOf(page);
        Assert.Contains("von MacBook Air · auf den Desktop", texts);
        Assert.Contains("von Surface · in „Projekte“", texts);
        Assert.Contains("an MacBook Air", texts);
        Assert.Contains("Bild aus der Zwischenablage", texts);
        Assert.Contains("48 Dateien (Urlaub 2026 …)", texts);
        Assert.Contains("Fehler: „Surface“ antwortet nicht mehr.", texts);
        Assert.Contains(texts, text => text == "45 % · 80,0 MB von 178 MB");
        Assert.Contains("5 Übertragungen · 1 laufen", texts);
        Save(window, "transfers");

        // the filter: those with an error
        page.Toolbar.FilterIndex = 4;
        Settle(window);
        Assert.Single(page.Table.Items);
        page.Toolbar.FilterIndex = 0;
        Settle(window);

        // a clipboard image has no folder to show; the running one can be stopped
        page.Table.SelectedItem = page.Transfers.First(transfer => transfer.Kind == TransferKind.ClipboardImage);
        Settle(window);
        Assert.False(page.RevealButton.IsEnabled);
        Assert.False(page.CancelButton.IsEnabled);
        page.Table.SelectedItem = page.Transfers.First(transfer => transfer.State == TransferState.Running);
        Settle(window);
        Assert.True(page.CancelButton.IsEnabled);

        // the finished ones go from the list (the files stay): the running one is left
        Click(page.ClearButton);
        Settle(window);
        Assert.Equal(TransferState.Running, Assert.IsType<TransferInfo>(Assert.Single(page.Table.Items)).State);
        window.Close();
    }

    [AvaloniaFact]
    public void The_dialogs_of_pairing_check_their_fields_show_the_code_and_answer_a_request()
    {
        using var data = new TestData();
        SampleData.Create();

        // a wrong code is refused at its field before anything connects
        var pair = new Dialogs.PairDialog("192.168.178.61");
        pair.Show();
        Settle(pair);
        pair.CodeBox.Text = "12";
        Wait(pair, pair.PairAsync());
        Assert.Equal("Der Kopplungscode hat sechs Ziffern.", FieldError(pair, "Code"));
        pair.ShowWaiting("Büro-Laptop", "482 913");
        Settle(pair);
        Assert.Equal("482 913", pair.ComparisonCode);
        pair.Close();

        // "Kopplung anfordern": asks at once without the fields; when that does not work, address and code are there to try again
        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var request = new Dialogs.PairDialog("127.0.0.1", closedPort, "Büro-Laptop", requestNow: true);
        Assert.True(request.IsRequestingNow);
        Assert.False(request.AreFieldsShown || request.PairButton.IsVisible);
        request.Show();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!request.PairButton.IsVisible && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            Settle(request);
        }

        Assert.True(request.AreFieldsShown);
        Assert.Contains("nicht erreichbar", FieldError(request, "Addresses"));
        Assert.Equal("127.0.0.1", request.AddressBox.Text);
        request.Close();

        // the pairing code: six digits, valid five minutes
        var code = new Dialogs.PairingCodeDialog();
        code.Show();
        Settle(code);
        Assert.Matches(@"^\d{6}$", code.Code);
        Assert.Equal(code.Code, PairingService.ActiveCode!.Value.Code);
        code.Close();

        // a request: "Erlauben" pairs the computer
        var asked = PairingService.Decide(new Core.Network.IncomingCaller(SampleData.Request().Peer, "482 913", null, new byte[32]));
        Assert.Equal(Core.Network.VerdictOutcome.Waiting, asked.Verdict.Outcome);
        var pending = Assert.Single(PairingService.PendingRequests);
        var dialog = new Dialogs.PairingRequestDialog(pending);
        dialog.Show();
        Settle(dialog);
        Assert.Contains("„Büro-Laptop“ möchte Maus und Tastatur teilen", TextsOf(dialog));
        Assert.Contains("482 913", TextsOf(dialog).Concat(SelectableTextsOf(dialog)));
        var allow = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(dialog).OfType<Button>()
            .First(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Erlauben");
        Click(allow);
        Settle(dialog);
        Assert.True(dialog.Answered);
        Assert.Equal(Core.Network.VerdictOutcome.Accepted, asked.Later!.Result.Outcome);
        Assert.True(PairingService.IsTrusted(pending.Peer.Fingerprint));
    }

    [AvaloniaFact]
    public void The_settings_of_sharing_apply_at_once_and_say_what_is_wrong()
    {
        using var data = new TestData();
        var window = Open();
        window.ShowSettings(SettingsPage.SharingTab);
        Settle(window);
        var page = window.SettingsPage;
        page.FindControl<ToggleSwitch>("RequestsSwitch")!.IsChecked = false;
        page.FindControl<NumericUpDown>("CornerBox")!.Value = 20;
        Settle(window);
        Assert.False(SettingsService.Get().AcceptRequests);
        Assert.Equal(20, SettingsService.Get().CornerSize);
        page.FindControl<ToggleSwitch>("SharingSwitch")!.IsChecked = false;
        Settle(window);
        Assert.False(SettingsService.Get().IsSharingEnabled);
        Assert.Contains("Teilen ist ausgeschaltet: Maus und Tastatur bleiben auf diesem Computer.", TextsOf(page));
        Save(window, "settings-sharing");
        window.Close();
    }

    [AvaloniaFact]
    public void Every_page_renders_in_light_and_dark_and_the_keys_switch_the_sections()
    {
        using var data = new TestData();
        SampleData.Create();
        var window = Open();
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            foreach (var (key, page) in new (Key, Type)[] { (Key.D1, typeof(OverviewPage)), (Key.D2, typeof(ComputersPage)), (Key.D3, typeof(PairingsPage)), (Key.D4, typeof(TransfersPage)) })
            {
                window.KeyPressQwerty(PhysicalKey.Digit1 + (key - Key.D1), CommandModifier);
                Settle(window);
                Assert.IsType(page, window.CurrentPage);
                Save(window, $"{page.Name}-{theme}");
            }

            window.KeyPressQwerty(PhysicalKey.Comma, CommandModifier);
            Settle(window);
            Assert.IsType<SettingsPage>(window.CurrentPage);
            window.ShowAbout();
            Settle(window);
            Assert.IsType<AboutPage>(window.CurrentPage);
        }

        Application.Current!.RequestedThemeVariant = null;
        window.Close();
    }

    [AvaloniaFact]
    public void The_snapshot_draws_every_window_in_light_and_dark_at_its_natural_size()
    {
        using var data = new TestData();
        var folder = Path.Combine(data.Folder, "snapshot");
        var report = Snapshot.Render(folder);

        // Every picture is written – only the setup assistant is left out where it does not exist (macOS).
        Assert.Equal(Snapshot.FileNames.Order(), report.Written.Concat(report.Skipped.Select(skipped => skipped.File)).Order());
        Assert.All(report.Skipped, skipped => Assert.StartsWith("setup-", skipped.File));
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(report.Skipped);
        }

        foreach (var name in report.Written)
        {
            Assert.True(new FileInfo(Path.Combine(folder, name)).Length > 0, name);
        }

        // 1x, the size the windows have on screen
        Assert.Equal((1180, 820), PictureSize(folder, "main-overview-dark.png"));
        Assert.Contains("dialog-request-light.png", report.Written);
        Assert.Equal((64, 64), PictureSize(folder, "tray-icon-windows.png"));

        // Clock, version and computer name run and read as before.
        Assert.Null(AppClock.Pinned);
        Assert.NotEqual(Snapshot.Version, AppInfo.Version);
    }

    [AvaloniaFact]
    public void The_word_mark_reads_ThixGlide_in_the_title_bar_on_About_and_in_the_setup()
    {
        using var data = new TestData();
        var window = Open();
        Assert.Equal(["ThixGlide"], WordMarks(window));
        window.ShowAbout();
        Settle(window);
        Assert.Equal(["ThixGlide", "ThixGlide"], WordMarks(window));
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            var setup = Setup.ThixGlideSetup.Create(false, false, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixGlide", _ => Task.CompletedTask);
            setup.Show();
            Settle(setup);
            Assert.Equal(["ThixGlide"], WordMarks(setup));
            setup.Close();
        }
    }

    [AvaloniaFact]
    public void The_version_reads_the_same_everywhere()
    {
        using var data = new TestData();
        var expected = MatVersion.Format(AppInfo.Version, AppInfo.Channel);
        Assert.Matches(@"^Version \S+ · (release|nightly|local)$", expected);

        // SETUP-07: at the foot of the menu (it opens About), in About and in the footer of the setup.
        var window = Open();
        window.VersionButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Equal(expected, Assert.IsType<AboutPage>(window.CurrentPage).VersionText.Text);
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            foreach (var (uninstall, update) in new[] { (false, false), (false, true), (true, false) })
            {
                var setup = Setup.ThixGlideSetup.Create(uninstall, update, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixGlide", _ => Task.CompletedTask);
                Assert.Equal(expected, setup.VersionText.Text);
            }
        }
    }

    [AvaloniaFact]
    public void The_tray_menu_has_the_order_of_every_tray()
    {
        using var data = new TestData();
        SampleData.Create();
        using var tray = new Tray.TrayIcon(App.Instance);
        var roles = tray.Menu.Build().Select(entry => entry.Role).ToList();

        // TRAY-01: name and version, the state, Open, ThixGlide's own items, Settings and the log folder, Quit last; no Uninstall.
        Assert.Equal([MatTrayRole.Title, MatTrayRole.State, MatTrayRole.Separator, MatTrayRole.Open, MatTrayRole.Separator], roles.Take(5));
        Assert.Equal([MatTrayRole.Settings, MatTrayRole.LogFolder, MatTrayRole.Separator, MatTrayRole.Quit], roles.TakeLast(4));
        var entries = tray.Menu.Build();
        Assert.Equal($"ThixGlide {AppInfo.Version}", entries[0].Text);
        Assert.Equal("ThixGlide öffnen", entries[3].Text);
        Assert.Contains(entries, entry => entry.Role == MatTrayRole.Own && entry.Text == "Computer koppeln …");
        Assert.Contains(entries, entry => entry.Role == MatTrayRole.Own && entry.Text == "Kopplungscode anzeigen …");
        Assert.Contains(entries, entry => entry.Role == MatTrayRole.Own && entry.Text == "Teilen ausschalten");
        Assert.Equal("Beenden", entries[^1].Text);

        // sharing off: the state waits, the item says "einschalten"
        SettingsService.SetSharing(false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(MatState.Waiting, Tray.TrayIcon.State);
        Assert.Contains(tray.Menu.Build(), entry => entry.Text == "Teilen einschalten");

        // An update waiting adds "Update installieren …" before the separator above Quit.
        tray.SetUpdateAvailable(true);
        Assert.Equal(MatTrayRole.InstallUpdate, tray.Menu.Build()[^3].Role);
    }

    [Fact]
    public void No_window_writes_a_colour_of_its_own()
    {
        // DESK-02: every colour of the chrome comes from MatDesktop's theme; the one value ThixGlide gives is its accent (App.Accent).
        var source = Path.Combine(Repository.Root, "src", "ThixGlide");
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}MatDesktop{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var literal = new System.Text.RegularExpressions.Regex(@"#[0-9A-Fa-f]{6}\b|#[0-9A-Fa-f]{8}\b|\bColor\.(Parse|FromRgb|FromArgb)|\bColors\.\w+|\bBrushes\.\w+");
        var findings = files
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (file, line, index)))
            .Where(item => literal.IsMatch(item.line) && !item.line.Contains("public const string Accent", StringComparison.Ordinal))
            .Select(item => $"{Path.GetRelativePath(source, item.file)}:{item.index + 1}: {item.line.Trim()}")
            .ToList();
        Assert.Empty(findings);
    }

    [Fact]
    public void The_copy_of_MatDesktop_is_unchanged()
    {
        // MatDesktop is copied from MatDesign and never edited here: every file matches the hash its manifest names.
        var folder = Path.Combine(Repository.Root, "src", "ThixGlide", "MatDesktop");
        var lines = File.ReadAllLines(Path.Combine(folder, "matdesktop.version"));
        Assert.StartsWith("MatDesktop ", lines[0]);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatDesktop/{file} was changed: copy it again from MatDesign instead of editing it");
        }
    }

    [Fact]
    public void The_copy_of_the_MatCloud_contract_is_unchanged()
    {
        // The contract of MatCloud is copied from there (node ../MatCloud/tools/contract-copy.js src/ThixGlide.Core) and never edited here.
        var folder = Path.Combine(Repository.Root, "src", "ThixGlide.Core", "MatCloud");
        var lines = File.ReadAllLines(Path.Combine(folder, "matcloud.version"));
        Assert.StartsWith("MatCloud.Contract ", lines[0]);
        var listed = new List<string>();
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            listed.Add(file);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.StartsWith("// MatCloud.Contract ", text);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatCloud/{file} was changed: copy the contract again from MatCloud instead of editing it");
        }

        var present = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/'));
        Assert.Equal(listed.Order(), present.Order());
    }

    private static void Click(Button button) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    /// <summary>The texts shown in a control, in their order.</summary>
    private static List<string> TextsOf(Visual root) =>
        new[] { root }.Concat(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root)).OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && text.Text is { Length: > 0 })
            .Select(text => text.Text!)
            .ToList();

    private static IEnumerable<string> SelectableTextsOf(Visual root) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<SelectableTextBlock>().Select(text => text.Text ?? "");

    /// <summary>The texts of the word marks of a window: text blocks whose first run is "Thix".</summary>
    private static List<string> WordMarks(Window window) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>()
            .Where(text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>().FirstOrDefault()?.Text == "Thix")
            .Select(text => string.Concat(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)))
            .ToList();

    private static string? FieldError(Control root, string field) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<MatFormField>()
            .First(candidate => FormErrors.GetField(candidate) == field).Error;

    private static (int Width, int Height) PictureSize(string folder, string name)
    {
        using var codec = SkiaSharp.SKCodec.Create(Path.Combine(folder, name));
        return (codec.Info.Width, codec.Info.Height);
    }

    private static RawInputModifiers CommandModifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static MainWindow Open(double width = 1180, double height = 820)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    /// <summary>Waits for a task of the UI thread while the dispatcher runs (its continuations come back here), at most a minute.</summary>
    private static void Wait(Window window, Task task)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromMinutes(1))
        {
            Settle(window);
        }

        task.GetAwaiter().GetResult();
        Settle(window);
    }

    private static void Save(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is null)
        {
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
    }
}
