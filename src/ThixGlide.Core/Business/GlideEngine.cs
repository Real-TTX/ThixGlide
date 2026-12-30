using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;
using ThixGlide.Core.Platform;

namespace ThixGlide.Core.Business;

/// <summary>Where mouse and keyboard are right now.</summary>
public enum GlideMode
{
    /// <summary>On this computer.</summary>
    Local,

    /// <summary>This computer's mouse and keyboard work on another computer.</summary>
    Sending,

    /// <summary>Another computer's mouse and keyboard work here.</summary>
    Receiving,
}

/// <summary>A connected computer: <paramref name="IsPaused"/> – it paused (nothing glides to it); <paramref name="RoundTrip"/> – milliseconds (null: not measured).</summary>
public sealed record LinkInfo(Guid ComputerId, string Name, ComputerPlatform Platform, string Address, DateTimeOffset ConnectedAt, bool IsOutgoing,
    bool IsPaused = false, double? RoundTrip = null);

/// <summary>What ThixGlide does right now (title bar, tray, overview).</summary>
/// <param name="IsPaused">This computer paused: nothing glides to or from it (<see cref="GlideEngine.SetPaused"/>).</param>
public sealed record GlideStatus(bool IsRunning, GlideMode Mode, Guid? ActiveComputerId, string ActiveComputerName, IReadOnlyList<LinkInfo> Links, string? Problem,
    bool IsPaused = false)
{
    public static GlideStatus Stopped { get; } = new(false, GlideMode.Local, null, "", [], null);
}

/// <summary>The clipboard of the app (Avalonia's), for what goes along with the mouse: text, copied files, an image.</summary>
public interface IClipboardBridge
{
    Task<string?> GetTextAsync();

    Task SetTextAsync(string text);

    /// <summary>Copied files and folders (local paths; null: none).</summary>
    Task<IReadOnlyList<string>?> GetFilesAsync() => Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>An image of the clipboard as PNG (null: no image).</summary>
    Task<byte[]?> GetImageAsync() => Task.FromResult<byte[]?>(null);

    Task SetFilesAsync(IReadOnlyList<string> paths) => Task.CompletedTask;

    Task SetImageAsync(string pngFile) => Task.CompletedTask;

    /// <summary>A number that changes whenever the clipboard changes (0: unknown – then everything goes every time).</summary>
    long ChangeCount => 0;
}

/// <summary>
/// The windows of dragging files (the app's). The <b>catcher</b>: a small window under the pointer at an edge – a drag of files over it tells
/// which files; it stays under the parked pointer while the mouse is elsewhere, so the drag of this computer goes on over it and lands on it
/// when the button is let go elsewhere. The <b>badge</b>: next to the pointer of a computer the files were carried to.
/// </summary>
public interface IDragBridge
{
    /// <summary>Shows the catcher under (x, y): the files a drag brings over it (local paths), or null after <paramref name="timeout"/>.</summary>
    Task<IReadOnlyList<string>?> CatchAsync(int x, int y, string text, TimeSpan timeout);

    /// <summary>The drag of this computer goes on over the catcher at (x, y) while the mouse is elsewhere.</summary>
    void Hold(int x, int y, string text);

    /// <summary>The files were let go elsewhere: the catcher takes the drop of this computer (button up over it), then hides.</summary>
    void Finish();

    /// <summary>The drag goes on here (the mouse came home): the catcher hides at once.</summary>
    void Hide();

    /// <summary>The files another computer's pointer carries here: a badge next to (x, y) – null hides it.</summary>
    void ShowCarried(string? text, int x, int y);
}

/// <summary>
/// The heart of ThixGlide: it listens for other computers, calls the paired ones, and moves mouse and keyboard between them.
///
/// <b>Here → there.</b> The input layer reports every move of the pointer; at an edge of the desktop with a connected computer next to this one
/// in the arrangement (not in a corner, after the delay), mouse and keyboard go there: the layer captures (this pointer stands still and hides),
/// the other computer gets "Enter" with the edge and the place along it, then every move, button, wheel and key. Ctrl+Alt+Esc brings them back.
///
/// <b>There.</b> The computer that receives moves its own pointer and checks its own edges: past an edge it says "Leave" – the computer with
/// the mouse decides where it goes next (back home, or on to the neighbour of that computer: a row of three works). When the mouse or touchpad
/// of the receiving computer moves on (<see cref="GiveBackDistance"/>), it says Release: the person works there now, the mouse goes home. After
/// the mouse went home, the edge it left through does not glide until the pointer there was away from it once.
///
/// <b>Connections.</b> Every 3 s the engine calls the enabled, paired computers it has no connection to (the address seen in the network first,
/// then those of the record); a computer that calls is checked by <see cref="PairingService.Decide"/>. Two connections between the same computers
/// (both called at once) keep the one the computer with the smaller id made.
/// </summary>
public static class GlideEngine
{
    private static readonly object Gate = new();

    /// <summary>
    /// Pausing and adopting a link: a new link is added and hears the pause in one step, a pause reaches the links of that moment in one step –
    /// a link adopted while pausing hears Paused exactly once, never a stale state after a newer one.
    /// </summary>
    private static readonly object PauseGate = new();

    private static readonly ConcurrentDictionary<Guid, GlideLink> Links = new();
    private static readonly ConcurrentDictionary<Guid, (DateTimeOffset NextTry, int Failures)> Backoff = new();
    private static readonly ConcurrentDictionary<Guid, byte> Calling = new();
    private static readonly HashSet<ushort> ModifiersDown = [];

    /// <summary>The connected computers that paused: no glide to them (a mouse stops at their edge).</summary>
    private static readonly ConcurrentDictionary<Guid, byte> PausedPeers = new();

    /// <summary>This computer paused: nothing glides to or from it (kept while the app runs, also when the engine starts again).</summary>
    private static bool _paused;

    private static (string Line, long At) _loggedOnce = ("", 0);

    /// <summary>The key of a glide was held here when the capture began (its key up comes captured; until then it counts as held).</summary>
    private static bool _switchKeyFromHere;

    /// <summary>Windows let go of the key of the glide locally when the capture began (<see cref="TakeSwitchKeyAlong"/>).</summary>
    private static bool _switchKeyLetGoHere;

    /// <summary>Since the capture began: the modifiers whose key down came captured and whose key up has not (held over there now).</summary>
    private static readonly HashSet<ushort> CapturedModifiersDown = [];

    /// <summary>
    /// Since the capture began: modifiers held here before it whose key up came captured – the system here never saw it go up (the tap / hook
    /// swallowed it) and still holds the key. Let go of when the capture ends (<see cref="EndCapture"/>): a Control stuck on a Mac made every click a right click.
    /// </summary>
    private static readonly HashSet<ushort> ModifiersHeldHere = [];

    /// <summary>While receiving: when Leave was said last (it is said again while the pointer keeps pressing – the key may be held now).</summary>
    private static long _leaveSaidAt;
    private static IInputPlatform? _input;
    private static TcpListener? _listener;

    /// <summary>The UDP socket on the port of the connections: the moves of every link as datagrams (null: not free – moves on the links).</summary>
    private static DatagramSocket? _datagrams;
    private static CancellationTokenSource? _stop;
    private static GlideMode _mode = GlideMode.Local;
    private static Guid? _active;
    private static string? _problem;
    private static bool _running;

    /// <summary>While receiving: the edge the pointer presses against and Leave was said for (null: none) – once per push.</summary>
    private static ScreenEdge? _leaveEdge;

    /// <summary>
    /// While receiving: where the pointer of this computer is – where ThixGlide put it, or where the touchpad here moved it. Kept here instead of
    /// asked from the system after every move (that answer may lag behind or fail, and the pointer would stick).
    /// </summary>
    private static (int X, int Y) _pointer;

    private static int _movesLogged;

    /// <summary>While receiving: how far the mouse or touchpad of this computer moved since the other mouse came in (|dx| + |dy|).</summary>
    private static int _localMoved;

    /// <summary>
    /// The edge the mouse of another computer went home through: no glide there until the pointer of this computer was away from it once. The
    /// pointer still stands at that edge – the slightest touch of the touchpad would send this computer's mouse over at once, hide its pointer
    /// and leave the other computer receiving: neither mouse would glide any more.
    /// </summary>
    private static ScreenEdge? _disarmedEdge;

    private static long _atEdgeSince;
    private static ScreenEdge? _atEdge;
    private static IReadOnlyList<Computer> _computers = [];
    private static Computer? _self;

    /// <summary>The left button of this computer's own mouse is down (not captured): a drag may be going on here.</summary>
    private static bool _localLeftDown;

    /// <summary>While receiving: the left button of the mouse that is here is down (a drag on this computer, done with that mouse).</summary>
    private static bool _remoteLeftDown;

    /// <summary>A catcher is out at an edge of this computer (one at a time).</summary>
    private static bool _catching;

    /// <summary>The files of a drag on this computer while the pointer is elsewhere: offered, held over the catcher until the button goes up.</summary>
    private static OfferSummary? _carried;

    /// <summary>Files another computer's pointer brought here (or this computer's mouse brought home): fetched when the left button goes up.</summary>
    private static IncomingOffer? _incoming;

    /// <summary><see cref="_incoming"/> came home with this computer's own mouse: its button goes up here (a local event).</summary>
    private static bool _incomingHome;

    /// <summary>The change count of the clipboard right after another computer filled it (it is not sent back).</summary>
    private static long _clipboardFromRemote;

    /// <summary>The change count of the clipboard whose files or image went to a computer (they are not sent again).</summary>
    private static readonly ConcurrentDictionary<Guid, long> ClipboardSentTo = new();

    /// <summary>How long a catcher waits for a drag of files.</summary>
    private static readonly TimeSpan CatchTimeout = TimeSpan.FromMilliseconds(700);

    static GlideEngine() => ComputerService.ArrangementChanged += (_, _) => ShareArrangement();

    /// <summary>The app's clipboard (null: nothing of the clipboard travels).</summary>
    public static IClipboardBridge? Clipboard { get; set; }

    /// <summary>The app's windows of dragging files (null: files are not dragged over the edge).</summary>
    public static IDragBridge? Drag { get; set; }

    /// <summary>Raised when <see cref="Status"/> changes (any thread).</summary>
    public static event EventHandler<GlideStatus>? StatusChanged;

    /// <summary>A computer connected (any thread).</summary>
    public static event EventHandler<LinkInfo>? Connected;

    /// <summary>A computer went, with the reason (any thread).</summary>
    public static event EventHandler<(LinkInfo Link, string Reason)>? Disconnected;

    /// <summary>The status the snapshots show (null: the real one).</summary>
    internal static GlideStatus? StatusForSnapshots { get; set; }

    public static GlideStatus Status
    {
        get
        {
            if (StatusForSnapshots is { } pinned)
            {
                return pinned;
            }

            lock (Gate)
            {
                var name = _active is { } id ? Links.TryGetValue(id, out var link) ? link.Peer.Name : _computers.FirstOrDefault(c => c.Id == id)?.Name ?? "" : "";
                return new GlideStatus(_running, _mode, _active, name, LinkInfos(), _problem, _paused);
            }
        }
    }

    /// <summary>
    /// So far (|dx| + |dy| pixels) the mouse or touchpad of this computer moves while another computer's mouse is here, and that mouse goes home:
    /// the person works here now. A smaller touch only moves the pointer (the other mouse goes on from there).
    /// </summary>
    public const int GiveBackDistance = 40;

    public static bool IsRunning => _running;

    public static bool IsConnected(Guid computerId) => Links.TryGetValue(computerId, out var link) && !link.IsClosed;

    /// <summary>The input layer (tests, the settings page: the permission of macOS).</summary>
    public static IInputPlatform? Input => _input;

    /// <summary>Starts listening, calling and reading the input (when sharing is on). Safe to call again: it restarts.</summary>
    public static void Start()
    {
        Stop();
        var settings = SettingsService.Get();
        _self = ComputerService.EnsureOwnRecord();
        RefreshComputers();
        if (!settings.IsSharingEnabled)
        {
            SetProblem(null);
            Raise();
            return;
        }

        if (OperatingSystem.IsLinux() && DeviceIdentity.IsLocked)
        {
            StartWhenKeyringIsOpen();
            return;
        }

        lock (Gate)
        {
            _stop = new CancellationTokenSource();
            _running = true;
            _mode = GlideMode.Local;
            _active = null;
            _disarmedEdge = null;
            _localMoved = 0;
            _localLeftDown = _remoteLeftDown = _catching = _incomingHome = false;
            _carried = null;
            _incoming = null;
        }

        var token = _stop.Token;
        string? problem = null;
        try
        {
            _listener = new TcpListener(IPAddress.Any, settings.Port);
            _listener.Start();
            BackgroundWork.Run(() => AcceptAsync(_listener, token), token);
        }
        catch (SocketException exception)
        {
            problem = F("Port {0} ist belegt ({1}) – andere Computer können diesen nicht erreichen. Einstellungen › Eingabe › Port.",
                "Port {0} is in use ({1}) – other computers cannot reach this one. Settings › Sharing › Port.", settings.Port, exception.SocketErrorCode);
            Log.Warning($"Listener: {exception.Message}");
            _listener = null;
        }

        try
        {
            _datagrams = new DatagramSocket(settings.Port, SettingsService.ComputerId);
            _datagrams.Received += OnDatagram;
            _datagrams.Start();
        }
        catch (SocketException exception)
        {
            // not fatal: the moves go on the links (as before datagrams)
            Log.Warning($"UDP port {settings.Port} is not free ({exception.SocketErrorCode}): moves go on the connections");
            _datagrams = null;
        }

        _input = InputPlatforms.Create();
        _input.HidePointerWhileCapturing = settings.HidePointerWhileAway;
        // a problem of the input even when it started (a remote desktop session: nobody sees the pointer)
        _input.Start(new Sink());
        problem = _input.Problem ?? problem;

        if (settings.IsDiscoveryEnabled && !AccessPolicy.IsNetworkDisabled)
        {
            DiscoveryService.Start(settings.Port);
        }

        BackgroundWork.Run(() => CallLoopAsync(token), token);
        SetProblem(problem);
        Log.Info($"Glide engine started on port {settings.Port} (ThixGlide {AppInfo.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
                 $"desktop {Describe(_input.Screens)}{(problem is null ? "" : $", problem: {problem}")})");
        Raise();
    }

    /// <summary>No computer connects without the key of this one: the desktop asks for the password of its keyring, and the engine starts as soon as that is open.</summary>
    [SupportedOSPlatform("linux")]
    private static void StartWhenKeyringIsOpen()
    {
        CancellationToken stop;
        lock (Gate)
        {
            _stop = new CancellationTokenSource();
            stop = _stop.Token;
        }

        Log.Info("The keyring is closed: sharing starts when it is open");
        SetProblem(DeviceIdentity.KeyringLocked);
        Raise();
        BackgroundWork.Run(async () =>
        {
            if (!await LinuxApp.WaitForKeyringAsync(stop))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop); // opened just now – or the key lies in another closed one
            }

            if (!stop.IsCancellationRequested)
            {
                Start();
            }
        }, stop);
    }

    /// <summary>Stops everything: the connections end (the others hear "Bye"), the input is let go.</summary>
    public static void Stop()
    {
        CancellationTokenSource? stop;
        lock (Gate)
        {
            stop = _stop;
            _stop = null;
            _running = false;
            _mode = GlideMode.Local;
            _active = null;
            _problem = null;
        }

        stop?.Cancel();
        foreach (var link in Links.Values)
        {
            link.Send(GlideMessage.Simple(MessageKind.Bye));
        }

        if (!Links.IsEmpty)
        {
            Thread.Sleep(100);
        }

        foreach (var link in Links.Values)
        {
            link.Close(T("ThixGlide wurde beendet.", "ThixGlide was quit."));
        }

        Links.Clear();
        Backoff.Clear();
        _listener?.Stop();
        _listener = null;
        _datagrams?.Dispose();
        _datagrams = null;
        _input?.Dispose();
        _input = null;
        DiscoveryService.Stop();
        lock (Gate)
        {
            ModifiersDown.Clear();
        }

        Raise();
    }

    /// <summary>The computers changed (a page, the cloud): the arrangement the edges use is read again.</summary>
    public static void RefreshComputers()
    {
        var all = ComputerService.List();
        lock (Gate)
        {
            _computers = all;
            _self = all.FirstOrDefault(computer => computer.Id == SettingsService.ComputerId) ?? _self;
        }

        foreach (var link in Links.Values)
        {
            var record = all.FirstOrDefault(computer => computer.Id == link.Peer.ComputerId);
            if (record is null || !record.IsEnabled || !PairingService.IsTrusted(link.Peer.Fingerprint))
            {
                link.Send(GlideMessage.Simple(MessageKind.Bye));
                link.Close(record is null ? T("Der Computer wurde entfernt.", "The computer was removed.")
                    : !record.IsEnabled ? T("Der Computer wurde ausgeschaltet.", "The computer was switched off.") : T("Die Kopplung wurde entfernt.", "The pairing was removed."));
            }
        }

        Raise();
    }

    public static bool IsPaused => Volatile.Read(ref _paused);

    /// <summary>
    /// Pauses (or goes on): nothing glides to or from this computer – its mouse comes home, the mouse of another computer goes back, and the
    /// connected computers hear it (their mouse stops at the edge to this one). The connections and the clipboard stay.
    /// </summary>
    public static void SetPaused(bool paused)
    {
        GlideMode mode;
        lock (PauseGate)
        {
            lock (Gate)
            {
                if (_paused == paused)
                {
                    return;
                }

                _paused = paused;
                mode = _mode;
            }

            foreach (var link in Links.Values)
            {
                link.Send(GlideMessage.PausedState(paused));
            }
        }

        Log.Info(paused ? "Paused: nothing glides to or from this computer" : "Goes on: the mouse glides again");

        if (paused && mode == GlideMode.Sending)
        {
            ReturnHome();
        }
        else if (paused && mode == GlideMode.Receiving && _input is { } input)
        {
            GiveBack(input.Screens, "Paused");
        }

        Raise();
    }

    /// <summary>A line of the log that may come many times a second (Leave is said again while the pointer presses): once per 10 s.</summary>
    private static void LogOnce(string line)
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (line == _loggedOnce.Line && now - _loggedOnce.At < 10_000)
            {
                return;
            }

            _loggedOnce = (line, now);
        }

        Log.Info(line);
    }

    /// <summary>
    /// The key the settings want held for a glide is held (no key: true) – on this keyboard (<paramref name="captured"/> false: the system
    /// says), or while the mouse is elsewhere among the captured keys (or it was held here when the capture began).
    /// </summary>
    private static bool SwitchKeyHeld(bool captured)
    {
        var key = SettingsService.Get().SwitchKey;
        if (key == SwitchKey.None)
        {
            return true;
        }

        if (!captured)
        {
            return _input?.IsKeyDown(key) ?? false;
        }

        var variants = SwitchKeyVariants(key);
        lock (Gate)
        {
            return _switchKeyFromHere || variants.Any(ModifiersDown.Contains);
        }
    }

    /// <summary>The key (left and right) as HID usages.</summary>
    private static ushort[] SwitchKeyVariants(SwitchKey key) => key switch
    {
        SwitchKey.Control => [KeyMap.LeftControl, KeyMap.RightControl],
        SwitchKey.Alt => [KeyMap.LeftAlt, KeyMap.RightAlt],
        SwitchKey.Shift => [KeyMap.LeftShift, KeyMap.RightShift],
        _ => [],
    };

    /// <summary>
    /// The capture begins with the key of the glide held: it counts as held over there until its key up comes (captured). This computer lets go
    /// of it at once – else it stayed down here, its key up swallowed (Windows; a key up of the other hand's key does nothing).
    /// </summary>
    private static void TakeSwitchKeyAlong(IInputPlatform input)
    {
        var key = SettingsService.Get().SwitchKey;
        var held = key != SwitchKey.None && input.IsKeyDown(key);
        var letGo = held && OperatingSystem.IsWindows();
        lock (Gate)
        {
            _switchKeyFromHere = held;
            _switchKeyLetGoHere = letGo;
            CapturedModifiersDown.Clear();
            ModifiersHeldHere.Clear();
        }

        // macOS: the key stays down here until the capture ends (EndCapture lets go of it if its key up came captured)
        if (letGo)
        {
            if (key == SwitchKey.Alt)
            {
                // Alt down and up with nothing between opens the menu bar of the window in front: Ctrl in between masks it
                input.Key(KeyMap.LeftControl, true);
                input.Key(KeyMap.LeftControl, false);
            }

            foreach (var usage in SwitchKeyVariants(key))
            {
                input.Key(usage, false);
            }
        }
    }

    /// <summary>
    /// The capture ends (home, given back, an Enter crossing): a modifier held here when it began and let go of over there is let go of here
    /// too – its key up was swallowed, so the system here still held it (macOS: a stuck Control turned every click into a right click; Windows:
    /// a stuck Shift or Ctrl). A modifier held again over there and still held stays: its own key up comes here now.
    /// </summary>
    private static void EndCapture(IInputPlatform input)
    {
        input.IsCapturing = false;
        ushort[] stuck;
        lock (Gate)
        {
            stuck = [.. ModifiersHeldHere.Where(usage => !CapturedModifiersDown.Contains(usage)).Order()];
            ModifiersHeldHere.Clear();
            CapturedModifiersDown.Clear();
            _switchKeyLetGoHere = false;
        }

        if (stuck.Length == 0)
        {
            return;
        }

        if (OperatingSystem.IsWindows() && stuck.Any(usage => usage is KeyMap.LeftAlt or KeyMap.RightAlt))
        {
            // Alt down and up with nothing between opens the menu bar of the window in front: Ctrl in between masks it
            input.Key(KeyMap.LeftControl, true);
            input.Key(KeyMap.LeftControl, false);
        }

        foreach (var usage in stuck)
        {
            input.Key(usage, false);
        }

        Log.Info($"Capture ended: let go here of {stuck.Length} modifier(s) held when it began (their key up went over there)");
    }

    /// <summary>Mouse and keyboard back to this computer (Ctrl+Alt+Esc, the tray, a connection that ended).</summary>
    public static void ReturnHome()
    {
        Guid? previous;
        lock (Gate)
        {
            if (_mode != GlideMode.Sending)
            {
                return;
            }

            previous = _active;
            _mode = GlideMode.Local;
            _active = null;
        }

        if (previous is { } id && Links.TryGetValue(id, out var link))
        {
            link.Send(GlideMessage.Simple(MessageKind.Release));
        }

        DropCarried();
        if (_input is { } input)
        {
            EndCapture(input);
            var (x, y) = input.Screens.ParkingPoint;
            input.MovePointer(x, y);
        }

        Raise();
    }

    /// <summary>A connection of its own for files to or from <paramref name="peer"/> (its handshake done, the same key as the link).</summary>
    internal static async Task<(FrameStream Frames, TcpClient Client)> DialTransferAsync(PeerInfo peer, string purpose, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    await client.ConnectAsync(peer.Address, peer.Port > 0 ? peer.Port : GlideProtocol.DefaultPort, connectTimeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException();
                }
            }

            client.NoDelay = true;
            var frames = new FrameStream(client.GetStream());
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            var (other, _, _) = await GlideHandshake.CallAsync(frames, OwnHello() with { Purpose = purpose }, peer.Address, null, null, handshakeTimeout.Token);
            if (!string.Equals(other.Fingerprint, peer.Fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                frames.Dispose();
                throw new GlideConnectionException(F("Unter der Adresse von „{0}“ antwortet ein anderer Computer.", "Another computer answers at the address of “{0}”.", peer.Name));
            }

            return (frames, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Sends a message to a connected computer (false: not connected).</summary>
    internal static bool SendMessage(Guid computerId, GlideMessage message)
    {
        if (!Links.TryGetValue(computerId, out var link) || link.IsClosed)
        {
            return false;
        }

        link.Send(message);
        return true;
    }

    /// <summary>
    /// Calls a computer the person named (an address, optionally the pairing code it shows): pairs it – by its code at once, or by a request the
    /// person there allows (<paramref name="onWaiting"/> shows the comparison code meanwhile) – and keeps the connection.
    /// </summary>
    public static async Task<Computer> PairAsync(string address, int port, string? code, Action<string, string>? onWaiting, CancellationToken cancellationToken = default)
    {
        AccessPolicy.EnsureConfigurationEditable();
        AccessPolicy.EnsureNetworkAllowed();
        var host = ComputerService.ParseAddresses(address).FirstOrDefault()
                   ?? throw new BusinessException(T("Bitte die Adresse des Computers angeben (IP-Adresse oder Name im Netzwerk).",
                       "Please enter the address of the computer (IP address or name in the network)."), nameof(ComputerInput.Addresses));
        if (port is < SettingsService.MinPort or > SettingsService.MaxPort)
        {
            throw new BusinessException(F("Der Port liegt zwischen {0} und {1}.", "The port is between {0} and {1}.", SettingsService.MinPort, SettingsService.MaxPort), nameof(ComputerInput.Port));
        }

        if (code is not null)
        {
            code = GlideProtocol.NormalizeCode(code);
            if (code.Length != 6)
            {
                throw new BusinessException(T("Der Kopplungscode hat sechs Ziffern.", "The pairing code has six digits."), "Code");
            }
        }

        if (!SettingsService.Get().IsSharingEnabled)
        {
            throw new BusinessException(T("Teilen ist ausgeschaltet – bitte zuerst einschalten.", "Sharing is off – please switch it on first."));
        }

        if (DeviceIdentity.IsLocked)
        {
            throw new BusinessException(DeviceIdentity.KeyringLocked);
        }

        try
        {
            var (link, peer, firstAnswer, codeProven) = await CallAsync(host, port, code, (peerInfo, comparison) => onWaiting?.Invoke(peerInfo.Name, comparison), cancellationToken);
            Trust(peer, codeProven ? PairingMethod.Code : PairingMethod.Request);
            Log.Info($"Paired with {peer.Name} by {(codeProven ? "code" : firstAnswer == VerdictOutcome.Waiting ? "request" : "its own trust")}");
            Adopt(link);
            return ComputerService.Get(peer.ComputerId) ?? ComputerService.RecordPeer(peer);
        }
        catch (GlideConnectionException exception)
        {
            throw new BusinessException(exception.Message, exception.IsRefused ? "Code" : nameof(ComputerInput.Addresses));
        }
        catch (Exception exception) when (exception is SocketException or IOException or TimeoutException)
        {
            throw new BusinessException(F("{0}:{1} ist nicht erreichbar – läuft ThixGlide dort, und lässt die Firewall Port {1} durch?",
                "{0}:{1} cannot be reached – is ThixGlide running there, and does the firewall let port {1} through?", host, port), nameof(ComputerInput.Addresses));
        }
    }

    /// <summary>Calls a known computer now (the overview's "Verbinden").</summary>
    public static void ConnectNow(Guid computerId)
    {
        Backoff.TryRemove(computerId, out _);
        if (ComputerService.Get(computerId) is { } computer)
        {
            BackgroundWork.Run(() => TryCallAsync(computer, CancellationToken.None));
        }
    }

    // ---- Calling and answering ----------------------------------------------------------------------------------------

    private static async Task CallLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                foreach (var computer in ComputerService.Others())
                {
                    if (!computer.IsEnabled || !PairingService.IsTrusted(computer.Fingerprint) || IsConnected(computer.Id) || Calling.ContainsKey(computer.Id))
                    {
                        continue;
                    }

                    if (Backoff.TryGetValue(computer.Id, out var backoff) && backoff.NextTry > AppClock.UtcNow)
                    {
                        continue;
                    }

                    BackgroundWork.Run(() => TryCallAsync(computer, token), token);
                }

                await Task.Delay(TimeSpan.FromSeconds(3), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is BusinessException or IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                Log.Warning($"Call loop: {exception.Message}");
                await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None);
            }
        }
    }

    private static async Task TryCallAsync(Computer computer, CancellationToken token)
    {
        if (!Calling.TryAdd(computer.Id, 0))
        {
            return;
        }

        try
        {
            var addresses = new List<string>();
            if (DiscoveryService.Find(computer.Id) is { } seen)
            {
                addresses.Add(seen.Address);
            }

            addresses.AddRange(computer.Addresses.Where(address => !addresses.Contains(address, StringComparer.OrdinalIgnoreCase)));
            var port = DiscoveryService.Find(computer.Id)?.Port ?? computer.Port;
            foreach (var address in addresses)
            {
                if (token.IsCancellationRequested || IsConnected(computer.Id))
                {
                    return;
                }

                try
                {
                    var (link, peer, _, _) = await CallAsync(address, port, null, null, token);
                    if (token.IsCancellationRequested)
                    {
                        link.Close(T("ThixGlide wurde beendet.", "ThixGlide was quit."));
                        return;
                    }

                    if (peer.Fingerprint != computer.Fingerprint && !PairingService.IsTrusted(peer.Fingerprint))
                    {
                        link.Close(T("Unbekannter Schlüssel", "Unknown key"));
                        Log.Warning($"{address} answered with another key than {computer.Name}: not connected");
                        continue;
                    }

                    ComputerService.RecordPeer(peer);
                    Backoff.TryRemove(computer.Id, out _);
                    Adopt(link);
                    return;
                }
                catch (Exception exception) when (exception is SocketException or IOException or TimeoutException or GlideConnectionException or OperationCanceledException)
                {
                    if (exception is GlideConnectionException { IsRefused: true })
                    {
                        Log.Info($"{computer.Name} refused: {exception.Message}");
                    }
                }
            }

            var failures = Backoff.TryGetValue(computer.Id, out var known) ? known.Failures + 1 : 1;
            Backoff[computer.Id] = (AppClock.UtcNow + TimeSpan.FromSeconds(Math.Min(60, 3 * Math.Pow(2, Math.Min(failures, 5)))), failures);
        }
        finally
        {
            Calling.TryRemove(computer.Id, out _);
        }
    }

    private static async Task<(GlideLink Link, PeerInfo Peer, VerdictOutcome FirstAnswer, bool CodeProven)> CallAsync(string address, int port, string? code,
        Action<PeerInfo, string>? onWaiting, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    await client.ConnectAsync(address, port, connectTimeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException();
                }
            }

            var frames = new FrameStream(client.GetStream());
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? address;
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshakeTimeout.CancelAfter(GlideHandshake.RequestTimeout + TimeSpan.FromSeconds(20));
            var (peer, first, codeProven) = await GlideHandshake.CallAsync(frames, OwnHello(), remote, code, onWaiting, handshakeTimeout.Token);
            return (new GlideLink(peer with { Address = address }, frames, client, isOutgoing: true), peer with { Address = address }, first, codeProven);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task AcceptAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            BackgroundWork.Run(() => AnswerAsync(client, token), token);
        }
    }

    private static async Task AnswerAsync(TcpClient client, CancellationToken token)
    {
        var frames = new FrameStream(client.GetStream());
        var address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
        try
        {
            if (AccessPolicy.IsNetworkDisabled)
            {
                throw new GlideConnectionException("Netzwerk durch Richtlinie gesperrt");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(GlideHandshake.RequestTimeout + TimeSpan.FromSeconds(20));
            var peer = await GlideHandshake.AnswerAsync(frames, OwnHello(), address, caller => caller.Peer.Purpose is null ? PairingService.Decide(caller) : DecideTransfer(caller),
                timeout.Token);
            if (peer.Purpose is not null)
            {
                // a connection for files: it never becomes the link, and never asks the person
                BackgroundWork.Run(() => TransferService.ServeAsync(peer, frames, client), CancellationToken.None);
                return;
            }

            token.ThrowIfCancellationRequested(); // stopped while the computers shook hands: nothing is recorded any more
            ComputerService.RecordPeer(peer);
            Adopt(new GlideLink(peer, frames, client, isOutgoing: false));
        }
        catch (Exception exception) when (exception is SocketException or IOException or GlideConnectionException or OperationCanceledException or EndOfStreamException)
        {
            if (exception is GlideConnectionException glide)
            {
                Log.Info($"Connection from {address} not accepted: {glide.Message}");
            }

            frames.Dispose();
            client.Dispose();
        }
    }

    private static void Trust(PeerInfo peer, PairingMethod method) => PairingService.Trust(peer, method);

    /// <summary>A connection for files: only from a paired computer that is connected now, and only while sharing is on – no request, no code.</summary>
    private static CallerDecision DecideTransfer(IncomingCaller caller)
    {
        var peer = caller.Peer;
        var allowed = _running && SettingsService.Get().IsSharingEnabled && PairingService.IsTrusted(peer.Fingerprint) && IsConnected(peer.ComputerId)
                      && peer.Purpose is TransferPurpose.Fetch or TransferPurpose.Deliver;
        return new CallerDecision(allowed ? new Verdict(VerdictOutcome.Accepted) : new Verdict(VerdictOutcome.Refused, "Dateien nur zwischen verbundenen, gekoppelten Computern."));
    }

    /// <summary>Keeps an established connection (closing a duplicate) and listens to it.</summary>
    private static void Adopt(GlideLink link)
    {
        if (!_running)
        {
            link.Close(T("ThixGlide teilt nicht.", "ThixGlide is not sharing."));
            return;
        }

        var id = link.Peer.ComputerId;
        if (Links.TryGetValue(id, out var existing) && !existing.IsClosed)
        {
            // both called at once: the connection made by the computer with the smaller id stays (the same rule on both sides)
            var keepNew = (SettingsService.ComputerId.CompareTo(id) < 0) == link.IsOutgoing;
            if (!keepNew)
            {
                link.Close(DuplicateConnection);
                return;
            }

            existing.Close(DuplicateConnection);
        }

        // the computers first (the record of this one is new or changed), then the link: a glide at that moment finds both
        var all = ComputerService.List();
        lock (Gate)
        {
            _computers = all;
        }

        link.Datagrams = _datagrams;
        link.ReceivesMoves = () => IsReceivingFrom(id);
        link.SendsMoves = () => IsSendingTo(id);
        link.MessageReceived += OnMessage;
        link.Closed += OnLinkClosed;
        lock (PauseGate)
        {
            // added and told the pause in one step: a SetPaused at this moment either finds the link or set the state read here, never both
            Links[id] = link;
            if (Volatile.Read(ref _paused))
            {
                link.Send(GlideMessage.PausedState(true));
            }
        }

        if (!_running)
        {
            // stopped at this very moment: Stop did not see the link yet
            Links.TryRemove(new KeyValuePair<Guid, GlideLink>(id, link));
            link.Close(T("ThixGlide teilt nicht.", "ThixGlide is not sharing."));
            return;
        }

        link.Start();
        RefreshComputers();
        if (ArrangementMessage() is { } arrangement)
        {
            link.Send(arrangement);
        }

        var info = InfoOf(link);
        Log.Info($"Connected with {link.Peer.Name} ({link.Peer.Address}, {(link.IsOutgoing ? "called" : "answered")})");
        Connected?.Invoke(null, info);
        Raise();
    }

    /// <summary>The reason a duplicate connection is closed with (compared in <see cref="OnLinkClosed"/>).</summary>
    private static string DuplicateConnection => T("Doppelte Verbindung", "Duplicate connection");

    private static void OnLinkClosed(object? sender, string reason)
    {
        if (sender is not GlideLink link)
        {
            return;
        }

        if (Links.TryGetValue(link.Peer.ComputerId, out var current) && current == link)
        {
            Links.TryRemove(link.Peer.ComputerId, out _);
        }
        else if (reason == DuplicateConnection)
        {
            return;
        }

        var wasActive = false;
        var screens = _input?.Screens;
        lock (Gate)
        {
            if (_active == link.Peer.ComputerId)
            {
                wasActive = true;
                if (_mode == GlideMode.Receiving)
                {
                    _mode = GlideMode.Local;
                    _active = null;
                    _disarmedEdge = screens?.EdgeAt(_pointer.X, _pointer.Y)?.Edge;
                }
            }
        }

        if (wasActive)
        {
            if (Status.Mode == GlideMode.Sending)
            {
                ReturnHome();
            }
            else
            {
                _input?.ReleaseAll();
                FinishCarried();
            }
        }

        ForgetIncoming(link.Peer.ComputerId);
        PausedPeers.TryRemove(link.Peer.ComputerId, out _);
        Log.Info($"{link.Peer.Name} disconnected: {reason}");
        Disconnected?.Invoke(null, (InfoOf(link), reason));
        Raise();
    }

    // ---- Messages from another computer ----------------------------------------------------------------------------------

    private static void OnMessage(object? sender, GlideMessage message)
    {
        if (sender is not GlideLink link || _input is not { } input)
        {
            return;
        }

        var from = link.Peer.ComputerId;
        switch (message.Kind)
        {
            case MessageKind.Enter:
                OnEnter(link, input, message.Edge, message.Fraction);
                break;

            case MessageKind.Leave:
                OnLeave(from, message.Edge, message.Fraction);
                break;

            case MessageKind.Release:
                OnRelease(link, input);
                break;

            case MessageKind.Move when IsReceivingFrom(from):
                OnRemoteMove(link, input, message.X, message.Y);
                break;

            case MessageKind.Button when IsReceivingFrom(from):
                input.Button(message.Button, message.Down);
                if (message.Button == PointerButton.Left)
                {
                    OnRemoteLeft(link, message.Down);
                }

                break;

            case MessageKind.Wheel when IsReceivingFrom(from):
                input.Wheel(message.X, message.Y);
                break;

            case MessageKind.Key when IsReceivingFrom(from):
                input.Key(message.Key, message.Down);
                break;

            case MessageKind.Clipboard when message.Text is { Length: > 0 } text && SharesClipboardWith(from):
                _ = PutOnClipboardAsync(clipboard => clipboard.SetTextAsync(text));
                break;

            case MessageKind.Files when SharesFilesWith(from):
                OnFilesOffered(link, message);
                break;

            case MessageKind.ClipboardFiles or MessageKind.ClipboardImage when SharesClipboardWith(from) && Clipboard is not null:
                OnClipboardOffered(link, message);
                break;

            case MessageKind.FilesWanted:
                TransferService.Deliver(link.Peer, message.Offer);
                break;

            case MessageKind.Paused:
                var known = message.Down ? PausedPeers.TryAdd(from, 0) : PausedPeers.TryRemove(from, out _);
                if (known)
                {
                    Log.Info(message.Down ? $"{link.Peer.Name} paused: nothing glides to it" : $"{link.Peer.Name} goes on");
                    Raise();
                }

                break;

            case MessageKind.Arrangement when message.Places is { } places:
                if (ComputerService.ApplyArrangement(message.ChangedOn, places))
                {
                    Log.Info($"{link.Peer.Name} brought a newer arrangement");
                    RefreshComputers();
                    ShareArrangement(except: from);
                }

                break;
        }
    }

    private static bool IsReceivingFrom(Guid computerId)
    {
        lock (Gate)
        {
            return _mode == GlideMode.Receiving && _active == computerId;
        }
    }

    private static bool IsSendingTo(Guid computerId)
    {
        lock (Gate)
        {
            return _mode == GlideMode.Sending && _active == computerId;
        }
    }

    /// <summary>A datagram on the UDP port: to the link of the computer it names (its key tells whether it is true).</summary>
    private static void OnDatagram(byte[] datagram, IPEndPoint from)
    {
        if (MoveDatagram.SenderOf(datagram) is { } sender && Links.TryGetValue(sender, out var link))
        {
            link.ReceiveDatagram(datagram);
        }
    }

    /// <summary>"; moves as datagrams (12 sent), round trip 2 ms (longest 21 ms)" – how the moves travel, for the log.</summary>
    private static string WayOf(GlideLink link) => $"; {link.MovesWay}" +
        (link.RoundTrip is { } trip ? $", round trip {trip.Median:0} ms (longest {trip.Longest:0} ms)" : "");

    /// <summary>
    /// Another computer sends its mouse: the pointer comes in through <paramref name="edge"/>. Had both computers sent their mouse to each other
    /// at the same moment, the mouse of the computer with the smaller id goes over (the same rule on both sides – before, both received and
    /// neither mouse glided any more). Had this computer sent its mouse to a third one, that one hears Release.
    /// </summary>
    private static void OnEnter(GlideLink link, IInputPlatform input, ScreenEdge edge, double fraction)
    {
        var from = link.Peer.ComputerId;
        if (Volatile.Read(ref _paused))
        {
            // paused: nothing comes in (an older version does not know it) – that mouse goes home at once
            Log.Info($"Mouse from {link.Peer.Name} while paused: given back");
            link.Send(GlideMessage.Simple(MessageKind.Release));
            return;
        }

        var goOn = false;
        Guid? abandoned = null;
        var screens = input.Screens;
        var entry = screens.EntryPoint(edge, fraction);
        lock (Gate)
        {
            if (_mode == GlideMode.Sending && _active == from && SettingsService.ComputerId.CompareTo(from) < 0)
            {
                goOn = true;
            }
            else
            {
                if (_mode == GlideMode.Sending && _active is { } target && target != from)
                {
                    abandoned = target;
                }

                // the pointer is at the entry point before the first move counts (a datagram may come at once)
                _pointer = entry;
                _movesLogged = 0;
                _mode = GlideMode.Receiving;
                _active = from;
                _leaveEdge = null;
                _localMoved = 0;
                _disarmedEdge = null;
                _remoteLeftDown = false;
                _incoming = null;
                _incomingHome = false;
            }
        }

        if (goOn)
        {
            Log.Info($"{link.Peer.Name} sent its mouse while this one went there: this one goes on (the smaller id)");
            return;
        }

        Drag?.ShowCarried(null, 0, 0);
        if (input.IsCapturing)
        {
            DropCarried();
            EndCapture(input);
        }

        if (abandoned is { } other && Links.TryGetValue(other, out var previous))
        {
            previous.Send(GlideMessage.Simple(MessageKind.Release));
        }

        input.MovePointer(entry.X, entry.Y);
        Log.Info($"Mouse from {link.Peer.Name}: in through the {edge.ToString().ToLowerInvariant()} edge at {fraction:0.00} → " +
                 $"{entry.X},{entry.Y} (desktop {Describe(screens)}{(input.Problem is { } problem ? $"; problem: {problem}" : "")}{WayOf(link)})");
        // moves that overtook the Enter (datagrams are faster than the connection) count now
        link.ReplayPendingMoves();
        Raise();
    }

    /// <summary>
    /// Release: the computer whose mouse is here takes it back – or, while this computer's mouse is at <paramref name="link"/>, that computer gave
    /// it back (its own mouse or touchpad moved there): home, without a word back.
    /// </summary>
    private static void OnRelease(GlideLink link, IInputPlatform input)
    {
        var from = link.Peer.ComputerId;
        var screens = input.Screens;
        bool released;
        bool givenBack;
        lock (Gate)
        {
            released = _mode == GlideMode.Receiving && _active == from;
            givenBack = _mode == GlideMode.Sending && _active == from;
            if (released || givenBack)
            {
                _mode = GlideMode.Local;
                _active = null;
            }

            if (released)
            {
                _disarmedEdge = screens.EdgeAt(_pointer.X, _pointer.Y)?.Edge;
            }
        }

        if (released)
        {
            Log.Info($"{link.Peer.Name} took its mouse back");
            input.ReleaseAll();
            // a drag here, done with that mouse and carried to it: the button that went up just now lands on the catcher
            FinishCarried();
            ForgetIncoming(from);
            _ = SendClipboardAsync(link);
            Raise();
            return;
        }

        if (givenBack)
        {
            DropCarried();
            EndCapture(input);
            Log.Info($"{link.Peer.Name} gave the mouse back: its own mouse moved there");
            Raise();
        }
    }

    /// <summary>
    /// A move from the computer with the mouse: the pointer here moves (it stops at the edges of this desktop). Past an edge it says Leave – once
    /// per push against that edge, and at every edge: the computer the mouse belongs to decides with its own arrangement whether a computer is
    /// there, so the arrangement of this computer cannot keep the mouse here.
    /// </summary>
    private static void OnRemoteMove(GlideLink link, IInputPlatform input, int dx, int dy)
    {
        (int X, int Y) position;
        lock (Gate)
        {
            position = _pointer;
        }

        var screens = input.Screens;
        var (point, left) = screens.Move(position.X, position.Y, dx, dy);
        if (point != position)
        {
            input.MovePointer(point.X, point.Y);
        }

        bool sendLeave;
        bool firstPush;
        bool log;
        bool catchFiles;
        IncomingOffer? carried;
        lock (Gate)
        {
            _pointer = point;
            // once per push – and again every 300 ms while it keeps pressing (the computer of the mouse may want a key held for a glide,
            // pressed only now); never again while the left button is down (a window dragged against the edge is not a drag of files)
            var now = Environment.TickCount64;
            firstPush = left is { } pushed && _leaveEdge != pushed.Edge;
            sendLeave = firstPush || (left is not null && !_remoteLeftDown && now - _leaveSaidAt >= 300);
            if (sendLeave)
            {
                _leaveSaidAt = now;
            }

            _leaveEdge = left?.Edge;
            log = _movesLogged < 3;
            _movesLogged++;
            // a drag on this computer, done with the mouse that is here, goes past the edge: which files? (they go to that mouse's computer)
            catchFiles = firstPush && _remoteLeftDown && !_catching && _carried is null && Drag is not null;
            _catching |= catchFiles;
            carried = _incoming;
        }

        if (log)
        {
            Log.Info($"Move {dx},{dy} → {point.X},{point.Y} (pointer {input.PointerState})");
        }

        if (carried is not null && point != position)
        {
            Drag?.ShowCarried(CarriedText(carried, link.Peer.Name), point.X, point.Y);
        }

        if (!sendLeave || left is not { } crossing)
        {
            return;
        }

        if (firstPush)
        {
            Log.Info($"The pointer went past the {crossing.Edge.ToString().ToLowerInvariant()} edge at {crossing.Fraction:0.00}: {link.Peer.Name} decides");
        }

        if (!catchFiles || !SharesFilesWith(link.Peer.ComputerId))
        {
            if (catchFiles)
            {
                lock (Gate)
                {
                    _catching = false;
                }
            }

            link.Send(GlideMessage.Leave(crossing.Edge, crossing.Fraction));
            return;
        }

        // Leave waits for the catcher: the files are offered first, so the computer of the mouse knows them when it decides
        BackgroundWork.Run(async () =>
        {
            var offer = await CatchAsync(input, point.X, point.Y, crossing.Edge, F("Dateien zu „{0}“ ziehen", "Drag files to “{0}”", link.Peer.Name), link.Peer.ComputerId, nudge: true);
            bool still;
            lock (Gate)
            {
                _catching = false;
                // still pressed against that edge with that mouse here (else the pointer came back in meanwhile: no Leave)
                still = _mode == GlideMode.Receiving && _active == link.Peer.ComputerId && _leaveEdge == crossing.Edge;
                if (offer is not null && !_remoteLeftDown)
                {
                    TransferService.Withdraw(offer.Id);
                    offer = null;
                }

                if (offer is not null && still)
                {
                    _carried = offer;
                }
            }

            if (!still || offer is null)
            {
                if (offer is not null)
                {
                    TransferService.Withdraw(offer.Id);
                }

                Drag?.Hide();
                if (!still)
                {
                    return;
                }
            }
            else
            {
                link.Send(GlideMessage.OfferOf(MessageKind.Files, offer.Id, offer.FileCount, offer.TotalBytes, offer.Title));
                Drag?.Hold(point.X, point.Y, F("{0} bei „{1}“ – dort loslassen", "{0} on “{1}” – let go there", FilesText(offer.FileCount, offer.Title), link.Peer.Name));
                Log.Info($"A drag of {offer.FileCount} files here went past the edge: offered to {link.Peer.Name}");
            }

            link.Send(GlideMessage.Leave(crossing.Edge, crossing.Fraction));
        });
    }

    /// <summary>The screens of a desktop for the protocol: "1920×1080 at 0,0 + 2560×1440 at 1920,0".</summary>
    private static string Describe(ScreenLayout screens) =>
        string.Join(" + ", screens.Screens.Select(screen => $"{screen.Width}×{screen.Height} at {screen.X},{screen.Y}"));

    /// <summary>The computer the mouse is at went past one of its edges: home, on to its neighbour, or nowhere.</summary>
    private static void OnLeave(Guid from, ScreenEdge edge, double fraction)
    {
        Computer? target;
        lock (Gate)
        {
            if (_mode != GlideMode.Sending || _active != from)
            {
                return;
            }

            var all = _computers;
            target = all.FirstOrDefault(computer => computer.Id == from) is { } current ? Arrangement.NeighborOf(all, current, edge) : null;
        }

        if (target is null)
        {
            // no computer there in this arrangement: the pointer stays at that edge
            return;
        }

        if (!SwitchKeyHeld(captured: true))
        {
            // the key that has to be held for a glide is not (the receiver says Leave again while the pointer keeps pressing)
            return;
        }

        if (PausedPeers.ContainsKey(target.Id))
        {
            LogOnce($"{target.Name} is next, but paused: the mouse stays");
            return;
        }

        var entryEdge = ScreenLayout.Opposite(edge);
        if (target.Id == SettingsService.ComputerId)
        {
            if (Links.TryGetValue(from, out var oldLink))
            {
                oldLink.Send(GlideMessage.Simple(MessageKind.Release));
            }

            IncomingOffer? brought;
            lock (Gate)
            {
                _mode = GlideMode.Local;
                _active = null;
                // files of a drag over there came home with the mouse: they land here when its button goes up
                brought = _incoming is { } offer && offer.ComputerId == from ? offer : null;
                _incoming = brought;
                _incomingHome = brought is not null;
            }

            DropCarried();
            if (_input is { } input)
            {
                EndCapture(input);
                var point = input.Screens.EntryPoint(entryEdge, fraction);
                input.MovePointer(point.X, point.Y);
                Log.Info($"Mouse home: in through the {entryEdge.ToString().ToLowerInvariant()} edge → {point.X},{point.Y}");
                if (brought is not null)
                {
                    Drag?.ShowCarried(CarriedText(brought, NameOf(from)), point.X, point.Y);
                }
            }

            Raise();
            return;
        }

        if (!Links.TryGetValue(target.Id, out var next) || next.IsClosed)
        {
            // the next computer is not connected: the mouse stays where it is (at that edge)
            LogOnce($"{target.Name} is next, but not connected: the mouse stays");
            return;
        }

        if (Links.TryGetValue(from, out var previous))
        {
            previous.Send(GlideMessage.Simple(MessageKind.Release));
        }

        OfferSummary? carried;
        lock (Gate)
        {
            // files of a drag over there cannot go on to a third computer (it may not know that one); files of this computer's drag can
            if (_incoming?.ComputerId == from)
            {
                _incoming = null;
            }

            carried = _carried;
        }

        if (carried is not null && target.ShareFiles)
        {
            TransferService.Allow(carried.Id, target.Id);
        }

        SendTo(target, next, entryEdge, fraction, target.ShareFiles ? carried : null);
    }

    // ---- The input of this computer -------------------------------------------------------------------------------------

    private static void OnLocalMove(int x, int y, int dx, int dy)
    {
        var input = _input;
        if (input is null || !_running || (dx == 0 && dy == 0))
        {
            // nothing moved (a driver repeating the position, a finger resting on the touchpad): no glide, no mouse given back
            return;
        }

        GlideMode mode;
        lock (Gate)
        {
            mode = _mode;
        }

        var screens = input.Screens;
        if (mode == GlideMode.Local && Volatile.Read(ref _incomingHome) && _incoming is { } brought)
        {
            // files of another computer came home with this mouse: the badge goes along until the button goes up
            var badge = screens.Clamp(x, y);
            Drag?.ShowCarried(CarriedText(brought, NameOf(brought.ComputerId)), badge.X, badge.Y);
        }

        if (mode == GlideMode.Receiving)
        {
            // the mouse or touchpad of this computer moved the pointer while another computer's mouse is here: the moves go on from there –
            // and when it moves on, the person works here now: that mouse goes home
            var place = screens.Clamp(x, y);
            bool giveBack;
            lock (Gate)
            {
                _pointer = place;
                _localMoved += Math.Abs(dx) + Math.Abs(dy);
                giveBack = _localMoved >= GiveBackDistance;
            }

            if (giveBack)
            {
                GiveBack(screens, $"The mouse here moved (last {dx},{dy} to {x},{y})");
            }

            return;
        }

        if (mode != GlideMode.Local || Volatile.Read(ref _paused))
        {
            return;
        }

        ScreenEdge? disarmed;
        var at = screens.EdgeAt(x, y)?.Edge;
        lock (Gate)
        {
            if (_disarmedEdge is { } edge && at != edge)
            {
                _disarmedEdge = null;
            }

            disarmed = _disarmedEdge;
        }

        var settings = SettingsService.Get();
        if (screens.EdgeAt(x, y, settings.CornerSize) is not { } crossing || crossing.Edge == disarmed || _self is not { } self)
        {
            _atEdge = null;
            return;
        }

        if (Arrangement.NeighborOf(Snapshot(), self, crossing.Edge) is not { } neighbor || !Links.TryGetValue(neighbor.Id, out var link) || link.IsClosed ||
            PausedPeers.ContainsKey(neighbor.Id) || !SwitchKeyHeld(captured: false))
        {
            _atEdge = null;
            return;
        }

        // the delay: the pointer has to press against this edge for a while
        var now = Environment.TickCount64;
        if (_atEdge != crossing.Edge)
        {
            _atEdge = crossing.Edge;
            _atEdgeSince = now;
        }

        if (now - _atEdgeSince < settings.SwitchDelayMilliseconds)
        {
            return;
        }

        // the left button is down: perhaps files are dragged – the catcher asks the drag, then the mouse goes (with them or without)
        bool catchFiles;
        lock (Gate)
        {
            if (_catching)
            {
                return;
            }

            catchFiles = _localLeftDown && Drag is not null && neighbor.ShareFiles;
            _catching = catchFiles;
        }

        _atEdge = null;
        if (!catchFiles)
        {
            SendTo(neighbor, link, ScreenLayout.Opposite(crossing.Edge), crossing.Fraction);
            return;
        }

        var edgePoint = screens.Clamp(x, y);
        BackgroundWork.Run(async () =>
        {
            var offer = await CatchAsync(input, edgePoint.X, edgePoint.Y, crossing.Edge, F("Zu „{0}“ ziehen", "Drag to “{0}”", neighbor.Name), neighbor.Id, nudge: OperatingSystem.IsWindows());
            var (nowX, nowY) = input.PointerPosition;
            bool go;
            lock (Gate)
            {
                _catching = false;
                // still at that edge (else the pointer came back in meanwhile: it stays here)
                go = _running && _mode == GlideMode.Local && input.Screens.EdgeAt(nowX, nowY)?.Edge == crossing.Edge;
                if (offer is not null && !_localLeftDown)
                {
                    // let go at the edge already: nothing is carried (else the next click over there would fetch the files)
                    TransferService.Withdraw(offer.Id);
                    offer = null;
                }
            }

            if (!go || !Links.TryGetValue(neighbor.Id, out var current) || current.IsClosed)
            {
                if (offer is not null)
                {
                    TransferService.Withdraw(offer.Id);
                }

                Drag?.Hide();
                return;
            }

            if (offer is null)
            {
                Drag?.Hide();
            }
            else
            {
                Log.Info($"A drag of {offer.FileCount} files goes along to {neighbor.Name}");
            }

            SendTo(neighbor, current, ScreenLayout.Opposite(crossing.Edge), crossing.Fraction, offer);
        });
    }

    /// <summary>
    /// The catcher under (x, y) at <paramref name="edge"/>: the files of a drag over it, offered to <paramref name="recipient"/> (null: no drag of
    /// files). <paramref name="nudge"/>: the pointer moves a little in and back – Windows asks a drop target only when the pointer moves.
    /// </summary>
    private static async Task<OfferSummary?> CatchAsync(IInputPlatform input, int x, int y, ScreenEdge edge, string text, Guid recipient, bool nudge)
    {
        if (Drag is not { } drag)
        {
            return null;
        }

        try
        {
            var caught = drag.CatchAsync(x, y, text, CatchTimeout);
            if (nudge)
            {
                var (inX, inY) = edge switch
                {
                    ScreenEdge.Left => (x + 3, y),
                    ScreenEdge.Right => (x - 3, y),
                    ScreenEdge.Top => (x, y + 3),
                    _ => (x, y - 3),
                };
                for (var round = 0; round < 3 && !caught.IsCompleted; round++)
                {
                    await Task.WhenAny(caught, Task.Delay(120));
                    input.MovePointer(inX, inY);
                    input.MovePointer(x, y);
                }
            }

            var files = await caught;
            return files is { Count: > 0 } ? TransferService.Offer(files, TransferKind.Drop, recipient) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            Log.Warning($"Catching a drag: {exception.Message}");
            return null;
        }
    }

    /// <summary>The left button of this computer's own mouse (not captured).</summary>
    private static void OnLocalLeft(bool down)
    {
        IncomingOffer? drop = null;
        lock (Gate)
        {
            _localLeftDown = down;
            if (!down && _incomingHome && _mode == GlideMode.Local)
            {
                drop = _incoming;
                _incoming = null;
                _incomingHome = false;
            }
        }

        if (drop is not null && _input is { } input && Links.TryGetValue(drop.ComputerId, out var link))
        {
            var (x, y) = input.PointerPosition;
            Drop(link.Peer, drop, x, y);
        }
    }

    /// <summary>
    /// The left button of the mouse that is here (receiving). Up with files that mouse carried here: they are fetched into the folder under the
    /// pointer.
    /// </summary>
    private static void OnRemoteLeft(GlideLink link, bool down)
    {
        IncomingOffer? drop = null;
        bool finishCarried;
        (int X, int Y) at;
        lock (Gate)
        {
            _remoteLeftDown = down;
            at = _pointer;
            if (!down && _incoming is { } offer && offer.ComputerId == link.Peer.ComputerId && !_incomingHome)
            {
                drop = offer;
                _incoming = null;
            }

            // a drag here (done with that mouse) was held at the edge and let go here after all
            finishCarried = !down && _carried is not null;
        }

        if (finishCarried)
        {
            FinishCarried(withdraw: true);
        }

        if (drop is not null)
        {
            Drop(link.Peer, drop, at.X, at.Y);
        }
    }

    /// <summary>The captured left button of this computer went up: on the computer the mouse is at, files of this computer land there.</summary>
    private static void OnCapturedLeftUp()
    {
        lock (Gate)
        {
            _localLeftDown = false;
            // files of the computer the mouse is at, offered for a drag past its edge: it was let go there
            if (_incoming is { } offer && offer.ComputerId == _active && !_incomingHome)
            {
                _incoming = null;
            }
        }

        if (!FinishCarried())
        {
            return;
        }

        // the drag of this computer still runs over the catcher: its button goes up there, the drop lands on the catcher
        _input?.Button(PointerButton.Left, false);
        Log.Info("The files were let go on the other computer: it fetches them");
    }

    /// <summary>
    /// Files another computer offered: carried in with its pointer (shown at the pointer here), or offered for a drag past its edge while this
    /// computer's mouse is there (they come home with it).
    /// </summary>
    private static void OnFilesOffered(GlideLink link, GlideMessage message)
    {
        var from = link.Peer.ComputerId;
        var offer = new IncomingOffer(message.Offer, from, TransferKind.Drop, message.X, message.Size, message.Text ?? "");
        bool receiving;
        (int X, int Y) at;
        lock (Gate)
        {
            receiving = _mode == GlideMode.Receiving && _active == from;
            if (!receiving && !(_mode == GlideMode.Sending && _active == from))
            {
                return;
            }

            _incoming = offer;
            _incomingHome = false;
            at = _pointer;
        }

        Log.Info($"{link.Peer.Name} offers {offer.FileCount} dragged files ({offer.TotalBytes:N0} bytes)");
        if (receiving)
        {
            Drag?.ShowCarried(CarriedText(offer, link.Peer.Name), at.X, at.Y);
        }
    }

    /// <summary>Files of another computer were let go at (x, y): the folder under the pointer (else Downloads) takes them.</summary>
    private static void Drop(PeerInfo owner, IncomingOffer offer, int x, int y)
    {
        Drag?.ShowCarried(null, 0, 0);
        BackgroundWork.Run(() =>
        {
            var folder = DropFolder.At(x, y);
            Log.Info($"Files of {owner.Name} let go at {x},{y}: {(folder is null ? "no folder there, into Downloads" : folder == DropFolder.Desktop ? "onto the desktop" : "into the folder of that window")}");
            TransferService.Fetch(owner, offer, folder ?? TransferService.DefaultFolder);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// The drag of this computer, held over the catcher, ended elsewhere: the catcher takes the drop and hides. False: no drag was held.
    /// <paramref name="withdraw"/>: the files are no longer offered.
    /// </summary>
    private static bool FinishCarried(bool withdraw = false)
    {
        OfferSummary? carried;
        lock (Gate)
        {
            carried = _carried;
            _carried = null;
        }

        if (carried is null)
        {
            return false;
        }

        if (withdraw)
        {
            TransferService.Withdraw(carried.Id);
        }

        Drag?.Finish();
        return true;
    }

    /// <summary>The mouse came home while the drag of this computer was held over the catcher: the drag goes on here, the offer ends.</summary>
    private static void DropCarried()
    {
        OfferSummary? carried;
        lock (Gate)
        {
            carried = _carried;
            _carried = null;
        }

        if (carried is null)
        {
            return;
        }

        TransferService.Withdraw(carried.Id);
        Drag?.Hide();
    }

    /// <summary>Files <paramref name="computerId"/> offered are no longer carried (its mouse went home, its link ended).</summary>
    private static void ForgetIncoming(Guid computerId)
    {
        bool forgot;
        lock (Gate)
        {
            forgot = _incoming?.ComputerId == computerId;
            if (forgot)
            {
                _incoming = null;
                _incomingHome = false;
            }
        }

        if (forgot)
        {
            Drag?.ShowCarried(null, 0, 0);
        }
    }

    /// <summary>"Bericht.pdf" or "3 Dateien".</summary>
    private static string FilesText(int count, string title) => count == 1 && title.Length > 0 ? F("„{0}“", "“{0}”", title) : F("{0} Dateien", "{0} files", count);

    /// <summary>The words of the badge: "Bericht.pdf von MacBook Air – loslassen zum Ablegen".</summary>
    private static string CarriedText(IncomingOffer offer, string from) =>
        F("{0} von {1} – loslassen zum Ablegen", "{0} from {1} – let go to drop", FilesText(offer.FileCount, offer.Title), from);

    private static string NameOf(Guid computerId) =>
        Links.TryGetValue(computerId, out var link) ? link.Peer.Name : Snapshot().FirstOrDefault(computer => computer.Id == computerId)?.Name ?? "";

    /// <summary>
    /// The mouse of another computer is here, and the mouse or touchpad of this one moved on: that mouse goes home (Release to it).
    /// <paramref name="lastMove"/> is the move here that made it, for the log.
    /// </summary>
    private static void GiveBack(ScreenLayout screens, string because)
    {
        Guid? from;
        lock (Gate)
        {
            if (_mode != GlideMode.Receiving)
            {
                return;
            }

            from = _active;
            _mode = GlideMode.Local;
            _active = null;
            _disarmedEdge = screens.EdgeAt(_pointer.X, _pointer.Y)?.Edge;
        }

        _input?.ReleaseAll();
        if (from is { } id && Links.TryGetValue(id, out var link))
        {
            Log.Info($"{because}: {link.Peer.Name} gets its mouse back");
            link.Send(GlideMessage.Simple(MessageKind.Release));
            _ = SendClipboardAsync(link);
        }

        Raise();
    }

    /// <summary>
    /// Mouse and keyboard go to <paramref name="target"/>, coming in through <paramref name="entryEdge"/>. <paramref name="files"/>: a drag of
    /// files of this computer goes along – offered to the target, the drag held over the catcher where this pointer waits.
    /// </summary>
    private static void SendTo(Computer target, GlideLink link, ScreenEdge entryEdge, double fraction, OfferSummary? files = null)
    {
        lock (Gate)
        {
            _mode = GlideMode.Sending;
            _active = target.Id;
            ModifiersDown.Clear();
            _incoming = null;
            _incomingHome = false;
            if (files is not null)
            {
                _carried = files;
            }
        }

        var parked = "";
        if (_input is { } input)
        {
            var (x, y) = input.PointerPosition;
            var (parkX, parkY) = input.Screens.ParkingPoint;
            if (files is not null)
            {
                // Windows parks the pointer in the middle of the first screen, macOS keeps it where it is: the catcher waits there
                var (holdX, holdY) = OperatingSystem.IsWindows() ? (parkX, parkY) : (x, y);
                Drag?.Hold(holdX, holdY, F("{0} bei „{1}“ – dort loslassen", "{0} on “{1}” – let go there", FilesText(files.FileCount, files.Title), target.Name));
            }

            if (!input.IsCapturing)
            {
                TakeSwitchKeyAlong(input);
                input.IsCapturing = true;
                parked = $" (this pointer at {x},{y}, parking point {parkX},{parkY})";
            }
        }

        Drag?.ShowCarried(null, 0, 0);
        Log.Info($"Mouse → {target.Name}: in through its {entryEdge.ToString().ToLowerInvariant()} edge at {fraction:0.00}{parked}{WayOf(link)}");
        link.Send(GlideMessage.Enter(entryEdge, fraction));
        if (files is not null)
        {
            link.Send(GlideMessage.OfferOf(MessageKind.Files, files.Id, files.FileCount, files.TotalBytes, files.Title));
        }

        _ = SendClipboardAsync(link);
        Raise();
    }

    private static void OnCaptured(GlideMessage message)
    {
        if (ActiveLink() is { } link)
        {
            link.Send(message);
        }
    }

    private static bool OnCapturedKey(ushort usage, bool down)
    {
        bool home;
        lock (Gate)
        {
            if (KeyMap.IsModifier(usage))
            {
                var isSwitchKey = SwitchKeyVariants(SettingsService.Get().SwitchKey).Contains(usage);
                if (down)
                {
                    ModifiersDown.Add(usage);
                    CapturedModifiersDown.Add(usage);
                }
                else
                {
                    ModifiersDown.Remove(usage);
                    if (!CapturedModifiersDown.Remove(usage) && !(isSwitchKey && _switchKeyLetGoHere))
                    {
                        // its key down came before the capture: held here, and this key up never reaches the system here
                        ModifiersHeldHere.Add(usage);
                    }

                    if (isSwitchKey)
                    {
                        _switchKeyFromHere = false;
                    }
                }
            }

            // Ctrl+Alt+Esc: always back home
            home = usage == KeyMap.Escape && down &&
                   (ModifiersDown.Contains(KeyMap.LeftControl) || ModifiersDown.Contains(KeyMap.RightControl)) &&
                   (ModifiersDown.Contains(KeyMap.LeftAlt) || ModifiersDown.Contains(KeyMap.RightAlt));
        }

        var link = ActiveLink();
        var swap = link is not null && Snapshot().FirstOrDefault(computer => computer.Id == link.Peer.ComputerId) is { SwapControlAndCommand: true };
        if (home)
        {
            // the other computer lets go of Ctrl and Alt (as it got them)
            foreach (var modifier in new[] { KeyMap.LeftControl, KeyMap.RightControl, KeyMap.LeftAlt, KeyMap.RightAlt })
            {
                link?.Send(GlideMessage.Press(swap ? KeyMap.SwapControlAndCommand(modifier) : modifier, false));
            }

            ReturnHome();
            return true;
        }

        if (link is null)
        {
            return true;
        }

        link.Send(GlideMessage.Press(swap ? KeyMap.SwapControlAndCommand(usage) : usage, down));
        return true;
    }

    private static GlideLink? ActiveLink()
    {
        Guid? active;
        lock (Gate)
        {
            active = _mode == GlideMode.Sending ? _active : null;
        }

        return active is { } id && Links.TryGetValue(id, out var link) && !link.IsClosed ? link : null;
    }

    /// <summary>
    /// The clipboard goes along: copied files (offered – the other computer fetches them at once and puts them on its clipboard), else the
    /// text, else an image (offered as a PNG file). What another computer put there is not sent back; files and an image go to a computer once
    /// per content of the clipboard; copied files go up to <see cref="TransferService.MaxClipboardBytes"/>.
    /// </summary>
    private static async Task SendClipboardAsync(GlideLink link)
    {
        var peer = link.Peer.ComputerId;
        if (Clipboard is not { } clipboard || !SharesClipboardWith(peer))
        {
            return;
        }

        try
        {
            var change = clipboard.ChangeCount;
            if (change != 0 && change == Interlocked.Read(ref _clipboardFromRemote))
            {
                return;
            }

            var sentAlready = change != 0 && ClipboardSentTo.TryGetValue(peer, out var sent) && sent == change;
            if (await clipboard.GetFilesAsync() is { Count: > 0 } files)
            {
                if (!sentAlready)
                {
                    ClipboardSentTo[peer] = change;
                    OfferClipboard(link, TransferService.Offer(files, TransferKind.ClipboardFiles, peer, TransferService.MaxClipboardBytes), MessageKind.ClipboardFiles);
                }

                return;
            }

            if (await clipboard.GetTextAsync() is { Length: > 0 and <= GlideProtocol.MaxClipboardLength } text)
            {
                link.Send(GlideMessage.ClipboardText(text));
                return;
            }

            if (sentAlready)
            {
                return;
            }

            if (await clipboard.GetImageAsync() is { Length: > 0 } png)
            {
                var image = Path.Combine(TransferService.NewClipboardFolder(), "Zwischenablage.png");
                await File.WriteAllBytesAsync(image, png);
                ClipboardSentTo[peer] = change;
                OfferClipboard(link, TransferService.Offer([image], TransferKind.ClipboardImage, peer), MessageKind.ClipboardImage);
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Clipboard: {exception.Message}");
        }
    }

    private static void OfferClipboard(GlideLink link, OfferSummary? offer, MessageKind kind)
    {
        if (offer is null)
        {
            Log.Info($"The copied files are not offered to {link.Peer.Name} (more than {TransferService.MaxClipboardBytes / 1_000_000} MB, or gone)");
            return;
        }

        link.Send(GlideMessage.OfferOf(kind, offer.Id, offer.FileCount, offer.TotalBytes, offer.Title));
    }

    /// <summary>Copied files or an image of another computer: fetched at once into a folder of their own, then put on the clipboard here.</summary>
    private static void OnClipboardOffered(GlideLink link, GlideMessage message)
    {
        var kind = message.Kind == MessageKind.ClipboardImage ? TransferKind.ClipboardImage : TransferKind.ClipboardFiles;
        if (message.Size > TransferService.MaxClipboardBytes)
        {
            return;
        }

        var offer = new IncomingOffer(message.Offer, link.Peer.ComputerId, kind, message.X, message.Size, message.Text ?? "");
        TransferService.Fetch(link.Peer, offer, TransferService.NewClipboardFolder(), transfer =>
        {
            if (transfer.Paths.Count == 0)
            {
                return;
            }

            _ = PutOnClipboardAsync(clipboard => kind == TransferKind.ClipboardImage ? clipboard.SetImageAsync(transfer.Paths[0]) : clipboard.SetFilesAsync(transfer.Paths));
        });
    }

    /// <summary>Fills the clipboard with what another computer sent – and remembers that, so it does not go back.</summary>
    private static async Task PutOnClipboardAsync(Func<IClipboardBridge, Task> put)
    {
        if (Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await put(clipboard);
            Interlocked.Exchange(ref _clipboardFromRemote, clipboard.ChangeCount);
        }
        catch (Exception exception)
        {
            Log.Warning($"Clipboard: {exception.Message}");
        }
    }

    private static bool SharesClipboardWith(Guid computerId) =>
        Snapshot().FirstOrDefault(computer => computer.Id == computerId) is { ShareClipboard: true };

    private static bool SharesFilesWith(Guid computerId) =>
        Snapshot().FirstOrDefault(computer => computer.Id == computerId) is { ShareFiles: true };

    private static IReadOnlyList<Computer> Snapshot()
    {
        lock (Gate)
        {
            return _computers;
        }
    }

    private static Hello OwnHello() => new()
    {
        ComputerId = SettingsService.ComputerId,
        Name = SettingsService.ComputerName,
        Platform = ComputerService.CurrentPlatform,
        PublicKey = DeviceIdentity.PublicKey,
        Port = SettingsService.Get().Port,
        MoveDatagrams = true,
    };

    private static List<LinkInfo> LinkInfos() =>
        Links.Values.Where(link => !link.IsClosed).Select(InfoOf).OrderBy(info => info.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private static LinkInfo InfoOf(GlideLink link) =>
        new(link.Peer.ComputerId, link.Peer.Name, link.Peer.Platform, link.Peer.Address, link.ConnectedAt, link.IsOutgoing,
            PausedPeers.ContainsKey(link.Peer.ComputerId), link.RoundTrip?.Median);

    private static void SetProblem(string? problem)
    {
        lock (Gate)
        {
            _problem = problem;
        }
    }

    private static void Raise() => StatusChanged?.Invoke(null, Status);

    /// <summary>The arrangement of this computer as a message (null: nobody arranged it by hand yet – nothing to take over).</summary>
    private static GlideMessage? ArrangementMessage()
    {
        var (changedOn, places) = ComputerService.CurrentArrangement();
        return changedOn is { } changed ? GlideMessage.ArrangementOf(changed, places) : null;
    }

    /// <summary>Tells every connected computer (but <paramref name="except"/>) the arrangement of this one.</summary>
    private static void ShareArrangement(Guid? except = null)
    {
        if (!_running)
        {
            return;
        }

        if (ArrangementMessage() is not { } message)
        {
            return;
        }

        foreach (var link in Links.Values.Where(link => !link.IsClosed && link.Peer.ComputerId != except))
        {
            link.Send(message);
        }
    }

    /// <summary>The bridge from the input layer (its thread) into the engine.</summary>
    private sealed class Sink : IInputSink
    {
        public void OnLocalMove(int x, int y, int dx, int dy) => GlideEngine.OnLocalMove(x, y, dx, dy);

        public void OnCapturedMove(int dx, int dy) => ActiveLink()?.SendMove(dx, dy);

        public void OnCapturedButton(PointerButton button, bool down)
        {
            OnCaptured(GlideMessage.Click(button, down));
            if (button == PointerButton.Left && !down)
            {
                OnCapturedLeftUp();
            }
        }

        public void OnLocalButton(PointerButton button, bool down)
        {
            if (button == PointerButton.Left)
            {
                OnLocalLeft(down);
            }
        }

        public void OnCapturedWheel(int dx, int dy) => OnCaptured(GlideMessage.Scroll(dx, dy));

        public bool OnCapturedKey(ushort usage, bool down) => GlideEngine.OnCapturedKey(usage, down);
    }
}
