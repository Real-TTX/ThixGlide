using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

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

/// <summary>A connected computer.</summary>
public sealed record LinkInfo(Guid ComputerId, string Name, ComputerPlatform Platform, string Address, DateTimeOffset ConnectedAt, bool IsOutgoing);

/// <summary>What ThixGlide does right now (title bar, tray, overview).</summary>
public sealed record GlideStatus(bool IsRunning, GlideMode Mode, Guid? ActiveComputerId, string ActiveComputerName, IReadOnlyList<LinkInfo> Links, string? Problem)
{
    public static GlideStatus Stopped { get; } = new(false, GlideMode.Local, null, "", [], null);
}

/// <summary>The clipboard of the app (Avalonia's), for the text that goes along with the mouse.</summary>
public interface IClipboardBridge
{
    Task<string?> GetTextAsync();

    Task SetTextAsync(string text);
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
    private static readonly ConcurrentDictionary<Guid, GlideLink> Links = new();
    private static readonly ConcurrentDictionary<Guid, (DateTimeOffset NextTry, int Failures)> Backoff = new();
    private static readonly ConcurrentDictionary<Guid, byte> Calling = new();
    private static readonly HashSet<ushort> ModifiersDown = [];
    private static IInputPlatform? _input;
    private static TcpListener? _listener;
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

    static GlideEngine() => ComputerService.ArrangementChanged += (_, _) => ShareArrangement();

    /// <summary>The app's clipboard (null: the text does not travel).</summary>
    public static IClipboardBridge? Clipboard { get; set; }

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
                return new GlideStatus(_running, _mode, _active, name, LinkInfos(), _problem);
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

        lock (Gate)
        {
            _stop = new CancellationTokenSource();
            _running = true;
            _mode = GlideMode.Local;
            _active = null;
            _disarmedEdge = null;
            _localMoved = 0;
        }

        var token = _stop.Token;
        string? problem = null;
        try
        {
            _listener = new TcpListener(IPAddress.Any, settings.Port);
            _listener.Start();
            _ = Task.Run(() => AcceptAsync(_listener, token), token);
        }
        catch (SocketException exception)
        {
            problem = $"Port {settings.Port} ist belegt ({exception.SocketErrorCode}) – andere Computer können diesen nicht erreichen. Einstellungen › Eingabe › Port.";
            Log.Warning($"Listener: {exception.Message}");
            _listener = null;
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

        _ = Task.Run(() => CallLoopAsync(token), token);
        SetProblem(problem);
        Log.Info($"Glide engine started on port {settings.Port} (ThixGlide {AppInfo.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}, " +
                 $"desktop {Describe(_input.Screens)}{(problem is null ? "" : $", problem: {problem}")})");
        Raise();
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
            link.Close("ThixGlide wurde beendet.");
        }

        Links.Clear();
        Backoff.Clear();
        _listener?.Stop();
        _listener = null;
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
                link.Close(record is null ? "Der Computer wurde entfernt." : !record.IsEnabled ? "Der Computer wurde ausgeschaltet." : "Die Kopplung wurde entfernt.");
            }
        }

        Raise();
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

        if (_input is { } input)
        {
            input.IsCapturing = false;
            var (x, y) = input.Screens.ParkingPoint;
            input.MovePointer(x, y);
        }

        Raise();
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
                   ?? throw new BusinessException("Bitte die Adresse des Computers angeben (IP-Adresse oder Name im Netzwerk).", nameof(ComputerInput.Addresses));
        if (port is < SettingsService.MinPort or > SettingsService.MaxPort)
        {
            throw new BusinessException($"Der Port liegt zwischen {SettingsService.MinPort} und {SettingsService.MaxPort}.", nameof(ComputerInput.Port));
        }

        if (code is not null)
        {
            code = GlideProtocol.NormalizeCode(code);
            if (code.Length != 6)
            {
                throw new BusinessException("Der Kopplungscode hat sechs Ziffern.", "Code");
            }
        }

        if (!SettingsService.Get().IsSharingEnabled)
        {
            throw new BusinessException("Teilen ist ausgeschaltet – bitte zuerst einschalten.");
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
            throw new BusinessException($"{host}:{port} ist nicht erreichbar – läuft ThixGlide dort, und lässt die Firewall Port {port} durch?", nameof(ComputerInput.Addresses));
        }
    }

    /// <summary>Calls a known computer now (the overview's "Verbinden").</summary>
    public static void ConnectNow(Guid computerId)
    {
        Backoff.TryRemove(computerId, out _);
        if (ComputerService.Get(computerId) is { } computer)
        {
            _ = Task.Run(() => TryCallAsync(computer, CancellationToken.None));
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

                    _ = Task.Run(() => TryCallAsync(computer, token), token);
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
                    if (peer.Fingerprint != computer.Fingerprint && !PairingService.IsTrusted(peer.Fingerprint))
                    {
                        link.Close("Unbekannter Schlüssel");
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

            _ = Task.Run(() => AnswerAsync(client, token), token);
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
            var peer = await GlideHandshake.AnswerAsync(frames, OwnHello(), address, PairingService.Decide, timeout.Token);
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

    /// <summary>Keeps an established connection (closing a duplicate) and listens to it.</summary>
    private static void Adopt(GlideLink link)
    {
        if (!_running)
        {
            link.Close("ThixGlide teilt nicht.");
            return;
        }

        var id = link.Peer.ComputerId;
        if (Links.TryGetValue(id, out var existing) && !existing.IsClosed)
        {
            // both called at once: the connection made by the computer with the smaller id stays (the same rule on both sides)
            var keepNew = (SettingsService.ComputerId.CompareTo(id) < 0) == link.IsOutgoing;
            if (!keepNew)
            {
                link.Close("Doppelte Verbindung");
                return;
            }

            existing.Close("Doppelte Verbindung");
        }

        // the computers first (the record of this one is new or changed), then the link: a glide at that moment finds both
        var all = ComputerService.List();
        lock (Gate)
        {
            _computers = all;
        }

        link.MessageReceived += OnMessage;
        link.Closed += OnLinkClosed;
        Links[id] = link;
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
        else if (reason == "Doppelte Verbindung")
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
            }
        }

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
                break;

            case MessageKind.Wheel when IsReceivingFrom(from):
                input.Wheel(message.X, message.Y);
                break;

            case MessageKind.Key when IsReceivingFrom(from):
                input.Key(message.Key, message.Down);
                break;

            case MessageKind.Clipboard when message.Text is { Length: > 0 } text && SharesClipboardWith(from):
                _ = Clipboard?.SetTextAsync(text);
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

    /// <summary>
    /// Another computer sends its mouse: the pointer comes in through <paramref name="edge"/>. Had both computers sent their mouse to each other
    /// at the same moment, the mouse of the computer with the smaller id goes over (the same rule on both sides – before, both received and
    /// neither mouse glided any more). Had this computer sent its mouse to a third one, that one hears Release.
    /// </summary>
    private static void OnEnter(GlideLink link, IInputPlatform input, ScreenEdge edge, double fraction)
    {
        var from = link.Peer.ComputerId;
        var goOn = false;
        Guid? abandoned = null;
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

                _mode = GlideMode.Receiving;
                _active = from;
                _leaveEdge = null;
                _localMoved = 0;
                _disarmedEdge = null;
            }
        }

        if (goOn)
        {
            Log.Info($"{link.Peer.Name} sent its mouse while this one went there: this one goes on (the smaller id)");
            return;
        }

        if (input.IsCapturing)
        {
            input.IsCapturing = false;
        }

        if (abandoned is { } other && Links.TryGetValue(other, out var previous))
        {
            previous.Send(GlideMessage.Simple(MessageKind.Release));
        }

        var screens = input.Screens;
        var entry = screens.EntryPoint(edge, fraction);
        input.MovePointer(entry.X, entry.Y);
        lock (Gate)
        {
            _pointer = entry;
            _movesLogged = 0;
        }

        Log.Info($"Mouse from {link.Peer.Name}: in through the {edge.ToString().ToLowerInvariant()} edge at {fraction:0.00} → " +
                 $"{entry.X},{entry.Y} (desktop {Describe(screens)}{(input.Problem is { } problem ? $"; problem: {problem}" : "")})");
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
            _ = SendClipboardAsync(link);
            Raise();
            return;
        }

        if (givenBack)
        {
            input.IsCapturing = false;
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
        bool log;
        lock (Gate)
        {
            _pointer = point;
            sendLeave = left is { } pushed && _leaveEdge != pushed.Edge;
            _leaveEdge = left?.Edge;
            log = _movesLogged < 3;
            _movesLogged++;
        }

        if (log)
        {
            Log.Info($"Move {dx},{dy} → {point.X},{point.Y} (pointer {input.PointerState})");
        }

        if (sendLeave && left is { } crossing)
        {
            Log.Info($"The pointer went past the {crossing.Edge.ToString().ToLowerInvariant()} edge at {crossing.Fraction:0.00}: {link.Peer.Name} decides");
            link.Send(GlideMessage.Leave(crossing.Edge, crossing.Fraction));
        }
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

        var entryEdge = ScreenLayout.Opposite(edge);
        if (target.Id == SettingsService.ComputerId)
        {
            if (Links.TryGetValue(from, out var oldLink))
            {
                oldLink.Send(GlideMessage.Simple(MessageKind.Release));
            }

            lock (Gate)
            {
                _mode = GlideMode.Local;
                _active = null;
            }

            if (_input is { } input)
            {
                input.IsCapturing = false;
                var point = input.Screens.EntryPoint(entryEdge, fraction);
                input.MovePointer(point.X, point.Y);
                Log.Info($"Mouse home: in through the {entryEdge.ToString().ToLowerInvariant()} edge → {point.X},{point.Y}");
            }

            Raise();
            return;
        }

        if (!Links.TryGetValue(target.Id, out var next) || next.IsClosed)
        {
            // the next computer is not connected: the mouse stays where it is (at that edge)
            Log.Info($"{target.Name} is next, but not connected: the mouse stays");
            return;
        }

        if (Links.TryGetValue(from, out var previous))
        {
            previous.Send(GlideMessage.Simple(MessageKind.Release));
        }

        SendTo(target, next, entryEdge, fraction);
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
                GiveBack(screens, $"{dx},{dy} to {x},{y}");
            }

            return;
        }

        if (mode != GlideMode.Local)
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

        if (Arrangement.NeighborOf(Snapshot(), self, crossing.Edge) is not { } neighbor || !Links.TryGetValue(neighbor.Id, out var link) || link.IsClosed)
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

        _atEdge = null;
        SendTo(neighbor, link, ScreenLayout.Opposite(crossing.Edge), crossing.Fraction);
    }

    /// <summary>
    /// The mouse of another computer is here, and the mouse or touchpad of this one moved on: that mouse goes home (Release to it).
    /// <paramref name="lastMove"/> is the move here that made it, for the log.
    /// </summary>
    private static void GiveBack(ScreenLayout screens, string lastMove)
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
            Log.Info($"The mouse here moved (last {lastMove}): {link.Peer.Name} gets its mouse back");
            link.Send(GlideMessage.Simple(MessageKind.Release));
            _ = SendClipboardAsync(link);
        }

        Raise();
    }

    /// <summary>Mouse and keyboard go to <paramref name="target"/>, coming in through <paramref name="entryEdge"/>.</summary>
    private static void SendTo(Computer target, GlideLink link, ScreenEdge entryEdge, double fraction)
    {
        lock (Gate)
        {
            _mode = GlideMode.Sending;
            _active = target.Id;
            ModifiersDown.Clear();
        }

        var parked = "";
        if (_input is { } input && !input.IsCapturing)
        {
            input.IsCapturing = true;
            var (x, y) = input.PointerPosition;
            var (parkX, parkY) = input.Screens.ParkingPoint;
            parked = $" (this pointer at {x},{y}, parking point {parkX},{parkY})";
        }

        Log.Info($"Mouse → {target.Name}: in through its {entryEdge.ToString().ToLowerInvariant()} edge at {fraction:0.00}{parked}");
        link.Send(GlideMessage.Enter(entryEdge, fraction));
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
                if (down)
                {
                    ModifiersDown.Add(usage);
                }
                else
                {
                    ModifiersDown.Remove(usage);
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

    private static async Task SendClipboardAsync(GlideLink link)
    {
        if (Clipboard is not { } clipboard || !SharesClipboardWith(link.Peer.ComputerId))
        {
            return;
        }

        try
        {
            if (await clipboard.GetTextAsync() is { Length: > 0 and <= GlideProtocol.MaxClipboardLength } text)
            {
                link.Send(GlideMessage.ClipboardText(text));
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Clipboard: {exception.Message}");
        }
    }

    private static bool SharesClipboardWith(Guid computerId) =>
        Snapshot().FirstOrDefault(computer => computer.Id == computerId) is { ShareClipboard: true };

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
    };

    private static List<LinkInfo> LinkInfos() =>
        Links.Values.Where(link => !link.IsClosed).Select(InfoOf).OrderBy(info => info.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private static LinkInfo InfoOf(GlideLink link) =>
        new(link.Peer.ComputerId, link.Peer.Name, link.Peer.Platform, link.Peer.Address, link.ConnectedAt, link.IsOutgoing);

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

        public void OnCapturedMove(int dx, int dy) => OnCaptured(GlideMessage.Move(dx, dy));

        public void OnCapturedButton(PointerButton button, bool down) => OnCaptured(GlideMessage.Click(button, down));

        public void OnCapturedWheel(int dx, int dy) => OnCaptured(GlideMessage.Scroll(dx, dy));

        public bool OnCapturedKey(ushort usage, bool down) => GlideEngine.OnCapturedKey(usage, down);
    }
}
