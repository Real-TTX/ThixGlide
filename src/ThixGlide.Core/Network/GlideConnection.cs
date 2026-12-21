using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Network;

/// <summary>A handshake or a connection failed; the message is for the person (German).</summary>
public sealed class GlideConnectionException(string message, bool isRefused = false) : Exception(message)
{
    /// <summary>The other computer said no (a request refused, a wrong code) – not a network error.</summary>
    public bool IsRefused { get; } = isRefused;
}

/// <summary>The other computer of a connection as its handshake showed it.</summary>
public sealed record PeerInfo(Guid ComputerId, string Name, ComputerPlatform Platform, string PublicKey, string Fingerprint, int Port, string Address)
{
    /// <summary>What the connection is for (null: the link of mouse and keyboard; else <see cref="TransferPurpose"/>).</summary>
    public string? Purpose { get; init; }

    /// <summary>It understands moves as totals and datagrams (<see cref="Hello.MoveDatagrams"/>).</summary>
    public bool MoveDatagrams { get; init; }
}

/// <summary>
/// Frames on a stream: a length (4 bytes, big-endian) and the bytes; after <see cref="EnableEncryption"/> every frame is AES-256-GCM with a counter
/// as nonce (one key per direction) and its tag – a frame that was changed, replayed or dropped ends the connection.
/// </summary>
public sealed class FrameStream(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private AesGcm? _send;
    private AesGcm? _receive;
    private ulong _sendCounter;
    private ulong _receiveCounter;

    public void EnableEncryption(byte[] sendKey, byte[] receiveKey)
    {
        _send = new AesGcm(sendKey, 16);
        _receive = new AesGcm(receiveKey, 16);
        DatagramSendKey = MoveDatagram.KeyOf(sendKey);
        DatagramReceiveKey = MoveDatagram.KeyOf(receiveKey);
    }

    /// <summary>The key of the <see cref="MoveDatagram"/>s this side sends (derived from the key of its frames; null before the handshake).</summary>
    public byte[]? DatagramSendKey { get; private set; }

    /// <summary>The key of the <see cref="MoveDatagram"/>s the other side sends.</summary>
    public byte[]? DatagramReceiveKey { get; private set; }

    public Task WriteAsync(byte[] payload, CancellationToken cancellationToken) => WriteAsync([payload], cancellationToken);

    /// <summary>Writes several frames at once (one write: a burst of messages goes out together).</summary>
    public async Task WriteAsync(IReadOnlyList<byte[]> payloads, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var length = payloads.Sum(payload => 4 + payload.Length + (_send is null ? 0 : 16));
            var frames = new byte[length];
            var at = 0;
            foreach (var payload in payloads)
            {
                var bodyLength = payload.Length + (_send is null ? 0 : 16);
                BinaryPrimitives.WriteInt32BigEndian(frames.AsSpan(at), bodyLength);
                at += 4;
                if (_send is { } aes)
                {
                    aes.Encrypt(Nonce(_sendCounter++), payload, frames.AsSpan(at, payload.Length), frames.AsSpan(at + payload.Length, 16));
                }
                else
                {
                    payload.CopyTo(frames, at);
                }

                at += bodyLength;
            }

            await stream.WriteAsync(frames, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 0 || length > GlideProtocol.MaxFrameLength + 16)
        {
            throw new GlideConnectionException(T("Die Gegenseite sendet keine ThixGlide-Daten.", "The other computer is not sending ThixGlide data."));
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        if (_receive is not { } aes)
        {
            return body;
        }

        if (length < 16)
        {
            throw new GlideConnectionException(T("Ein verschlüsseltes Paket war beschädigt.", "An encrypted packet was damaged."));
        }

        var plain = new byte[length - 16];
        try
        {
            aes.Decrypt(Nonce(_receiveCounter++), body.AsSpan(0, plain.Length), body.AsSpan(plain.Length), plain);
        }
        catch (CryptographicException)
        {
            throw new GlideConnectionException(T("Ein verschlüsseltes Paket war verändert – die Verbindung wurde getrennt.", "An encrypted packet was altered – the connection was closed."));
        }

        return plain;
    }

    public async Task WriteJsonAsync<T>(T value, CancellationToken cancellationToken) =>
        await WriteAsync(JsonSerializer.SerializeToUtf8Bytes(value, GlideProtocol.Json), cancellationToken);

    public async Task<T> ReadJsonAsync<T>(CancellationToken cancellationToken)
    {
        var bytes = await ReadAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, GlideProtocol.Json) ?? throw new GlideConnectionException(CoreLanguage.T("Die Gegenseite sendet keine ThixGlide-Daten.", "The other computer is not sending ThixGlide data."));
        }
        catch (JsonException)
        {
            throw new GlideConnectionException(CoreLanguage.T("Die Gegenseite sendet keine ThixGlide-Daten.", "The other computer is not sending ThixGlide data."));
        }
    }

    public void Dispose()
    {
        _send?.Dispose();
        _receive?.Dispose();
        stream.Dispose();
        _writeGate.Dispose();
    }

    private static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        return nonce;
    }
}

/// <summary>What the called computer decides about a caller whose key it now knows.</summary>
/// <param name="Peer">The caller.</param>
/// <param name="ComparisonCode">The six digits both screens show while a request waits.</param>
/// <param name="CodeProof">The HMAC of a typed pairing code (null: none).</param>
/// <param name="Transcript">The transcript of the handshake (to check the code proof).</param>
public sealed record IncomingCaller(PeerInfo Peer, string ComparisonCode, byte[]? CodeProof, byte[] Transcript);

/// <summary>What the called computer answers: at once, or Waiting and then the person's decision.</summary>
public sealed record CallerDecision(Verdict Verdict, Task<Verdict>? Later = null, string? AnswerCode = null);

/// <summary>The handshake of <see cref="GlideProtocol"/>, for both sides.</summary>
public static class GlideHandshake
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Calls another computer. <paramref name="code"/>: a pairing code the person typed. <paramref name="onWaiting"/>: the other computer asks its
    /// person – show the comparison code. <paramref name="sign"/>: the key that signs (default: the one of this installation; tests: another computer).
    /// Returns the other computer and how it was trusted.
    /// </summary>
    public static async Task<(PeerInfo Peer, VerdictOutcome FirstAnswer, bool CodeProven)> CallAsync(FrameStream frames, Hello mine, string address, string? code,
        Action<PeerInfo, string>? onWaiting, CancellationToken cancellationToken, Func<byte[], byte[]>? sign = null)
    {
        sign ??= data => DeviceIdentity.Sign(data);
        using var session = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hello = mine with
        {
            SessionKey = Convert.ToBase64String(session.ExportSubjectPublicKeyInfo()),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            WithCode = code is not null,
        };
        var helloBytes = JsonSerializer.SerializeToUtf8Bytes(hello, GlideProtocol.Json);
        await frames.WriteAsync(helloBytes, cancellationToken);
        var theirBytes = await frames.ReadAsync(cancellationToken);
        var theirs = ParseHello(theirBytes, mine.ComputerId);
        var peer = PeerOf(theirs, address);

        var transcript = GlideProtocol.Transcript(helloBytes, theirBytes);
        var (toCalled, toCaller) = GlideProtocol.SessionKeys(SharedSecret(session, theirs.SessionKey), transcript);
        frames.EnableEncryption(toCalled, toCaller);

        await frames.WriteJsonAsync(new Proof
        {
            Signature = Convert.ToBase64String(sign(GlideProtocol.SignedPart(transcript, isCaller: true))),
            CodeProof = code is null ? null : Convert.ToBase64String(GlideProtocol.CodeProof(code, transcript, isCaller: true)),
        }, cancellationToken);

        var proof = await frames.ReadJsonAsync<Proof>(cancellationToken);
        CheckSignature(peer, proof, transcript, isCaller: false);

        var first = await frames.ReadJsonAsync<Verdict>(cancellationToken);
        var verdict = first;
        if (verdict.Outcome == VerdictOutcome.Waiting)
        {
            onWaiting?.Invoke(peer, GlideProtocol.ComparisonCode(transcript));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                verdict = await frames.ReadJsonAsync<Verdict>(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GlideConnectionException(F("„{0}“ hat die Anfrage nicht rechtzeitig beantwortet.", "“{0}” did not answer the request in time.", peer.Name), isRefused: true);
            }
        }

        if (verdict.Outcome != VerdictOutcome.Accepted)
        {
            throw new GlideConnectionException(verdict.Message.Length > 0 ? verdict.Message : F("„{0}“ hat die Verbindung abgelehnt.", "“{0}” refused the connection.", peer.Name), isRefused: true);
        }

        var codeProven = false;
        if (code is not null)
        {
            if (proof.CodeProof is not { } answer || !Matches(answer, GlideProtocol.CodeProof(code, transcript, isCaller: false)))
            {
                throw new GlideConnectionException(F("„{0}“ konnte den Kopplungscode nicht bestätigen.", "“{0}” could not confirm the pairing code.", peer.Name), isRefused: true);
            }

            codeProven = true;
        }

        return (peer, first.Outcome, codeProven);
    }

    /// <summary>
    /// Answers a computer that called. <paramref name="decide"/> looks at the caller (paired? the right code? ask the person?); a Waiting decision
    /// sends Waiting first and the person's answer later.
    /// </summary>
    public static async Task<PeerInfo> AnswerAsync(FrameStream frames, Hello mine, string address, Func<IncomingCaller, CallerDecision> decide,
        CancellationToken cancellationToken, Func<byte[], byte[]>? sign = null)
    {
        sign ??= data => DeviceIdentity.Sign(data);
        var theirBytes = await frames.ReadAsync(cancellationToken);
        var theirs = ParseHello(theirBytes, mine.ComputerId);
        var peer = PeerOf(theirs, address);

        using var session = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var hello = mine with
        {
            SessionKey = Convert.ToBase64String(session.ExportSubjectPublicKeyInfo()),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
            WithCode = false,
        };
        var helloBytes = JsonSerializer.SerializeToUtf8Bytes(hello, GlideProtocol.Json);
        await frames.WriteAsync(helloBytes, cancellationToken);

        var transcript = GlideProtocol.Transcript(theirBytes, helloBytes);
        var (toCalled, toCaller) = GlideProtocol.SessionKeys(SharedSecret(session, theirs.SessionKey), transcript);
        frames.EnableEncryption(toCaller, toCalled);

        var proof = await frames.ReadJsonAsync<Proof>(cancellationToken);
        CheckSignature(peer, proof, transcript, isCaller: true);
        var codeProof = theirs.WithCode && proof.CodeProof is { } typed ? Convert.FromBase64String(typed) : null;

        var decision = decide(new IncomingCaller(peer, GlideProtocol.ComparisonCode(transcript), codeProof, transcript));
        await frames.WriteJsonAsync(new Proof
        {
            Signature = Convert.ToBase64String(sign(GlideProtocol.SignedPart(transcript, isCaller: false))),
            // only after the caller proved the code: an HMAC of the code never goes to somebody who does not know it
            CodeProof = decision.AnswerCode is { } answerCode ? Convert.ToBase64String(GlideProtocol.CodeProof(answerCode, transcript, isCaller: false)) : null,
        }, cancellationToken);

        await frames.WriteJsonAsync(decision.Verdict, cancellationToken);
        var verdict = decision.Verdict;
        if (verdict.Outcome == VerdictOutcome.Waiting && decision.Later is { } later)
        {
            verdict = await later.WaitAsync(RequestTimeout, cancellationToken).ContinueWith(task =>
                task.IsCompletedSuccessfully ? task.Result : new Verdict(VerdictOutcome.Refused, "Die Anfrage wurde nicht rechtzeitig beantwortet."), TaskScheduler.Default);
            await frames.WriteJsonAsync(verdict, cancellationToken);
        }

        if (verdict.Outcome != VerdictOutcome.Accepted)
        {
            throw new GlideConnectionException(verdict.Message, isRefused: true);
        }

        return peer;
    }

    private static Hello ParseHello(byte[] bytes, Guid myId)
    {
        Hello? hello;
        try
        {
            hello = JsonSerializer.Deserialize<Hello>(bytes, GlideProtocol.Json);
        }
        catch (JsonException)
        {
            hello = null;
        }

        if (hello is null || hello.ComputerId == Guid.Empty || hello.PublicKey.Length == 0 || hello.SessionKey.Length == 0)
        {
            throw new GlideConnectionException(T("Unter dieser Adresse antwortet kein ThixGlide.", "No ThixGlide answers at this address."));
        }

        if (hello.Version != GlideProtocol.Version)
        {
            throw new GlideConnectionException(F("„{0}“ hat eine andere ThixGlide-Version – bitte beide Computer aktualisieren.",
                "“{0}” has a different ThixGlide version – please update both computers.", hello.Name));
        }

        if (hello.ComputerId == myId)
        {
            throw new GlideConnectionException(T("Das ist dieser Computer selbst.", "That is this computer itself."));
        }

        return hello;
    }

    private static PeerInfo PeerOf(Hello hello, string address) => new(hello.ComputerId, hello.Name.Trim().Length > 0 ? hello.Name.Trim() : "Unbenannt",
        hello.Platform, hello.PublicKey, DeviceIdentity.FingerprintOf(hello.PublicKey), hello.Port, address) { Purpose = hello.Purpose, MoveDatagrams = hello.MoveDatagrams };

    private static byte[] SharedSecret(ECDiffieHellman session, string theirSessionKey)
    {
        try
        {
            using var theirs = ECDiffieHellman.Create();
            theirs.ImportSubjectPublicKeyInfo(Convert.FromBase64String(theirSessionKey), out _);
            return session.DeriveRawSecretAgreement(theirs.PublicKey);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            throw new GlideConnectionException(T("Der Schlüssel der Gegenseite ist ungültig.", "The key of the other computer is not valid."));
        }
    }

    private static void CheckSignature(PeerInfo peer, Proof proof, byte[] transcript, bool isCaller)
    {
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(proof.Signature);
        }
        catch (FormatException)
        {
            signature = [];
        }

        if (!DeviceIdentity.Verify(peer.PublicKey, GlideProtocol.SignedPart(transcript, isCaller), signature))
        {
            throw new GlideConnectionException(F("„{0}“ konnte nicht beweisen, dass es der Computer mit diesem Schlüssel ist.",
                "“{0}” could not prove that it is the computer with this key.", peer.Name));
        }
    }

    internal static bool Matches(string base64, byte[] expected)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(base64), expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// An established, encrypted connection to another computer: messages go out through a queue (the input hooks never wait for the network; a
/// burst goes out in one write, moves waiting in it are summed), a reader raises <see cref="MessageReceived"/>, pings every 3 s keep it alive,
/// notice a computer that went away (10 s of silence) and measure the round trip.
///
/// <b>Moves</b> (<see cref="SendMove"/>; with a computer that understands it, <see cref="PeerInfo.MoveDatagrams"/>): the link sums them up to a
/// <see cref="MoveTotal"/> and sends that – at most every 2 ms – as a <see cref="MoveDatagram"/> as soon as the other side said they arrive
/// (<see cref="MessageKind.DatagramsArrive"/>), else on the link. The total also goes on the link before Enter (where the moves start from),
/// before a button and the wheel (they land where the pointer is) and when the mouse rests (a lost datagram). While this computer's mouse is over
/// there, a datagram goes at least every 50 ms: Wi-Fi of the other computer dozes off between packets, and its first move came up to 100 ms late.
/// The receiving side turns totals into moves (<see cref="MessageKind.Move"/> for <see cref="MessageReceived"/>) while <see cref="ReceivesMoves"/>
/// says so; a datagram that overtook its Enter waits for <see cref="ReplayPendingMoves"/>.
/// </summary>
public sealed class GlideLink : IDisposable
{
    /// <summary>The shortest time between two totals: a mouse reports up to 8000 times a second, 500 totals are plenty and gentle on Wi-Fi.</summary>
    private static readonly long TotalGap = Stopwatch.Frequency / 500;

    /// <summary>The mouse rested this long: its total goes on the link as well (the last datagram may have been lost).</summary>
    private static readonly long RestTime = Stopwatch.Frequency / 40;

    /// <summary>While the mouse is over there: a datagram at least this often (keeps the Wi-Fi of the other computer awake).</summary>
    private static readonly long KeepAwakeGap = Stopwatch.Frequency / 20;

    private readonly FrameStream _frames;
    private readonly TcpClient? _client;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sendGate = new();
    private readonly object _receiveGate = new();
    private readonly AesGcm? _datagramSend;
    private readonly AesGcm? _datagramReceive;
    private readonly long[] _roundTrips = new long[20];
    private long _lastReceived = Environment.TickCount64;
    private int _closed;
    private Timer? _ticker;

    // ---- sending moves (under _sendGate)
    private long _movedX;
    private long _movedY;
    private MoveTotal _sent;
    private MoveTotal _onLink;
    private long _lastMoveAt;
    private long _lastTotalAt;
    private long _lastDatagramAt;
    private long _lastProbeAt;
    private bool _datagramsArrive;
    private long _datagramsSent;

    // ---- receiving moves (under _receiveGate)
    private MoveTotal _received;
    private MoveTotal? _pending;
    private bool _saidDatagramsArrive;
    private long _datagramsReceived;

    private int _roundTripCount;

    public GlideLink(PeerInfo peer, FrameStream frames, TcpClient? client, bool isOutgoing)
    {
        Peer = peer;
        _frames = frames;
        _client = client;
        IsOutgoing = isOutgoing;
        if (client is not null)
        {
            client.NoDelay = true;
        }

        if (peer.MoveDatagrams && frames.DatagramSendKey is { } send && frames.DatagramReceiveKey is { } receive)
        {
            _datagramSend = new AesGcm(send, 16);
            _datagramReceive = new AesGcm(receive, 16);
        }
    }

    public PeerInfo Peer { get; }

    /// <summary>This computer called (else: it was called).</summary>
    public bool IsOutgoing { get; }

    public DateTimeOffset ConnectedAt { get; } = AppClock.UtcNow;

    public bool IsClosed => _closed != 0;

    /// <summary>The socket the datagrams of moves go out on and come in from (null: moves only on the link). Set before <see cref="Start"/>.</summary>
    public DatagramSocket? Datagrams { get; set; }

    /// <summary>Where this computer's datagrams go: the address of the other computer, the port it listens on (tests: their own socket).</summary>
    public IPEndPoint? DatagramTarget { get; set; }

    /// <summary>This computer moves its pointer with the moves of the other one now (null: always) – else a datagram waits for Enter.</summary>
    public Func<bool>? ReceivesMoves { get; set; }

    /// <summary>This computer's mouse is over there now (null: never) – datagrams keep its Wi-Fi awake.</summary>
    public Func<bool>? SendsMoves { get; set; }

    /// <summary>How the moves travel to the other computer – for the log.</summary>
    public string MovesWay
    {
        get
        {
            lock (_sendGate)
            {
                return !Peer.MoveDatagrams ? "moves on the link (older ThixGlide there)"
                    : _datagramsArrive ? $"moves as datagrams ({_datagramsSent} sent)"
                    : "moves on the link (its datagrams do not arrive: firewall for UDP?)";
            }
        }
    }

    /// <summary>The round trip of the last pings (median, longest; milliseconds) – null before the first answer (or an older version there).</summary>
    public (double Median, double Longest)? RoundTrip
    {
        get
        {
            lock (_roundTrips)
            {
                if (_roundTripCount == 0)
                {
                    return null;
                }

                var known = _roundTrips.Take(Math.Min(_roundTripCount, _roundTrips.Length)).Order().ToList();
                var milliseconds = 1000.0 / Stopwatch.Frequency;
                return (known[known.Count / 2] * milliseconds, known[^1] * milliseconds);
            }
        }
    }

    public event EventHandler<GlideMessage>? MessageReceived;

    public event EventHandler<string>? Closed;

    public void Start()
    {
        if (DatagramTarget is null && Datagrams is not null && (_client?.Client.RemoteEndPoint as IPEndPoint)?.Address is { } address)
        {
            DatagramTarget = new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, Peer.Port > 0 ? Peer.Port : GlideProtocol.DefaultPort);
        }

        BackgroundWork.Run(WriteLoopAsync);
        BackgroundWork.Run(ReadLoopAsync);
        BackgroundWork.Run(PingLoopAsync);
        if (Peer.MoveDatagrams)
        {
            _ticker = new Timer(_ => Tick(), null, 0, 25);
        }
    }

    /// <summary>Queues a message (never blocks). Enter, a button and the wheel take the total of the moves along first.</summary>
    public void Send(GlideMessage message)
    {
        if (IsClosed)
        {
            return;
        }

        if (Peer.MoveDatagrams && message.Kind is MessageKind.Enter or MessageKind.Button or MessageKind.Wheel)
        {
            lock (_sendGate)
            {
                TotalOnLink();
                Enqueue(message);
            }

            return;
        }

        Enqueue(message);
    }

    /// <summary>A move of this computer's mouse while it is over there (the input hook: never blocks, never waits for the network).</summary>
    public void SendMove(int dx, int dy)
    {
        if (IsClosed || (dx == 0 && dy == 0))
        {
            return;
        }

        if (!Peer.MoveDatagrams)
        {
            Enqueue(GlideMessage.Move(dx, dy));
            return;
        }

        lock (_sendGate)
        {
            _movedX += dx;
            _movedY += dy;
            _lastMoveAt = Stopwatch.GetTimestamp();
            if (_lastMoveAt - _lastTotalAt >= TotalGap)
            {
                SendTotal();
            }
        }
    }

    /// <summary>A datagram of the other computer (the receive thread of <see cref="Datagrams"/>).</summary>
    public void ReceiveDatagram(byte[] datagram)
    {
        if (IsClosed || _datagramReceive is null)
        {
            return;
        }

        var tell = false;
        lock (_receiveGate)
        {
            if (IsClosed || MoveDatagram.Open(_datagramReceive, datagram) is not { } total)
            {
                return;
            }

            _datagramsReceived++;
            if (!_saidDatagramsArrive)
            {
                _saidDatagramsArrive = tell = true;
            }

            Take(total, onLink: false);
        }

        if (tell)
        {
            Enqueue(GlideMessage.Simple(MessageKind.DatagramsArrive));
        }
    }

    /// <summary>The pointer came in (Enter): a total that arrived before it moves the pointer now.</summary>
    public void ReplayPendingMoves()
    {
        lock (_receiveGate)
        {
            if (_pending is { } pending && pending.Number > _received.Number && (ReceivesMoves?.Invoke() ?? true))
            {
                Apply(pending);
            }
        }
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _ticker?.Dispose();
        _outgoing.Writer.TryComplete();
        try
        {
            _client?.Close();
            _frames.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
        {
        }

        lock (_sendGate)
        {
            _datagramSend?.Dispose();
        }

        lock (_receiveGate)
        {
            _datagramReceive?.Dispose();
        }

        Closed?.Invoke(this, reason);
    }

    public void Dispose() => Close(T("Beendet", "Ended"));

    // ---- Sending moves ------------------------------------------------------------------------------------------------

    /// <summary>The total of the moves goes out – as a datagram when they arrive, else on the link (under _sendGate).</summary>
    private void SendTotal()
    {
        _sent = new MoveTotal(_sent.Number + 1, _movedX, _movedY);
        _lastTotalAt = Stopwatch.GetTimestamp();
        if (_datagramsArrive && SendDatagram(_sent))
        {
            return;
        }

        Enqueue(GlideMessage.TotalOf(_sent));
        _onLink = _sent;
    }

    /// <summary>The total on the link, when the link does not have it yet (under _sendGate).</summary>
    private void TotalOnLink()
    {
        if (_sent.X != _movedX || _sent.Y != _movedY)
        {
            _sent = new MoveTotal(_sent.Number + 1, _movedX, _movedY);
            _lastTotalAt = Stopwatch.GetTimestamp();
        }

        if (_onLink.X != _sent.X || _onLink.Y != _sent.Y)
        {
            Enqueue(GlideMessage.TotalOf(_sent));
            _onLink = _sent;
        }
    }

    /// <summary>A datagram with the total as it is (a new number: never twice under one key).</summary>
    private bool SendDatagram(MoveTotal total)
    {
        if (Datagrams is not { } socket || DatagramTarget is not { } target || _datagramSend is null || IsClosed)
        {
            return false;
        }

        if (!socket.Send(MoveDatagram.Seal(_datagramSend, socket.ComputerId, total), target))
        {
            return false;
        }

        _lastDatagramAt = Stopwatch.GetTimestamp();
        _datagramsSent++;
        return true;
    }

    /// <summary>
    /// Every 25 ms: what waited for the gap goes out, a resting mouse puts its total on the link, datagrams are tried until they arrive, and
    /// while the mouse is over there one goes at least every 50 ms.
    /// </summary>
    private void Tick()
    {
        if (IsClosed)
        {
            return;
        }

        // asked before the lock: the engine's lock is never taken inside this one
        var mouseThere = SendsMoves?.Invoke() ?? false;
        var now = Stopwatch.GetTimestamp();
        lock (_sendGate)
        {
            if ((_sent.X != _movedX || _sent.Y != _movedY) && now - _lastTotalAt >= TotalGap)
            {
                SendTotal();
            }

            if ((_onLink.X != _movedX || _onLink.Y != _movedY) && now - _lastMoveAt >= RestTime)
            {
                TotalOnLink();
            }

            if (!_datagramsArrive)
            {
                // a probe: twice a second at first (the other side may not know this link yet), then every 3 s
                var connectedFor = AppClock.UtcNow - ConnectedAt;
                var probeGap = connectedFor < TimeSpan.FromSeconds(10) ? Stopwatch.Frequency / 2 : Stopwatch.Frequency * 3;
                if (now - _lastProbeAt >= probeGap)
                {
                    _lastProbeAt = now;
                    _sent = _sent with { Number = _sent.Number + 1 };
                    SendDatagram(_sent);
                }
            }
            else if (mouseThere && now - _lastDatagramAt >= KeepAwakeGap)
            {
                _sent = _sent with { Number = _sent.Number + 1 };
                SendDatagram(_sent);
            }
        }
    }

    // ---- Receiving moves ----------------------------------------------------------------------------------------------

    /// <summary>
    /// A total from the other computer (under _receiveGate). Newer than the last one: it moves the pointer – while this computer takes the moves
    /// of that one; else a total on the link is where the next moves start from, and a datagram waits (it may have overtaken its Enter).
    /// </summary>
    private void Take(MoveTotal total, bool onLink)
    {
        if (total.Number <= _received.Number)
        {
            return;
        }

        if (ReceivesMoves?.Invoke() ?? true)
        {
            Apply(total);
            return;
        }

        if (onLink)
        {
            _received = total;
            if (_pending is { } pending && pending.Number <= total.Number)
            {
                _pending = null;
            }
        }
        else if (_pending is not { } known || total.Number > known.Number)
        {
            _pending = total;
        }
    }

    /// <summary>The pointer moves by what came since the last total (under _receiveGate: one move after the other).</summary>
    private void Apply(MoveTotal total)
    {
        var (dx, dy) = total.Since(_received);
        _received = total;
        _pending = null;
        if (dx != 0 || dy != 0)
        {
            Raise(GlideMessage.Move(dx, dy));
        }
    }

    private void Raise(GlideMessage message)
    {
        try
        {
            MessageReceived?.Invoke(this, message);
        }
        catch (Exception exception)
        {
            Log.Warning($"A message of {Peer.Name} failed: {exception.Message}");
        }
    }

    // ---- The connection -----------------------------------------------------------------------------------------------

    private void Enqueue(GlideMessage message)
    {
        if (!IsClosed)
        {
            _outgoing.Writer.TryWrite(message.Encode());
        }
    }

    private async Task WriteLoopAsync()
    {
        var burst = new List<byte[]>();
        try
        {
            while (await _outgoing.Reader.WaitToReadAsync(_stop.Token))
            {
                burst.Clear();
                while (burst.Count < 256 && _outgoing.Reader.TryRead(out var payload))
                {
                    AddToBurst(burst, payload);
                }

                if (burst.Count > 0)
                {
                    await _frames.WriteAsync(burst, _stop.Token);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
            Close(T("Die Verbindung wurde unterbrochen.", "The connection was interrupted."));
        }
    }

    /// <summary>Moves waiting one after the other become one (the network was slower than the mouse): the pointer catches up at once.</summary>
    internal static void AddToBurst(List<byte[]> burst, byte[] payload)
    {
        if (burst.Count > 0 && payload.Length > 0 && burst[^1] is { Length: > 0 } last && last[0] == payload[0])
        {
            if (payload[0] == (byte)MessageKind.MoveTotal)
            {
                burst[^1] = payload;
                return;
            }

            if (payload[0] == (byte)MessageKind.Move && GlideMessage.Decode(last) is { } before && GlideMessage.Decode(payload) is { } after)
            {
                burst[^1] = GlideMessage.Move((int)Math.Clamp((long)before.X + after.X, int.MinValue, int.MaxValue),
                    (int)Math.Clamp((long)before.Y + after.Y, int.MinValue, int.MaxValue)).Encode();
                return;
            }
        }

        burst.Add(payload);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var bytes = await _frames.ReadAsync(_stop.Token);
                Interlocked.Exchange(ref _lastReceived, Environment.TickCount64);
                if (GlideMessage.Decode(bytes) is not { } message)
                {
                    continue;
                }

                switch (message.Kind)
                {
                    case MessageKind.Ping:
                        Enqueue(message.Stamp != 0 ? GlideMessage.Stamped(MessageKind.Pong, message.Stamp) : GlideMessage.Simple(MessageKind.Pong));
                        continue;
                    case MessageKind.Pong:
                        if (message.Stamp != 0)
                        {
                            NoteRoundTrip(Stopwatch.GetTimestamp() - message.Stamp);
                        }

                        continue;
                    case MessageKind.Bye:
                        Close(F("„{0}“ hat die Verbindung beendet.", "“{0}” ended the connection.", Peer.Name));
                        return;
                    case MessageKind.MoveTotal:
                        lock (_receiveGate)
                        {
                            Take(message.Total, onLink: true);
                        }

                        continue;
                    case MessageKind.DatagramsArrive:
                        lock (_sendGate)
                        {
                            if (!_datagramsArrive && Peer.MoveDatagrams)
                            {
                                _datagramsArrive = true;
                                Log.Info($"{Peer.Name}: the datagrams arrive – moves go as datagrams to {DatagramTarget}");
                            }
                        }

                        continue;
                }

                Raise(message);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException
                                              or EndOfStreamException or GlideConnectionException or InvalidOperationException)
        {
            Close(exception is GlideConnectionException glide ? glide.Message : T("Die Verbindung wurde unterbrochen.", "The connection was interrupted."));
        }
    }

    private void NoteRoundTrip(long ticks)
    {
        if (ticks <= 0 || ticks > Stopwatch.Frequency * 60)
        {
            return;
        }

        lock (_roundTrips)
        {
            _roundTrips[_roundTripCount % _roundTrips.Length] = ticks;
            _roundTripCount++;
        }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _stop.Token);
                if (Environment.TickCount64 - Interlocked.Read(ref _lastReceived) > 10_000)
                {
                    Close(F("„{0}“ antwortet nicht mehr.", "“{0}” is not answering anymore.", Peer.Name));
                    return;
                }

                Enqueue(GlideMessage.Stamped(MessageKind.Ping, Stopwatch.GetTimestamp()));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
