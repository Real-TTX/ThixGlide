using Avalonia;
using Avalonia.Controls;
using MatDesktop;
using ThixGlide.Core.Business;
using ThixGlide.Core.Input;

namespace ThixGlide;

internal static class Program
{
    /// <summary>
    /// One program for everything (App decides): the application and - on Windows - its setup.
    /// The application ends through "Beenden" (tray / menu bar) – when its window closes only with "Anwendung ins Tray minimieren" off
    /// (TrayBehavior).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // "Jetzt neu starten" of the setting Language: wait until the old process has ended, so this one is the first instance.
        args = MatDesktop.MatRestart.WaitForPrevious(args);

        // The Windows sign-in service ("--secure-input-service", LocalSystem), its helper on the secure desktop ("--secure-input-helper", SYSTEM in
        // a session) and the elevated jobs ("--elevated <job.json> <sha256>") come first: no window, no settings, no single instance – and the
        // service and its helper keep their log in the admin-only service folder before anything reads the data folder.
        if (OperatingSystem.IsWindows() && args.Length > 0 && args[0] is SecureInputService.ServiceArgument or SecureInputService.HelperArgument)
        {
            var isHelper = args[0] == SecureInputService.HelperArgument;
            var programFolder = Path.GetDirectoryName(Environment.ProcessPath) ?? SecureInputService.ServiceFolder;
            Environment.SetEnvironmentVariable(ThixGlide.Core.Infrastructure.AppPaths.DataDirectoryVariable,
                Path.Combine(programFolder, isHelper ? "data-helper" : "data"));
            ThixGlide.Core.Infrastructure.ProblemReports.Install(showMessageBox: false);
            return isHelper ? SecureInputHelper.Run() : SecureInputWindowsService.Run();
        }

        if (args.Length > 0 && args[0] == ElevationService.HostArgument)
        {
            ThixGlide.Core.Infrastructure.ProblemReports.Install(showMessageBox: false);
            // the result messages of the job are shown by the program: in its language (the same person's settings; another admin account: the system)
            MatDesktop.MatLanguage.Apply(SettingsService.Get().Language);
            return args.Length >= 3 && OperatingSystem.IsWindows() ? ElevationService.RunHost(args[1], args[2]) : 2;
        }

        // First of all: no error ends ThixGlide without a report (and on Windows a message box).
        var isSnapshot = args.Contains(Snapshot.Argument);
        ThixGlide.Core.Infrastructure.ProblemReports.Install(showMessageBox: !args.Contains(SelfTest.Argument) && !isSnapshot);

        // The self test and the snapshots work in a fresh folder of their own (before anything reads the data folder).
        if (args.Contains(SelfTest.Argument) || isSnapshot)
        {
            Environment.SetEnvironmentVariable(ThixGlide.Core.Infrastructure.AppPaths.DataDirectoryVariable,
                Path.Combine(Path.GetTempPath(), isSnapshot ? "thixglide-snapshot" : "thixglide-self-test", Guid.NewGuid().ToString("N")));
        }

        // The snapshots draw the windows headless: no screen, no tray, no shortcut, no single-instance check.
        if (isSnapshot)
        {
            return Snapshot.Run(args);
        }

        // A Mac opens no window while its display sleeps (Avalonia cannot start): the start waits until somebody wakes it.
        MatDesktop.MatDisplay.WaitUntilOn(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Also used by the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseMatFonts()
            // "Anwendung ins Tray minimieren" on: it starts in the menu bar only, the Dock shows it while its window is open (TrayBehavior);
            // off: an ordinary app in the Dock.
            // DisableDefaultApplicationMenuItems: the menu of the program has its own items in German (ausblenden, beenden …), MatAppMenu.
            // Here and not with UseMatAppMenu(): Avalonia keeps only the last MacOSPlatformOptions, the two would undo each other.
            .With(new MacOSPlatformOptions { ShowInDock = !ThixGlide.Core.Business.SettingsService.Get().MinimizeToTray, DisableDefaultApplicationMenuItems = true })
            .With(new Win32PlatformOptions { OverlayPopups = true })
            .LogToTrace();
}
