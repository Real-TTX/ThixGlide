using System.Buffers.Binary;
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
    }

    public async Task WriteAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var body = payload;
            if (_send is { } aes)
            {
                body = new byte[payload.Length + 16];
                aes.Encrypt(Nonce(_sendCounter++), payload, body.AsSpan(0, payload.Length), body.AsSpan(payload.Length));
            }

            var frame = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
            body.CopyTo(frame, 4);
            await stream.WriteAsync(frame, cancellationToken);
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
            throw new GlideConnectionException("Die Gegenseite sendet keine ThixGlide-Daten.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        if (_receive is not { } aes)
        {
            return body;
        }

        if (length < 16)
        {
            throw new GlideConnectionException("Ein verschlüsseltes Paket war beschädigt.");
        }

        var plain = new byte[length - 16];
        try
        {
            aes.Decrypt(Nonce(_receiveCounter++), body.AsSpan(0, plain.Length), body.AsSpan(plain.Length), plain);
        }
        catch (CryptographicException)
        {
            throw new GlideConnectionException("Ein verschlüsseltes Paket war verändert – die Verbindung wurde getrennt.");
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
            return JsonSerializer.Deserialize<T>(bytes, GlideProtocol.Json) ?? throw new GlideConnectionException("Die Gegenseite sendet keine ThixGlide-Daten.");
        }
        catch (JsonException)
        {
            throw new GlideConnectionException("Die Gegenseite sendet keine ThixGlide-Daten.");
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
                throw new GlideConnectionException($"„{peer.Name}“ hat die Anfrage nicht rechtzeitig beantwortet.", isRefused: true);
            }
        }

        if (verdict.Outcome != VerdictOutcome.Accepted)
        {
            throw new GlideConnectionException(verdict.Message.Length > 0 ? verdict.Message : $"„{peer.Name}“ hat die Verbindung abgelehnt.", isRefused: true);
        }

        var codeProven = false;
        if (code is not null)
        {
            if (proof.CodeProof is not { } answer || !Matches(answer, GlideProtocol.CodeProof(code, transcript, isCaller: false)))
            {
                throw new GlideConnectionException($"„{peer.Name}“ konnte den Kopplungscode nicht bestätigen.", isRefused: true);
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
            throw new GlideConnectionException("Unter dieser Adresse antwortet kein ThixGlide.");
        }

        if (hello.Version != GlideProtocol.Version)
        {
            throw new GlideConnectionException($"„{hello.Name}“ hat eine andere ThixGlide-Version – bitte beide Computer aktualisieren.");
        }

        if (hello.ComputerId == myId)
        {
            throw new GlideConnectionException("Das ist dieser Computer selbst.");
        }

        return hello;
    }

    private static PeerInfo PeerOf(Hello hello, string address) => new(hello.ComputerId, hello.Name.Trim().Length > 0 ? hello.Name.Trim() : "Unbenannt",
        hello.Platform, hello.PublicKey, DeviceIdentity.FingerprintOf(hello.PublicKey), hello.Port, address) { Purpose = hello.Purpose };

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
            throw new GlideConnectionException("Der Schlüssel der Gegenseite ist ungültig.");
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
            throw new GlideConnectionException($"„{peer.Name}“ konnte nicht beweisen, dass es der Computer mit diesem Schlüssel ist.");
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
/// An established, encrypted connection to another computer: messages go out through a queue (the input hooks never wait for the network),
/// a reader raises <see cref="MessageReceived"/>, pings every 3 s keep it alive and notice a computer that went away (10 s of silence).
/// </summary>
public sealed class GlideLink : IDisposable
{
    private readonly FrameStream _frames;
    private readonly TcpClient? _client;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private long _lastReceived = Environment.TickCount64;
    private int _closed;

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
    }

    public PeerInfo Peer { get; }

    /// <summary>This computer called (else: it was called).</summary>
    public bool IsOutgoing { get; }

    public DateTimeOffset ConnectedAt { get; } = AppClock.UtcNow;

    public bool IsClosed => _closed != 0;

    public event EventHandler<GlideMessage>? MessageReceived;

    public event EventHandler<string>? Closed;

    public void Start()
    {
        _ = Task.Run(WriteLoopAsync);
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(PingLoopAsync);
    }

    /// <summary>Queues a message (never blocks).</summary>
    public void Send(GlideMessage message)
    {
        if (!IsClosed)
        {
            _outgoing.Writer.TryWrite(message.Encode());
        }
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _outgoing.Writer.TryComplete();
        try
        {
            _client?.Close();
            _frames.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
        {
        }

        Closed?.Invoke(this, reason);
    }

    public void Dispose() => Close("Beendet");

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var payload in _outgoing.Reader.ReadAllAsync(_stop.Token))
            {
                await _frames.WriteAsync(payload, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
            Close("Die Verbindung wurde unterbrochen.");
        }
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
                        Send(GlideMessage.Simple(MessageKind.Pong));
                        continue;
                    case MessageKind.Pong:
                        continue;
                    case MessageKind.Bye:
                        Close($"„{Peer.Name}“ hat die Verbindung beendet.");
                        return;
                }

                try
                {
                    MessageReceived?.Invoke(this, message);
                }
                catch (Exception exception)
                {
                    Log.Warning($"A message of {Peer.Name} failed: {exception.Message}");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException
                                              or EndOfStreamException or GlideConnectionException or InvalidOperationException)
        {
            Close(exception is GlideConnectionException glide ? glide.Message : "Die Verbindung wurde unterbrochen.");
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
                    Close($"„{Peer.Name}“ antwortet nicht mehr.");
                    return;
                }

                Send(GlideMessage.Simple(MessageKind.Ping));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
