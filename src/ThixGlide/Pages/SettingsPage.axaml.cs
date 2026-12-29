using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatCloud.Contract;
using MatDesktop;
using ThixGlide.Controls;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;
using ThixGlide.Dialogs;

namespace ThixGlide.Pages;

/// <summary>
/// The settings. Every change goes through the business layer (SettingsService, AutostartService, SyncService,
/// UpdateService), which checks values and policies; an error is shown at its field or above the tabs.
/// </summary>
public partial class SettingsPage : UserControl
{
    public const string GeneralTab = "general";
    public const string CloudTab = "cloud";
    public const string SharingTab = "sharing";
    public const string UpdatesTab = "updates";

    private bool _isLoading;
    private UpdateManifest? _availableUpdate;
    private CancellationTokenSource? _browserSignIn;
    private string? _browserAddress;

    public SettingsPage()
    {
        InitializeComponent();
        PolicyHint.Text = T(@"Administratoren können ThixGlide per Richtlinie einschränken (LockConfiguration, DisableCloud, DisableUpdates, DisableNetwork) – unter Windows in HKLM\SOFTWARE\Policies\ThixGlide, unter macOS per Konfigurationsprofil info.schmoldt.thixglide.",
            @"Administrators can restrict ThixGlide by policy (LockConfiguration, DisableCloud, DisableUpdates, DisableNetwork) – on Windows in HKLM\SOFTWARE\Policies\ThixGlide, on macOS with the configuration profile info.schmoldt.thixglide.");
        AutostartSwitch.IsCheckedChanged += (_, _) => Apply(() =>
        {
            if (AutostartSwitch.IsChecked == true)
            {
                AutostartService.Enable(App.ExecutablePath);
            }
            else
            {
                AutostartService.Disable();
            }
        });
        TrayRow.Description = TrayBehavior.Description;
        TraySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { MinimizeToTray = TraySwitch.IsChecked == true }));
        LanguageRow.LanguageChanged += (_, language) => Apply(() => SettingsService.Update(settings => settings with { Language = language }));
        LanguageRow.RestartRequested += (_, _) => App.Instance.Restart();
        ThemeChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Theme = (ThemeChoice)Math.Max(0, ThemeChoice.SelectedIndex) }));
        NotifySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { NotifyOnConnection = NotifySwitch.IsChecked == true }));
        ComputerNameBox.LostFocus += (_, _) => Apply(() =>
        {
            if ((ComputerNameBox.Text ?? "").Trim() != SettingsService.Get().ComputerName)
            {
                SettingsService.Update(settings => settings with { ComputerName = ComputerNameBox.Text ?? "" });
            }
        });
        SharingSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.SetSharing(SharingSwitch.IsChecked == true));
        RequestsSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { AcceptRequests = RequestsSwitch.IsChecked == true }));
        DiscoverySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { IsDiscoveryEnabled = DiscoverySwitch.IsChecked == true }));
        HidePointerSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { HidePointerWhileAway = HidePointerSwitch.IsChecked == true }));
        DelayBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { SwitchDelayMilliseconds = (int)(DelayBox.Value ?? 0) }));
        CornerBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CornerSize = (int)(CornerBox.Value ?? 0) }));
        SwitchKeyChoice.ItemsSource = new[] { T("Ohne Taste", "No key"),Texts.SwitchKeyName(SwitchKey.Control), Texts.SwitchKeyName(SwitchKey.Alt), Texts.SwitchKeyName(SwitchKey.Shift) };
        SwitchKeyChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { SwitchKey = (SwitchKey)Math.Max(0, SwitchKeyChoice.SelectedIndex) }));
        PortBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Port = (int)(PortBox.Value ?? GlideProtocol.DefaultPort) }));
        GlideEngine.StatusChanged += (_, _) => Ui.Post(LoadInput);
        CheckUpdatesSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CheckForUpdates = CheckUpdatesSwitch.IsChecked == true }));
        AutoInstallSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = AutoInstallSwitch.IsChecked == true }));

        SettingsService.Changed += (_, _) => Ui.Post(Load);
        SyncService.StatusChanged += (_, _) => Ui.Post(LoadCloud);
        UpdateCoordinator.Checked += (_, result) => ShowUpdateResult(result);
        Load();
    }

    /// <summary>A sign-in in the browser is waiting for its confirmation (the main window stays open meanwhile).</summary>
    public bool IsSigningInInBrowser => _browserSignIn is not null;

    public void SelectTab(string tab) => Tabs.SelectedItem = tab switch
    {
        CloudTab => CloudTabItem,
        SharingTab => SharingTabItem,
        UpdatesTab => UpdatesTabItem,
        _ => GeneralTabItem,
    };

    /// <summary>Shows the stored settings (again after every change, also from the tray or the sidebar).</summary>
    private void Load()
    {
        _isLoading = true;
        try
        {
            var settings = SettingsService.Get();
            var locked = AccessPolicy.IsConfigurationLocked;
            PolicyNote.IsVisible = locked || AccessPolicy.IsCloudDisabled || AccessPolicy.AreUpdatesDisabled || AccessPolicy.IsNetworkDisabled;

            AutostartSwitch.IsChecked = AutostartService.IsEnabled();
            AutostartSwitch.IsEnabled = AutostartService.IsSupported && !locked;
            TraySwitch.IsChecked = settings.MinimizeToTray;
            TraySwitch.IsEnabled = !locked;
            ThemeChoice.SelectedIndex = (int)settings.Theme;
            LanguageRow.Show(settings.Language);
            NotifySwitch.IsChecked = settings.NotifyOnConnection;
            if (!ComputerNameBox.IsFocused)
            {
                ComputerNameBox.Text = settings.ComputerName;
                ComputerNameBox.Watermark = AppInfo.MachineName;
            }

            SharingSwitch.IsChecked = settings.IsSharingEnabled;
            RequestsSwitch.IsChecked = settings.AcceptRequests;
            DiscoverySwitch.IsChecked = settings.IsDiscoveryEnabled;
            HidePointerSwitch.IsChecked = settings.HidePointerWhileAway;
            DelayBox.Value = settings.SwitchDelayMilliseconds;
            CornerBox.Value = settings.CornerSize;
            SwitchKeyChoice.SelectedIndex = (int)settings.SwitchKey;
            PortBox.Value = settings.Port;
            HidePointerSwitch.IsEnabled = !locked && OperatingSystem.IsWindows();

            foreach (var control in new Control[] { ThemeChoice, LanguageRow, NotifySwitch, ComputerNameBox, RequestsSwitch, DiscoverySwitch, DelayBox, CornerBox, SwitchKeyChoice, PortBox, CheckUpdatesSwitch, AutoInstallSwitch })
            {
                control.IsEnabled = !locked;
            }

            CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
            AutoInstallSwitch.IsChecked = settings.InstallUpdatesAutomatically;
            InstalledVersionText.Text = MatVersion.Value(AppInfo.Version, AppInfo.Channel);
            ChannelText.Text = AppInfo.Channel switch
            {
                "release" => T("Release (Branch main)", "Release (branch main)"),
                "nightly" => T("Nightly (Branch dev)", "Nightly (branch dev)"),
                _ => T("Lokaler Build – keine Updates", "Local build – no updates"),
            };
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            CheckUpdatesSwitch.IsEnabled = AutoInstallSwitch.IsEnabled = UpdateService.CanUpdate && !locked;
            LauncherManagedCard.IsVisible = LauncherLink.IsManaged;

            DataFolderRow.Description = AppPaths.DataDirectory;
            LogFolderRow.Description = AppPaths.LogDirectory;
            LoadCloud();
            LoadInput();
            LoadSecureInput();
        }
        finally
        {
            _isLoading = false;
        }
    }

    /// <summary>The state of the input: a problem (the permission of macOS, a port in use) and the button that asks for the permission.</summary>
    private void LoadInput()
    {
        var problem = GlideEngine.Status.Problem;
        PermissionRow.IsVisible = OperatingSystem.IsMacOS();
        if (problem is not null)
        {
            InputMessage.Show(problem, InfoSeverity.Warning);
        }
        else if (!SettingsService.Get().IsSharingEnabled)
        {
            InputMessage.Show(T("Teilen ist ausgeschaltet: Maus und Tastatur bleiben auf diesem Computer.", "Sharing is switched off: mouse and keyboard stay on this computer."), InfoSeverity.Info);
        }
        else
        {
            InputMessage.Hide();
        }
    }

    /// <summary>The sign-in service (Windows): its state is asked off the UI thread (up to half a second while it runs).</summary>
    private async void LoadSecureInput()
    {
        SecureInputRow.IsVisible = SecureInputService.IsSupported;
        if (!SecureInputService.IsSupported)
        {
            return;
        }

        var status = await Task.Run(SecureInputService.GetStatus);
        ShowSecureInput(status);
    }

    private void ShowSecureInput(SecureInputStatus status)
    {
        SecureInputRow.Description = F("Windows lässt Programme nicht in die Kennwort-Eingabe tippen. Ein kleiner Dienst (einmal mit Administratorrechten " +
                                       "eingerichtet) tippt dort, solange dieser Computer gesperrt ist. {0}",
                                       "Windows does not let programs type into the password field. A small service (set up once with administrator rights) " +
                                       "types there while this computer is locked. {0}", status.Message);
        SecureInputInstallButton.IsVisible = status.CanInstall || status.CanUpdate;
        SecureInputInstallLabel.Text = status.CanInstall ? T("Einrichten …", "Set up …") : T("Aktualisieren …", "Update …");
        SecureInputRemoveButton.IsVisible = status.IsInstalled;
        SecureInputInstallButton.IsEnabled = !AccessPolicy.IsConfigurationLocked;
    }

    private async void OnSecureInputInstallClick(object? sender, RoutedEventArgs e) =>
        await RunSecureInputJob(path => SecureInputService.InstallAsync(path));

    private async void OnSecureInputRemoveClick(object? sender, RoutedEventArgs e) =>
        await RunSecureInputJob(path => SecureInputService.RemoveAsync(path));

    private async Task RunSecureInputJob(Func<string, Task<ElevatedResult>> job)
    {
        if (Environment.ProcessPath is not { } path)
        {
            return;
        }

        SecureInputInstallButton.IsEnabled = SecureInputRemoveButton.IsEnabled = false;
        try
        {
            var result = await job(path);
            InputMessage.Show(result.Message, result.Success ? InfoSeverity.Success : InfoSeverity.Error);
        }
        catch (BusinessException exception)
        {
            InputMessage.Show(exception.Message, InfoSeverity.Warning);
        }
        finally
        {
            SecureInputRemoveButton.IsEnabled = true;
            ShowSecureInput(await Task.Run(SecureInputService.GetStatus));
        }
    }

    private void OnPermissionClick(object? sender, RoutedEventArgs e)
    {
        GlideEngine.Input?.RequestPermission();
        InputMessage.Show(T("Erlaube ThixGlide in den Systemeinstellungen unter „Bedienungshilfen“ und starte ThixGlide danach neu.",
            "Allow ThixGlide in System Settings under “Accessibility” and then restart ThixGlide."), InfoSeverity.Info);
    }

    private void LoadCloud()
    {
        var cloud = SettingsService.Get().Cloud;
        var status = SyncService.Status;
        CloudLogin.IsVisible = !cloud.IsConnected;
        CloudConnected.IsVisible = cloud.IsConnected;
        CloudLogin.IsEnabled = !AccessPolicy.IsCloudDisabled;
        if (AccessPolicy.IsCloudDisabled)
        {
            CloudMessage.Show(T("Von deiner Organisation festgelegt: die Cloud-Synchronisierung ist ausgeschaltet (Richtlinie DisableCloud).",
                "Set by your organization: cloud sync is switched off (policy DisableCloud)."), InfoSeverity.Warning);
        }
        else if (status.State == CloudState.SignedOut)
        {
            CloudMessage.Show(status.Message, InfoSeverity.Warning);
        }

        if (!cloud.IsConnected)
        {
            if (string.IsNullOrEmpty(ServerUrlBox.Text))
            {
                ServerUrlBox.Text = cloud.ServerUrl.Length > 0 ? cloud.ServerUrl : SyncService.DefaultServerUrl;
            }

            if (string.IsNullOrEmpty(UserNameBox.Text))
            {
                UserNameBox.Text = cloud.UserName;
            }

            if (string.IsNullOrEmpty(DeviceNameBox.Text))
            {
                DeviceNameBox.Text = cloud.DeviceName.Length > 0 ? cloud.DeviceName : AppInfo.MachineName;
            }

            return;
        }

        ServerUrlBox.Text = cloud.ServerUrl; // not shown now: after signing out the sign-in starts with it
        CloudServerText.Text = cloud.ServerUrl;
        CloudAccountText.Text = cloud.DisplayName.Length > 0 && cloud.DisplayName != cloud.UserName ? $"{cloud.DisplayName} ({cloud.UserName})" : cloud.UserName;
        CloudDeviceText.Text = cloud.DeviceName;
        CloudStateText.Text = status.Message;
        CloudLastSyncText.Text = status.LastSync is { } last ? Ui.FormatDateTime(last) : "–";
    }

    private void Apply(Action change)
    {
        if (_isLoading)
        {
            return;
        }

        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private async Task ApplyAsync(Func<Task> change)
    {
        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            await change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private void ShowError(string message, string? field)
    {
        if (!FormErrors.ShowError(this, field, message))
        {
            PageMessage.Show(message, InfoSeverity.Error);
        }
    }

    /// <summary>The first way: MatCloud shows a code, the browser opens, the person confirms it there; ThixGlide waits (Abbrechen ends it).</summary>
    private async void OnBrowserConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_browserSignIn is not null)
        {
            return;
        }

        CloudMessage.Hide();
        FormErrors.ShowError(this, null, "");
        _browserSignIn = new CancellationTokenSource();
        ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = false;
        try
        {
            if (await SyncService.ConnectInBrowserAsync(ServerUrlBox.Text ?? "", DeviceNameBox.Text ?? "", start => Ui.Post(() => ShowBrowserCode(start)),
                    Ui.OpenExternal, _browserSignIn.Token))
            {
                CloudMessage.Show(T("Verbunden. Deine Computer und Kopplungen werden jetzt mit der Cloud abgeglichen.",
                    "Connected. Your computers and pairings are now synced with the cloud."), InfoSeverity.Success);
            }
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            _browserSignIn.Dispose();
            _browserSignIn = null;
            ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = true;
            ShowSignInWay(password: false);
            LoadCloud();
        }
    }

    /// <summary>The code of a started sign-in in the browser, big, with the hint to confirm it there.</summary>
    internal void ShowBrowserCode(DeviceLinkStart start)
    {
        _browserAddress = start.VerificationUrl;
        BrowserCodeText.Text = start.Code;
        BrowserSignIn.IsVisible = PasswordSignIn.IsVisible = false;
        BrowserCode.IsVisible = true;
        FocusAfterLayout(CancelLinkButton);
    }

    /// <summary>The way to sign in: in the browser (first) or with user name and password (second).</summary>
    internal void ShowSignInWay(bool password)
    {
        BrowserCode.IsVisible = false;
        BrowserSignIn.IsVisible = !password;
        PasswordSignIn.IsVisible = password;
        BrowserConnectButton.IsDefault = !password;
        ConnectButton.IsDefault = password;
    }

    private void OnShowPasswordSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: true);
        FocusAfterLayout(string.IsNullOrEmpty(UserNameBox.Text) ? UserNameBox : PasswordBox);
    }

    private void OnShowBrowserSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: false);
        FocusAfterLayout(BrowserConnectButton);
    }

    /// <summary>A control that has just become visible takes the focus once it is laid out (before that it cannot).</summary>
    private static void FocusAfterLayout(Control control) =>
        Dispatcher.UIThread.Post(() => control.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

    private void OnOpenLinkClick(object? sender, RoutedEventArgs e)
    {
        if (_browserAddress is not null)
        {
            Ui.OpenExternal(_browserAddress);
        }
    }

    private void OnCancelLinkClick(object? sender, RoutedEventArgs e) => _browserSignIn?.Cancel();

    /// <summary>The second way: user name and password of a local account of MatCloud.</summary>
    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        CloudMessage.Hide();
        try
        {
            FormErrors.ShowError(this, null, "");
            await SyncService.ConnectAsync(ServerUrlBox.Text ?? "", UserNameBox.Text ?? "", PasswordBox.Text ?? "", DeviceNameBox.Text ?? "");
            PasswordBox.Text = "";
            CloudMessage.Show(T("Verbunden. Deine Computer und Kopplungen werden jetzt mit der Cloud abgeglichen.",
                "Connected. Your computers and pairings are now synced with the cloud."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            LoadCloud();
        }
    }

    private void OnSyncNowClick(object? sender, RoutedEventArgs e) => SyncService.Kick();

    private void OnOpenCloudClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(SettingsService.Get().Cloud.ServerUrl);

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Von der Cloud abmelden?", "Sign out of the cloud?"),
                T("Dieser Computer wird aus deinem Cloud-Konto entfernt und gleicht nicht mehr ab. Deine Daten auf diesem Computer bleiben erhalten.",
                    "This computer is removed from your cloud account and no longer syncs. Your data on this computer is kept."),
                T("Abmelden", "Sign out"), isDestructive: true))
        {
            return;
        }

        await SyncService.DisconnectAsync();
        CloudMessage.Show(T("Abgemeldet.", "Signed out."), InfoSeverity.Info);
        LoadCloud();
    }

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            ShowUpdateResult(await UpdateCoordinator.CheckAsync());
        }
        catch (BusinessException exception)
        {
            UpdateMessage.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Ui.FormatDateTime(last) : "–";
        }
    }

    private void ShowUpdateResult(UpdateCheckResult result)
    {
        _availableUpdate = result.Manifest;
        InstallUpdateButton.IsVisible = result is { IsUpdateAvailable: true, CanInstall: true }; // else the message names the way
        UpdateMessage.Show(result.Message, result.HasFailed ? InfoSeverity.Warning : result.IsUpdateAvailable ? InfoSeverity.Success : InfoSeverity.Info);
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null)
        {
            return;
        }

        InstallUpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        try
        {
            await UpdateCoordinator.InstallAsync(_availableUpdate, new Progress<double>(value => UpdateProgress.Value = value), showWindow: true);
        }
        catch (Exception exception)
        {
            // whatever went wrong (a blocked installer, a timeout, no right to write): say so here, the page stays usable for another try
            if (exception is not (BusinessException or HttpRequestException or IOException))
            {
                Log.Error("Installing the update failed", exception);
            }

            UpdateMessage.Show(F("Das Update ist fehlgeschlagen: {0}", "The update failed: {0}", exception.Message), InfoSeverity.Error);
            InstallUpdateButton.IsEnabled = true;
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            UpdateProgress.IsVisible = false;
        }
    }

    /// <summary>An app MatLauncher keeps up to date: its page in the launcher (MatLauncher docs/MANAGED-APPS.md).</summary>
    private void OnShowInLauncherClick(object? sender, RoutedEventArgs e) => LauncherLink.ShowInLauncher();

    private void OnReleasePageClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(UpdateService.ReleasePageUrl(AppInfo.IsLocalBuild ? "release" : AppInfo.Channel));

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AppPaths.DataDirectory);

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Ui.OpenExternal(AppPaths.LogDirectory);
    }
}
