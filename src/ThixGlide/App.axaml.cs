using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using TrayIcon = ThixGlide.Tray.TrayIcon;

namespace ThixGlide;

/// <summary>
/// Start-up and end of ThixGlide: the glide engine (connections, input), the requests of other computers, the tray, the sync.
///  - Windows: the published ThixGlide.exe is also its setup (RunSetupIfRequested).
///  - The look is MatDesktop's theme with ThixGlide's accent (DESK-02).
///  - One instance per user and data folder (MatSingleInstance, DESK-05): a second start opens the window of the first one.
///  - "--autostart" (sign-in) and "--tray" (after an update) start hidden in the tray / menu bar. After an update
///    asked for in the window (or with the window open) the window shows again (UpdateService.TakeShowWindowAfterUpdate).
///  - "Anwendung ins Tray minimieren" off (TrayBehavior): no tray icon, closing the window ends ThixGlide, every start shows the window.
/// </summary>
public partial class App : Application
{
    public const string TrayArgument = "--tray";

    /// <summary>ThixGlide's accent (IDENT-01): MatDesktop derives every accent token of light and dark from it.</summary>
    public const string Accent = "#1418F0";

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MatSingleInstance? _instance;
    private TrayIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isExiting;

    /// <summary>The program file; the autostart entry points to it.</summary>
    public static string ExecutablePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "ThixGlide");

    public static App Instance => (App)Current!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // German or English (the system, or the setting Language): MatDesktop's texts, the windows and the core library follow this one choice.
        ApplyLanguage(LanguageForTests ?? SettingsService.Get().Language);
        // the icon of every window (MatWindow.DefaultIcon): the main window, the dialogs, the setup
        MatTheme.Install(this, new MatThemeOptions(Accent) { Icon = Ui.AppIcon });
        // the menu of the program on macOS (instead of "About Avalonia"): Über ThixGlide = the About page, Einstellungen … = the settings page, beenden (⌘Q) = the same end as the tray's "Beenden"
        MatAppMenu.Install(this, "ThixGlide",
            about: () => ShowMainWindow(window => window.ShowAbout()),
            settings: () => ShowMainWindow(window => window.ShowSettings()),
            quit: () => _ = RequestExitAsync());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        _desktop = desktop;
        var args = desktop.Args ?? [];

        var selfTest = Array.IndexOf(args, SelfTest.Argument);
        if (selfTest >= 0)
        {
            var report = selfTest + 1 < args.Length ? args[selfTest + 1] : Path.Combine(AppPaths.DataDirectory, "self-test.txt");
            Dispatcher.UIThread.Post(async () => EndProcess(await SelfTest.RunAsync(report)));
            return;
        }

        if (RunSetupIfRequested(args))
        {
            return;
        }

        if (!TakeSingleInstance())
        {
            EndProcess(0);
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            // the first key of this computer goes into the keyring of the desktop: a closed one asks for its password, and nothing here stands still meanwhile
            Task.Run(() => DeviceIdentity.PublicKey).ContinueWith(_ => Dispatcher.UIThread.Post(() => Start(args)), TaskScheduler.Default);
            return;
        }

        Start(args);
    }

    /// <summary>The main window (null during setup).</summary>
    public MainWindow? MainWindow => _mainWindow;

    /// <summary>The main window is on the screen (not only in the tray).</summary>
    public bool IsMainWindowShown => _mainWindow is { IsVisible: true };

    /// <summary>
    /// Ends the process through the main loop. Shutting down straight from OnFrameworkInitializationCompleted (update,
    /// quiet uninstall, second instance) throws "Dispatcher shut down" because the loop has not started yet.
    /// </summary>
    private void EndProcess(int exitCode) => Dispatcher.UIThread.Post(() => _desktop?.Shutdown(exitCode));

    /// <summary>Installed by MatLauncher: its sign-in at MatCloud goes along (in the background; a cloud that does not answer changes nothing).</summary>
    private async Task ConnectFromLauncherAsync()
    {
        if (await Task.Run(() => SyncService.ConnectFromLauncherAsync()) is { } account)
        {
            Ui.Post(() => _trayIcon?.ShowNotification(T("Mit der MatCloud verbunden", "Connected to MatCloud"),
                F("ThixGlide gleicht deine Computer und Kopplungen jetzt mit der MatCloud ab (Konto {0}, angemeldet von MatLauncher).",
                    "ThixGlide now syncs your computers and pairings with MatCloud (account {0}, signed in by MatLauncher).", account)));
        }
    }

    private void Start(string[] args)
    {
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
        ReleaseAtExitOf(_desktop!);
        UiWatchdog.Start();
        Log.Info($"ThixGlide {AppInfo.Version} starting on {UpdateService.PlatformKey} ({string.Join(' ', args)})");

        ApplyTheme(SettingsService.Get().Theme);
        SettingsService.Changed += (_, settings) => Ui.Post(() => ApplyTheme(settings.Theme));

        _mainWindow = new MainWindow();
        _mainWindow.ExitRequested += (_, _) => Dispatcher.UIThread.Post(() => ExitApplication());
        _trayIcon = new TrayIcon(this);
        // "Anwendung ins Tray minimieren": the icon only while it is on (Einstellungen › Allgemein changes it at once)
        TrayBehavior.ApplyTrayIcon();
        SettingsService.Changed += (_, _) => Ui.Post(TrayBehavior.ApplyTrayIcon);

        SyncService.Start();
        _ = ConnectFromLauncherAsync();
        StartGlide();

        // After an update asked for in the window (or with the window open) the window comes back, even though the restart says "--tray".
        // Without the tray a start in the background would leave nothing to see: then the window shows.
        var startHidden = (args.Contains(TrayArgument) || args.Contains(AutostartService.StartupArgument)) && !UpdateService.TakeShowWindowAfterUpdate()
                          && TrayBehavior.MinimizeToTray;
        if (!startHidden)
        {
            _mainWindow.ShowFromTray();
        }

        // Crashed or hung last time: say so, with the report.
        Dispatcher.UIThread.Post(() => Dialogs.ProblemReportDialog.ShowUnseen(), DispatcherPriority.Background);

        // macOS: opening the app again (Finder, Spotlight, Dock) shows the window.
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, activation) =>
            {
                if (activation.Kind == ActivationKind.Reopen)
                {
                    ShowMainWindow();
                }
            };
        }

        UpdateCoordinator.Checked += (_, result) =>
        {
            _trayIcon?.SetUpdateAvailable(result.IsUpdateAvailable);
            if (result is { IsUpdateAvailable: true, Manifest: { } manifest } && (!SettingsService.Get().InstallUpdatesAutomatically || !UpdateService.MayInstallAutomatically(manifest)))
            {
                _trayIcon?.ShowNotification(T("Update verfügbar", "Update available"),
                    F("ThixGlide {0} kann installiert werden (Einstellungen › Updates).", "ThixGlide {0} can be installed (Settings › Updates).", manifest.Version));
            }
        };
        UpdateCoordinator.Start();

        // After sleep, a network change or a new Wi-Fi the cloud is asked at once.
        NetworkChange.NetworkAvailabilityChanged += (_, availability) =>
        {
            if (availability.IsAvailable)
            {
                SyncService.Kick();
            }
        };
        NetworkChange.NetworkAddressChanged += (_, _) =>
        {
            SyncService.Kick();
            Task.Run(() => ComputerService.EnsureOwnRecord());
        };

        SyncService.StatusChanged += (_, status) =>
        {
            if (status.State == CloudState.SignedOut)
            {
                Ui.Post(() => _trayIcon?.ShowNotification("MatCloud", status.Message, isWarning: true));
            }
        };
    }

    /// <summary>
    /// The glide engine with everything around it: the app's clipboard, the requests of other computers (a dialog, also with the window
    /// closed), a notification when a computer comes or goes, a restart when a setting of the connection changed, the arrangement read again
    /// when the computers changed (here or in the cloud).
    /// </summary>
    private void StartGlide()
    {
        GlideEngine.Clipboard = new AvaloniaClipboard();
        GlideEngine.Drag = new Drag.AvaloniaDragBridge();
        TransferService.Finished += (_, transfer) => Ui.Post(() => NotifyTransfer(transfer));
        PairingService.RequestReceived += (_, request) => Ui.Post(() => ShowRequest(request));
        SecureInputService.Needed += (_, _) => Ui.Post(() => _trayIcon?.ShowNotification(T("Anmeldebildschirm nicht erreichbar", "Sign-in screen not reachable"),
            T("Windows lässt ThixGlide nicht in die Kennwort-Eingabe dieses gesperrten Computers tippen. Unter Einstellungen › Teilen lässt sich dafür " +
            "der Anmeldedienst einrichten.", "Windows does not let ThixGlide type into the password field of this locked computer. Under Settings › Sharing " +
            "the sign-in service can be set up for it."), isWarning: true, navigate: window => window.ShowSettings(Pages.SettingsPage.SharingTab)));
        GlideEngine.Connected += (_, link) =>
        {
            if (SettingsService.Get().NotifyOnConnection)
            {
                Ui.Post(() => _trayIcon?.ShowNotification(F("{0} ist verbunden", "{0} is connected", link.Name),
                    T("Maus und Tastatur gleiten jetzt über den Rand des Bildschirms.", "Mouse and keyboard now glide over the edge of the screen."),
                    navigate: window => window.ShowOverview()));
            }
        };
        GlideEngine.Disconnected += (_, change) =>
        {
            if (SettingsService.Get().NotifyOnConnection && !_isExiting && GlideEngine.IsRunning)
            {
                Ui.Post(() => _trayIcon?.ShowNotification(F("{0} ist nicht mehr verbunden", "{0} is no longer connected", change.Link.Name), change.Reason, navigate: window => window.ShowOverview()));
            }
        };
        DataEvents.Changed += (_, _) => Task.Run(GlideEngine.RefreshComputers);

        var running = Fingerprint(SettingsService.Get());
        SettingsService.Changed += (_, settings) =>
        {
            var next = Fingerprint(settings);
            if (next == running || _isExiting)
            {
                return;
            }

            running = next;
            Task.Run(() =>
            {
                ComputerService.EnsureOwnRecord();
                GlideEngine.Start();
            });
        };
        Task.Run(GlideEngine.Start);
    }

    /// <summary>
    /// Files that were let go here arrived (or did not): where they are – the desktop, the folder under the pointer, Downloads. A click shows
    /// "Übertragungen". The clipboard and what this computer sent stay quiet (they show on that page).
    /// </summary>
    private void NotifyTransfer(TransferInfo transfer)
    {
        if (transfer.Direction != TransferDirection.Download || (transfer.Kind != TransferKind.Drop && transfer.State != TransferState.Failed) ||
            transfer.State == TransferState.Canceled)
        {
            return;
        }

        var what = Pages.TransfersPage.Title(transfer);
        if (transfer.State == TransferState.Failed)
        {
            _trayIcon?.ShowNotification(F("„{0}“ nicht übertragen", "“{0}” not transferred", what), transfer.Message ?? "", isWarning: true, navigate: window => window.ShowTransfers());
            return;
        }

        var where = transfer.Folder is { } folder ? Pages.TransfersPage.FolderName(folder) : "";
        _trayIcon?.ShowNotification(F("{0} von {1}", "{0} from {1}", what, transfer.ComputerName), F("Abgelegt {0} ({1}).", "Saved {0} ({1}).", where, Ui.FormatSize(transfer.TotalBytes)),
            navigate: window => window.ShowTransfers());
    }

    /// <summary>The settings that need a restart of the engine.</summary>
    private static string Fingerprint(AppSettings settings) =>
        $"{settings.IsSharingEnabled}|{settings.Port}|{settings.IsDiscoveryEnabled}|{settings.HidePointerWhileAway}|{settings.ComputerName}";

    /// <summary>A computer asks: the dialog of the request (in front of everything – it may come while the window is closed).</summary>
    private void ShowRequest(PairingRequest request)
    {
        if (_isExiting)
        {
            return;
        }

        var dialog = new Dialogs.PairingRequestDialog(request);
        _ = dialog.ShowOverAsync(IsMainWindowShown ? _mainWindow : null);
    }

    /// <summary>"Computer koppeln …" (tray).</summary>
    public void ShowPairDialog()
    {
        ShowMainWindow(window => window.ShowOverview());
        _ = new Dialogs.PairDialog().ShowOverAsync(_mainWindow);
    }

    /// <summary>"Kopplungscode anzeigen …" (tray).</summary>
    public void ShowPairingCode() => _ = new Dialogs.PairingCodeDialog().ShowOverAsync(IsMainWindowShown ? _mainWindow : null);

    /// <summary>"Beenden" from the tray or the menu.</summary>
    public Task RequestExitAsync()
    {
        ExitApplication();
        return Task.CompletedTask;
    }

    /// <summary>A notification of ThixGlide (a click opens the window).</summary>
    public void Notify(string title, string text, bool isWarning = false, Action<MainWindow>? navigate = null) =>
        _trayIcon?.ShowNotification(title, text, isWarning, navigate);

    /// <summary>Opens the main window (tray, second start, Dock) and optionally navigates.</summary>
    public void ShowMainWindow(Action<MainWindow>? navigate = null)
    {
        if (_mainWindow is null || _isExiting)
        {
            return;
        }

        _mainWindow.ShowFromTray();
        navigate?.Invoke(_mainWindow);
    }

    /// <summary>The setting "Erscheinungsbild": Wie das System, Hell, Dunkel (DESK-02).</summary>
    public static void ApplyTheme(ThemeChoice theme) => MatTheme.SetAppearance(theme switch
    {
        ThemeChoice.Light => MatAppearance.Light,
        ThemeChoice.Dark => MatAppearance.Dark,
        _ => MatAppearance.System,
    });

    /// <summary>The language the tests run in, whatever the system and the settings say (set before the test app starts; else an English runner of CI starts the app in English).</summary>
    internal static string? LanguageForTests { get; set; }

    /// <summary>Sets the language of the process (null = the system); at the start, and in the tests and the snapshots.</summary>
    public static string ApplyLanguage(string? setting) => MatLanguage.Apply(setting);

    /// <summary>"Jetzt neu starten" of the setting Language: a new process waits for this one, which ends as Beenden does.</summary>
    public void Restart()
    {
        if (MatRestart.Start())
        {
            ExitApplication();
        }
    }

    /// <summary>
    /// Ends the application (<paramref name="forUpdate"/>: the update of the window or the automatic one, the setup that asks a running
    /// ThixGlide to end). The connections end, the input is let go.
    /// </summary>
    public void ExitApplication(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        Release(forUpdate);
        _desktop?.Shutdown(0);
    }

    /// <summary>Logging off, a restart of the computer and "Beenden" in the Dock end ThixGlide without <see cref="ExitApplication"/>: what it holds goes there too.</summary>
    internal void ReleaseAtExitOf(IControlledApplicationLifetime lifetime) => lifetime.Exit += (_, _) => Release();

    private void Release(bool forUpdate = false)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        UiWatchdog.Stop();
        Log.Info(forUpdate ? "ThixGlide exiting for an update" : "ThixGlide exiting");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        void Step(string name, Action action)
        {
            var started = watch.ElapsedMilliseconds;
            action();
            if (watch.ElapsedMilliseconds - started > 300)
            {
                Log.Warning($"Exit step {name} took {watch.ElapsedMilliseconds - started} ms");
            }
        }

        Step("glide", GlideEngine.Stop);
        Step("sync", SyncService.Stop);
        Step("tray icon", () => _trayIcon?.Dispose());
        if (_mainWindow is not null)
        {
            _mainWindow.IsExiting = true;
            Step("main window", _mainWindow.Close);
        }

        Step("database", GlideStore.Close);
        _instance?.Dispose();
        Log.Info($"ThixGlide ended after {watch.ElapsedMilliseconds} ms");
    }

    /// <summary>
    /// The command line of SETUP-05 with the install options of SETUP-08 (InstallerOptions; a wrong value: exit code 2).
    /// Windows: the published ThixGlide.exe is its own setup (InstallService):
    ///  - "--uninstall" (from "Installierte Apps"): the uninstall assistant, or silently with "--quiet".
    ///  - "--quiet [options]" (MatLauncher, ThixInstall, an administrator): installs without a window; "--start" starts it in the tray.
    ///  - "--update [options]" (downloaded by the update check): installs itself silently and starts the installed ThixGlide in the tray.
    ///  - started anywhere else than the program folder (e.g. from Downloads): the setup assistant.
    /// Both systems: "--configure [options]" applies the options to the installed ThixGlide and ends (macOS: MatLauncher calls
    /// it after it copied the bundle). A development build (not single-file) runs as the application otherwise.
    /// </summary>
    private bool RunSetupIfRequested(string[] args)
    {
        SetupRequest request;
        try
        {
            request = InstallerOptions.Parse(args);
        }
        catch (BusinessException exception)
        {
            Log.Warning($"Setup arguments refused: {exception.Message}");
            Console.Error.WriteLine(exception.Message);
            EndProcess(2);
            return true;
        }

        if (request.Action == SetupAction.Configure)
        {
            var executable = OperatingSystem.IsWindows() && File.Exists(InstallService.InstalledExecutable) ? InstallService.InstalledExecutable : ExecutablePath;
            InstallerOptions.Apply(request.Choices, executable, Log.Info);
            EndProcess(0);
            return true;
        }

        return OperatingSystem.IsWindows() && RunWindowsSetup(request);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private bool RunWindowsSetup(SetupRequest request)
    {
        if (request.Action == SetupAction.Uninstall)
        {
            if (request.Quiet)
            {
                if (SecureInputService.GetStatus().IsInstalled)
                {
                    try
                    {
                        Log.Info(SecureInputService.RemoveAsync(ExecutablePath).GetAwaiter().GetResult().Message);
                    }
                    catch (BusinessException exception)
                    {
                        Log.Warning(exception.Message);
                    }
                }

                if (InstallService.Uninstall(deleteUserData: false, Log.Info))
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
                return true;
            }

            Setup.ThixGlideSetup.Run(isUninstall: true, removeProgramFolder =>
            {
                if (removeProgramFolder)
                {
                    InstallService.ScheduleProgramFolderRemoval();
                }

                EndProcess(0);
            });
            return true;
        }

        if (request.Action is SetupAction.Install or SetupAction.Update)
        {
            var exitCode = 0;
            try
            {
                InstallService.Install(ExecutablePath, request.Choices, Log.Info);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            {
                Log.Error(request.Action == SetupAction.Update ? "Update failed" : "Quiet install failed", exception);
                Console.Error.WriteLine(exception.Message);
                exitCode = 1;
            }

            // an update starts ThixGlide again in the tray; a quiet install only with "--start"
            if ((request.Action == SetupAction.Update || request.Start) && File.Exists(InstallService.InstalledExecutable))
            {
                InstallService.StartInstalled(TrayArgument);
            }

            EndProcess(exitCode);
            return true;
        }

#if SINGLE_FILE
        const bool isPublishedBuild = true;
#else
        const bool isPublishedBuild = false;
#endif
        if (isPublishedBuild && !InstallService.IsInstalledExecutable(ExecutablePath))
        {
            Setup.ThixGlideSetup.Run(isUninstall: false, _ => EndProcess(0));
            return true;
        }

        return false;
    }

    /// <summary>
    /// One instance per user and data folder (MatSingleInstance, DESK-05: a named mutex and a pipe, on macOS a lock file
    /// and a socket): a second start hands its arguments to the first one, which shows its window, and ends. A development
    /// run with its own THIXGLIDE_DATA_DIR does not meet the installed one. On Windows the setup may also ask the running
    /// instance to end (ListenForExitSignal).
    /// </summary>
    private bool TakeSingleInstance()
    {
        _instance = new MatSingleInstance(AppInfo.ProductName, AppPaths.HasOverride ? AppPaths.DataDirectory : null);
        _instance.SecondStart += (_, _) => Ui.Post(() => ShowMainWindow());
        if (!_instance.TryClaim(_desktop?.Args ?? []))
        {
            Log.Info("ThixGlide runs already: its window was asked to show");
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            ListenForExitSignal();
        }

        return true;
    }

    /// <summary>
    /// The setup asks a running ThixGlide to end (install, update, uninstall); an update starts ThixGlide again afterwards.

    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void ListenForExitSignal()
    {
        if (AppPaths.HasOverride)
        {
            return; // a development run with its own data folder is none of the setup's business
        }

        var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstallService.ExitSignalName);
        var listener = new Thread(() =>
        {
            exitSignal.WaitOne();
            Ui.Post(() =>
            {
                Log.Info("Setup asked ThixGlide to end");
                ExitApplication(forUpdate: true);
            });
        })
        {
            IsBackground = true,
            Name = "ThixGlide exit signal listener",
        };
        listener.Start();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled error", e.Exception);
        e.Handled = true;
        if (e.Exception is BusinessException business)
        {
            _trayIcon?.ShowNotification("ThixGlide", business.Message, isWarning: true);
            return;
        }

        _trayIcon?.ShowNotification(T("Unerwarteter Fehler", "Unexpected error"),
            F("{0} – Details im Protokoll ({1}).", "{0} – details in the log ({1}).", e.Exception.Message, AppPaths.LogDirectory), isWarning: true);
    }
}

/// <summary>
/// The clipboard of the app for the glide engine: text, copied files and folders, an image (PNG). Avalonia's clipboard lives on the UI thread;
/// the change count comes from the system (Windows: the clipboard's sequence number, macOS: the change count of the general pasteboard).
/// </summary>
internal sealed class AvaloniaClipboard : IClipboardBridge
{
    /// <summary>The last image put on the clipboard: the system may ask for it only when somebody pastes.</summary>
    private Avalonia.Media.Imaging.Bitmap? _image;

    public long ChangeCount => Core.Platform.ClipboardChange.Current;

    public async Task<string?> GetTextAsync() => await Dispatcher.UIThread.InvokeAsync(async () =>
        Clipboard() is { } clipboard ? await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) : null);

    public async Task SetTextAsync(string text) => await Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (Clipboard() is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    });

    public async Task<IReadOnlyList<string>?> GetFilesAsync() => await Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (Clipboard() is not { } clipboard || await Avalonia.Input.Platform.ClipboardExtensions.TryGetFilesAsync(clipboard) is not { } items)
        {
            return null;
        }

        var paths = items.Select(item => Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(item)).OfType<string>().ToList();
        return paths.Count > 0 ? paths : (IReadOnlyList<string>?)null;
    });

    public async Task<byte[]?> GetImageAsync() => await Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (Clipboard() is not { } clipboard || await Avalonia.Input.Platform.ClipboardExtensions.TryGetBitmapAsync(clipboard) is not { } bitmap)
        {
            return null;
        }

        using (bitmap)
        {
            using var png = new MemoryStream();
            bitmap.Save(png);
            return png.ToArray();
        }
    });

    public async Task SetFilesAsync(IReadOnlyList<string> paths) => await Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (Clipboard() is not { } clipboard || App.Instance.MainWindow is not { } window || TopLevel.GetTopLevel(window) is not { StorageProvider: { } storage } top)
        {
            return;
        }

        if (OperatingSystem.IsLinux() && top.TryGetPlatformHandle()?.HandleDescriptor == "XID" && await Task.Run(() => Core.Platform.LinuxDesk.WriteFiles(paths)))
        {
            return; // Avalonia's own list of files arrives empty there
        }

        var items = new List<Avalonia.Platform.Storage.IStorageItem>();
        foreach (var path in paths)
        {
            Avalonia.Platform.Storage.IStorageItem? item = Directory.Exists(path)
                ? await Avalonia.Platform.Storage.StorageProviderExtensions.TryGetFolderFromPathAsync(storage, path)
                : await Avalonia.Platform.Storage.StorageProviderExtensions.TryGetFileFromPathAsync(storage, path);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        if (items.Count > 0)
        {
            await Avalonia.Input.Platform.ClipboardExtensions.SetFilesAsync(clipboard, items);
        }
    });

    public async Task SetImageAsync(string pngFile) => await Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (Clipboard() is not { } clipboard)
        {
            return;
        }

        var image = new Avalonia.Media.Imaging.Bitmap(pngFile);
        await Avalonia.Input.Platform.ClipboardExtensions.SetBitmapAsync(clipboard, image);
        _image?.Dispose();
        _image = image;
    });

    private static Avalonia.Input.Platform.IClipboard? Clipboard() =>
        App.Instance.MainWindow is { } window ? TopLevel.GetTopLevel(window)?.Clipboard : null;

}
