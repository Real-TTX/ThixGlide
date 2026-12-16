using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using MatCloud.Contract;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide;

/// <summary>
/// "ThixGlide --snapshot &lt;folder&gt;": draws the windows of ThixGlide into PNG files without a screen (Avalonia headless
/// with Skia, the real windows, themes and fonts of the machine), in light and dark, at 1x and their natural size – the
/// pictures of the design system and of docs/images, in MatDesktop's look. It works in a temporary data folder (Program sets it) with the sample
/// computers and pairings of SampleData (the MacBook and the Surface connected, the mouse on the MacBook), a pinned clock, version 1.0.0 on the release channel and a fixed computer name: no
/// connection, input hook, tray icon, registry value, network or update check is touched.
/// </summary>
internal static class Snapshot
{
    public const string Argument = "--snapshot";

    /// <summary>"--language en" draws the English pictures; German without it.</summary>
    public const string LanguageArgument = "--language";

    /// <summary>What every picture shows as version, channel and computer.</summary>
    public const string Version = "1.0.0";

    public const string Channel = "release";

    public const string MachineName = "ANNA-PC";

    /// <summary>"Now" in every picture (local time): Monday, 30 November 2026, 14:32.</summary>
    public static readonly DateTimeOffset Moment = new(new DateTime(2026, 11, 30, 14, 32, 0, DateTimeKind.Local));

    private const string ProgramFolder = @"C:\Users\Anna\AppData\Local\Programs\ThixGlide";
    private const string DataFolder = @"C:\Users\Anna\AppData\Local\ThixGlide";
    private const string CloudAddress = "https://cloud.example.com";

    private static readonly string[] Themes = ["light", "dark"];

    private static readonly string[] ThemedPictures =
    [
        "setup-welcome", "setup-options", "setup-progress", "setup-finish", "setup-update", "setup-uninstall",
        "main-overview", "main-computers", "main-computer", "main-computer-security", "main-pairings", "main-pairing",
        "main-transfers", "main-settings", "main-sharing", "main-cloud", "main-cloud-code", "main-about", "main-folded",
        "dialog-pair", "dialog-pair-waiting", "dialog-code", "dialog-request", "toast", "drag-catcher", "drag-badge",
    ];

    /// <summary>Every file a snapshot writes (the tray icons are the same in both themes).</summary>
    public static IReadOnlyList<string> FileNames { get; } =
    [
        .. ThemedPictures.SelectMany(name => Themes.Select(theme => $"{name}-{theme}.png")),
        "tray-icon-windows.png", "tray-icon-macos.png",
    ];

    /// <summary>The command: sets Avalonia up headless, draws every picture into the folder, ends with 0 (all written) or 1.</summary>
    public static int Run(string[] args)
    {
        var index = Array.IndexOf(args, Argument);
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Usage: ThixGlide {Argument} <folder>");
            return 2;
        }

        var folder = Path.GetFullPath(args[index + 1]);
        // the pictures are German (docs/images) unless "--language en" asks for the English ones, whatever the language of the machine
        var language = Array.IndexOf(args, LanguageArgument) is var at and >= 0 && at + 1 < args.Length ? MatDesktop.MatLanguage.Normalize(args[at + 1]) ?? MatDesktop.MatLanguage.German : MatDesktop.MatLanguage.German;
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        AvaloniaSynchronizationContext.InstallIfNeeded();
        App.ApplyLanguage(language);

        int exitCode;
        try
        {
            var report = Render(folder);
            foreach (var file in report.Written)
            {
                Console.WriteLine($"written  {Path.Combine(folder, file)}");
            }

            foreach (var (file, reason) in report.Skipped)
            {
                Console.WriteLine($"skipped  {file}: {reason}");
            }

            exitCode = report.Written.Count + report.Skipped.Count == FileNames.Count ? 0 : 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Snapshot failed: {exception}");
            exitCode = 1;
        }

        // The temporary data folder goes again.
        GlideStore.Close();
        try
        {
            Directory.Delete(AppPaths.DataDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return exitCode;
    }

    /// <summary>
    /// Draws every picture into <paramref name="folder"/> (Avalonia must run headless, the data folder must be a fresh
    /// one: the command and the UI tests take care of both). Existing files of the same names are replaced.
    /// </summary>
    public static SnapshotReport Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var report = new SnapshotReport();
        var previousTheme = Application.Current!.RequestedThemeVariant;
        using (Isolate())
        {
            SampleData.Create();
            foreach (var theme in Themes)
            {
                Application.Current.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                RenderSetup(folder, theme, report);
                RenderMainWindow(folder, theme, report);
                RenderDialogs(folder, theme, report);
                RenderToast(folder, theme, report);
                RenderDragWindows(folder, theme, report);
            }

            RenderTrayIcons(folder, report);
        }

        Application.Current.RequestedThemeVariant = previousTheme;
        return report;
    }

    private static void RenderSetup(string folder, string theme, SnapshotReport report)
    {
        foreach (var page in Enum.GetValues<SetupSnapshotPage>())
        {
            var name = $"setup-{page.ToString().ToLowerInvariant()}";
            if (!OperatingSystem.IsWindows())
            {
                report.Skipped.Add(($"{name}-{theme}.png", "the setup assistant exists on Windows only (macOS: the app bundle and the dmg)"));
                continue;
            }

            RenderSetupPage(folder, $"{name}-{theme}.png", page, report);
        }
    }

    /// <summary>
    /// One page of the setup with fixed values (MatSetupWindow, ThixGlideSetup.Create): nothing is installed, removed or asked
    /// from the system. Progress shows the steps of an installation two thirds along (the running bar would show wherever its
    /// animation happens to be), Finish the end of one that worked.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RenderSetupPage(string folder, string file, SetupSnapshotPage page, SnapshotReport report)
    {
        // An update brings 1.0.0 over 0.9.0; the uninstall removes the installed 1.0.0.
        var installed = page == SetupSnapshotPage.Update ? "0.9.0" : Version;
        var hold = new TaskCompletionSource();
        var window = Setup.ThixGlideSetup.Create(page == SetupSnapshotPage.Uninstall, page == SetupSnapshotPage.Update, installed, ProgramFolder, async run =>
        {
            if (page != SetupSnapshotPage.Progress)
            {
                return;
            }

            run.Progress.Report(new MatSetupReport(F("Installiere ThixGlide nach {0}", "Installing ThixGlide to {0}", ProgramFolder), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Programmdatei kopiert", "Program file copied"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Startmenü-Eintrag angelegt", "Start menu entry created"), MatSetupStepState.Done));
            run.Progress.Report(new MatSetupReport(T("Autostart bei der Windows-Anmeldung eingerichtet", "Autostart at the Windows sign-in set up"), MatSetupStepState.Running, 65));
            await hold.Task;
        });
        window.Show();
        Settle(window);
        if (page == SetupSnapshotPage.Options)
        {
            window.GoTo(MatSetupStepKind.Options);
        }
        else if (page is SetupSnapshotPage.Progress or SetupSnapshotPage.Finish)
        {
            _ = window.RunAsync();
        }

        Settle(window);
        Save(window, folder, file, report);
        hold.TrySetResult();
        Settle(window);
        window.Close();
    }

    private static void RenderMainWindow(string folder, string theme, SnapshotReport report)
    {
        var settings = SettingsService.Get();
        var window = new MainWindow();
        window.ShowFromTray();
        window.Width = settings.WindowWidth;
        window.Height = settings.WindowHeight;
        var status = SampleData.Status();
        window.OverviewPage.StatusOverride = status;
        window.ComputersPage.StatusOverride = status;
        Settle(window, waitLonger: true);

        var macBook = ComputerService.Get(SampleData.MacBookId)!;
        foreach (var (name, show) in new (string, Action)[]
                 {
                     ("overview", window.ShowOverview),
                     ("computers", () =>
                     {
                         window.ShowComputers();
                         window.ComputersPage.Table.SelectedItem = window.ComputersPage.Computers.First(computer => computer.Id == macBook.Id);
                     }),
                     ("computer", () => window.ShowComputer(macBook.Id)),
                     ("computer-security", () =>
                     {
                         window.ShowComputer(macBook.Id);
                         window.ComputersPage.Form.Tabs.SelectedItem = window.ComputersPage.Form.SecurityTab;
                     }),
                     ("pairings", window.ShowPairings),
                     ("pairing", () =>
                     {
                         window.ShowPairings();
                         window.PairingsPage.ShowDetails(window.PairingsPage.Pairings.OrderByDescending(pairing => pairing.Method).First());
                     }),
                     ("transfers", window.ShowTransfers),
                 })
        {
            show();
            Settle(window, waitLonger: true);
            Save(window, folder, $"main-{name}-{theme}.png", report);
        }

        window.ComputersPage.ShowList();
        window.PairingsPage.ShowList();

        window.ShowSettings(Pages.SettingsPage.GeneralTab);
        Settle(window);
        Save(window, folder, $"main-settings-{theme}.png", report);
        window.ShowSettings(Pages.SettingsPage.SharingTab);
        Settle(window);
        Save(window, folder, $"main-sharing-{theme}.png", report);

        // The cloud tab: the sign-in in the browser first, then the code it shows while the person confirms it there (no network: the code is
        // a fixed one).
        window.ShowSettings(Pages.SettingsPage.CloudTab);
        var settingsPage = window.SettingsPage;
        settingsPage.ServerUrlBox.Text = CloudAddress;
        Settle(window);
        Save(window, folder, $"main-cloud-{theme}.png", report);
        settingsPage.ShowBrowserCode(new DeviceLinkStart("KXQ4-7MPA", $"{CloudAddress}/Connect?code=KXQ4-7MPA", "", 600, 2));
        Settle(window);
        Save(window, folder, $"main-cloud-code-{theme}.png", report);
        settingsPage.ShowSignInWay(password: false);
        Settle(window);

        // The about page tells this machine's system and folder: the pictures show a typical installation instead.
        window.ShowAbout();
        var about = (Pages.AboutPage)window.CurrentPage!;
        about.SystemText.Text = OperatingSystem.IsMacOS()
            ? $"macOS 15.5 ({UpdateService.PlatformKey}), .NET 10.0.0"
            : $"Microsoft Windows 10.0.26100 ({UpdateService.PlatformKey}), .NET 10.0.0";
        about.DataText.Text = OperatingSystem.IsMacOS() ? "/Users/anna/Library/Application Support/ThixGlide" : DataFolder;
        Settle(window);
        Save(window, folder, $"main-about-{theme}.png", report);

        window.ShowOverview();
        window.ToggleSidebar();
        Settle(window, waitLonger: true);
        Save(window, folder, $"main-folded-{theme}.png", report);
        window.ToggleSidebar();
        Settle(window);

        window.IsExiting = true;
        window.Close();
    }

    /// <summary>The dialogs of pairing: a computer by its address (and waiting with the comparison code), the pairing code, a request.</summary>
    private static void RenderDialogs(string folder, string theme, SnapshotReport report)
    {
        var pair = new Dialogs.PairDialog("192.168.178.61");
        pair.Show();
        Settle(pair, waitLonger: true);
        Save(pair, folder, $"dialog-pair-{theme}.png", report);
        pair.ShowWaiting("Büro-Laptop", "482 913");
        Settle(pair, waitLonger: true);
        Save(pair, folder, $"dialog-pair-waiting-{theme}.png", report);
        pair.Close();

        PairingService.EndCode();
        var code = new Dialogs.PairingCodeDialog();
        code.Show();
        Settle(code, waitLonger: true);
        Save(code, folder, $"dialog-code-{theme}.png", report);
        code.Close();

        var request = new Dialogs.PairingRequestDialog(SampleData.Request());
        request.Show();
        Settle(request, waitLonger: true);
        Save(request, folder, $"dialog-request-{theme}.png", report);
        request.Close();
        Settle(request);
    }

    private static void RenderToast(string folder, string theme, SnapshotReport report)
    {
        var toast = MatNotification.Show(F("{0} ist verbunden", "{0} is connected", "MacBook Air"),
            T("Maus und Tastatur gleiten jetzt über den Rand des Bildschirms.", "Mouse and keyboard now glide over the edge of the screen."));
        Settle(toast);
        Save(toast, folder, $"toast-{theme}.png", report);
        toast.Close();
        Settle(toast);
    }

    /// <summary>The windows of dragging files: the catcher at the edge (files dragged towards the MacBook) and the badge at the pointer there.</summary>
    private static void RenderDragWindows(string folder, string theme, SnapshotReport report)
    {
        var catcher = new Drag.CatcherWindow { Text = T("3 Dateien bei „MacBook Air“ – dort loslassen", "3 files on “MacBook Air” – let go there") };
        catcher.Show();
        Settle(catcher, waitLonger: true);
        Save(catcher, folder, $"drag-catcher-{theme}.png", report);
        catcher.Close();

        var badge = new Drag.CarriedBadge { Text = T("„Präsentation.key“ von Surface – loslassen zum Ablegen", "“Präsentation.key” from Surface – let go to drop") };
        badge.Show();
        Settle(badge, waitLonger: true);
        Save(badge, folder, $"drag-badge-{theme}.png", report);
        badge.Close();
        Settle(badge);
    }

    /// <summary>The tray / menu bar icons at 64 px, as MatDesktop draws them (TRAY-02): the mark with the green dot – and on macOS the template image.</summary>
    private static void RenderTrayIcons(string folder, SnapshotReport report)
    {
        foreach (var (template, platform) in new[] { (false, "windows"), (true, "macos") })
        {
            var name = $"tray-icon-{platform}.png";
            using var mark = Tray.TrayIcon.Mark(template);
            File.WriteAllBytes(Path.Combine(folder, name), MatTrayIcons.Png(mark, MatState.Running, template));
            report.Written.Add(name);
        }
    }

    /// <summary>Waits for a task of the UI thread while the dispatcher keeps running (its continuations come back to this thread).</summary>
    private static void Wait(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>Lets the dispatcher, the layout and the render timer run; longer for the background image decoding and animations.</summary>
    private static void Settle(TopLevel topLevel, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 40 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 40 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        topLevel.UpdateLayout();
    }

    private static void Save(TopLevel topLevel, string folder, string name, SnapshotReport report)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        // "using" keeps the bitmap alive until Skia has encoded it (otherwise the finalizer may free its pixels mid-encode) and frees it right after
        using var frame = topLevel.CaptureRenderedFrame() ?? throw new InvalidOperationException($"{name}: no frame was rendered");
        frame.Save(Path.Combine(folder, name));
        report.Written.Add(name);
    }

    /// <summary>Pins clock, version and computer name and keeps tokens, policies, autostart and the addresses of this computer in memory.</summary>
    private static IDisposable Isolate()
    {
        AppClock.Pin(Moment);
        AppInfo.Pin(Version, Channel, buildNumber: 0, MachineName);
        AutostartService.UseInMemoryEntry(true);
        TokenStore.UseMemoryForTests(true);
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        ComputerService.UseLocalAddressesForTests(() => ["192.168.178.20", MachineName]);
        // the setting Language is the one the pictures are drawn in (the row shows it chosen, without "Restart now")
        SettingsService.Update(settings => settings with { ComputerName = "", Language = MatDesktop.MatLanguage.Setting });
        GlideEngine.StatusForSnapshots = SampleData.Status();
        SecureInputService.StatusForTests = () => SecureInputService.Describe(0, null);
        return new Restore(() =>
        {
            GlideEngine.StatusForSnapshots = null;
            SecureInputService.StatusForTests = null;
            ComputerService.UseLocalAddressesForTests(null);
            ProcessRunner.ForTests = null;
            AccessPolicy.UsePolicyReaderForTests(null);
            TokenStore.UseMemoryForTests(false);
            AutostartService.UseInMemoryEntry(null);
            AppInfo.Pin(null);
            AppClock.Pin(null);
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>What a snapshot wrote (file names) and what it left out, with the reason.</summary>
internal sealed class SnapshotReport
{
    public List<string> Written { get; } = [];

    public List<(string File, string Reason)> Skipped { get; } = [];
}

/// <summary>The pages of the setup that "ThixGlide --snapshot" draws (setup-welcome ... setup-uninstall).</summary>
internal enum SetupSnapshotPage
{
    Welcome,
    Options,
    Progress,
    Finish,
    Update,
    Uninstall,
}
