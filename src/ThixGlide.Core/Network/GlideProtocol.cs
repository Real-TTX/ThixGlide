using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Network;

/// <summary>
/// The protocol between two ThixGlide computers (TCP, default port 24860; UDP 24861 announces computers in the local network):
///
///  1. Both send a <see cref="Hello"/> in the clear: id, name, system, the public key of the installation, a fresh ECDH key (P-256) and a nonce.
///  2. Both derive the keys of the session from the ECDH secret with HKDF, salted with the transcript (SHA-256 of both hellos): one key for each
///     direction, AES-256-GCM with a counter as nonce from then on – every frame after the hellos is encrypted and authenticated.
///  3. Both send an <see cref="Proof"/>: a signature of the transcript with the key of the installation (so nobody in the middle can swap the ECDH
///     keys) and – when a pairing code was typed – an HMAC of the transcript with that code.
///  4. The computer that was called answers a <see cref="Verdict"/>: Accepted (paired, or the code was right), Waiting (a request: the person there
///     decides; both screens show the same six-digit comparison code from the transcript), or Refused.
///  5. Then <see cref="GlideMessage"/>s both ways: the pointer enters and leaves, moves, buttons, wheel, keys, the clipboard, pings.
///  6. Moves of two computers that both say <see cref="Hello.MoveDatagrams"/> travel as <see cref="MoveTotal"/>s – <see cref="MoveDatagram"/>s on the
///     UDP port of the same number (a lost one does not matter, none waits for another), on the connection when they do not arrive.
/// </summary>
public static class GlideProtocol
{
    public const int DefaultPort = 24860;

    public const int Version = 1;

    /// <summary>The largest frame (a clipboard text of 1 MB fits).</summary>
    public const int MaxFrameLength = 1_200_000;

    /// <summary>The longest clipboard text that travels (characters).</summary>
    public const int MaxClipboardLength = 500_000;

    /// <summary>The most places an arrangement may bring.</summary>
    public const int MaxArrangementPlaces = 256;

    public static readonly JsonSerializerOptions Json = CreateJson();

    /// <summary>The transcript of a handshake: SHA-256 over the hello of the caller and the hello of the called computer.</summary>
    public static byte[] Transcript(ReadOnlySpan<byte> callerHello, ReadOnlySpan<byte> calledHello)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("ThixGlide handshake 1"u8);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, callerHello.Length);
        hash.AppendData(length);
        hash.AppendData(callerHello);
        BinaryPrimitives.WriteInt32BigEndian(length, calledHello.Length);
        hash.AppendData(length);
        hash.AppendData(calledHello);
        return hash.GetHashAndReset();
    }

    /// <summary>The two keys of a session (caller → called, called → caller) from the ECDH secret.</summary>
    public static (byte[] CallerToCalled, byte[] CalledToCaller) SessionKeys(byte[] sharedSecret, byte[] transcript) => (
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, transcript, "ThixGlide caller to called"u8.ToArray()),
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, transcript, "ThixGlide called to caller"u8.ToArray()));

    /// <summary>What a computer signs: the transcript and its role.</summary>
    public static byte[] SignedPart(byte[] transcript, bool isCaller) =>
        [.. Encoding.ASCII.GetBytes(isCaller ? "ThixGlide caller proof" : "ThixGlide called proof"), .. transcript];

    /// <summary>The proof of a pairing code: HMAC-SHA256 of the transcript and the role, with the code as key.</summary>
    public static byte[] CodeProof(string code, byte[] transcript, bool isCaller) =>
        HMACSHA256.HashData(SHA256.HashData(Encoding.UTF8.GetBytes("ThixGlide pairing code " + NormalizeCode(code))), SignedPart(transcript, isCaller));

    /// <summary>The six digits both screens show while a request waits: if they match, nobody sits in between.</summary>
    public static string ComparisonCode(byte[] transcript)
    {
        var hash = SHA256.HashData([.. "ThixGlide comparison"u8, .. transcript]);
        var number = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return number.ToString("000 000", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A pairing code as typed: only its digits.</summary>
    public static string NormalizeCode(string code) => new([.. code.Where(char.IsAsciiDigit)]);

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

/// <summary>The first frame of each side (in the clear).</summary>
public sealed record Hello
{
    public int Version { get; init; } = GlideProtocol.Version;

    public Guid ComputerId { get; init; }

    public string Name { get; init; } = "";

    public ComputerPlatform Platform { get; init; }

    /// <summary>The public key of the installation (SubjectPublicKeyInfo, Base64).</summary>
    public string PublicKey { get; init; } = "";

    /// <summary>The ECDH key of this session (SubjectPublicKeyInfo, Base64).</summary>
    public string SessionKey { get; init; } = "";

    public string Nonce { get; init; } = "";

    /// <summary>The port this computer listens on (the other one can call back).</summary>
    public int Port { get; init; }

    /// <summary>The caller typed a pairing code (its proof follows).</summary>
    public bool WithCode { get; init; }

    /// <summary>What the connection is for: null = the link of mouse and keyboard; else a transfer of files (<see cref="TransferPurpose"/>).</summary>
    public string? Purpose { get; init; }

    /// <summary>
    /// This computer understands moves as totals (<see cref="MessageKind.MoveTotal"/>, <see cref="MoveDatagram"/>s on the UDP port of the same
    /// number). An older version does not send it: it gets <see cref="MessageKind.Move"/>s as before.
    /// </summary>
    public bool MoveDatagrams { get; init; }
}

/// <summary>The second frame of each side (encrypted).</summary>
public sealed record Proof
{
    public string Signature { get; init; } = "";

    public string? CodeProof { get; init; }
}

public enum VerdictOutcome
{
    Accepted = 0,
    Waiting = 1,
    Refused = 2,
}

/// <summary>The answer of the called computer (encrypted).</summary>
public sealed record Verdict(VerdictOutcome Outcome, string Message = "");

public enum MessageKind : byte
{
    /// <summary>The pointer comes in: through which edge of the receiver, how far along it.</summary>
    Enter = 1,

    /// <summary>
    /// The pointer went past an edge of the computer it is at (any edge): the computer the mouse belongs to decides with its arrangement where
    /// it goes – home, on to the next computer, or nowhere.
    /// </summary>
    Leave = 2,

    Move = 3,
    Button = 4,
    Wheel = 5,
    Key = 6,

    /// <summary>The text of the clipboard (UTF-8).</summary>
    Clipboard = 7,

    /// <summary>The computer that sent the mouse takes it back: the receiver lets go of every key.</summary>
    Release = 8,

    Ping = 9,
    Pong = 10,

    /// <summary>The sender ends the connection (quit, sharing off).</summary>
    Bye = 11,

    /// <summary>The arrangement of the sender: when it was changed by hand and the place of every computer (the newer one counts on both).</summary>
    Arrangement = 12,

    /// <summary>
    /// Files dragged over the edge come along with the pointer: an offer (its id, how many files, how many bytes, the first name). Let go on the
    /// computer that got it, it fetches them over a connection of their own (<see cref="TransferPurpose"/>) into the folder under the pointer.
    /// </summary>
    Files = 13,

    /// <summary>The clipboard holds files: an offer as with <see cref="Files"/>, fetched at once and put on the clipboard there.</summary>
    ClipboardFiles = 14,

    /// <summary>The clipboard holds an image: an offer of one PNG file, fetched at once and put on the clipboard there.</summary>
    ClipboardImage = 15,

    /// <summary>The computer that wants an offer cannot call its owner (a firewall): the owner calls and delivers it.</summary>
    FilesWanted = 16,

    /// <summary>
    /// The total of the moves sent on this link so far (<see cref="MoveTotal"/>) – on the link when datagrams do not arrive, before Enter (where
    /// the moves start from), before a button or the wheel (they land where the pointer is) and when the mouse rests (a datagram may be lost).
    /// </summary>
    MoveTotal = 17,

    /// <summary>The datagrams of the other computer arrive here: from now on it sends its moves as datagrams.</summary>
    DatagramsArrive = 18,

    /// <summary>
    /// The sender paused (Down = true) or goes on: nothing glides to or from it – a mouse stops at its edge. An older version skips it (and a
    /// paused computer gives a mouse that comes anyway back at once).
    /// </summary>
    Paused = 19,
}

/// <summary>
/// Where the pointer is, as the sum of all moves sent on a link: the <paramref name="Number"/> counts up with every total sent, so an older
/// total (a datagram that came late, one that came again) is ignored, and a lost one does not matter – the next one holds its movement as well.
/// </summary>
public readonly record struct MoveTotal(long Number, long X, long Y)
{
    /// <summary>The movement from <paramref name="before"/> to this total (clamped to what a move can hold).</summary>
    public (int Dx, int Dy) Since(MoveTotal before) => ((int)Math.Clamp(X - before.X, int.MinValue, int.MaxValue), (int)Math.Clamp(Y - before.Y, int.MinValue, int.MaxValue));
}

/// <summary>One message after the handshake – a compact binary form (kind, then the fields big-endian), so a move is 5 bytes.</summary>
public readonly record struct GlideMessage(MessageKind Kind, ScreenEdge Edge = ScreenEdge.Left, double Fraction = 0, int X = 0, int Y = 0,
    PointerButton Button = PointerButton.Left, ushort Key = 0, bool Down = false, string? Text = null, DateTimeOffset ChangedOn = default,
    IReadOnlyList<ArrangementPlace>? Places = null, Guid Offer = default, long Size = 0, MoveTotal Total = default, long Stamp = 0)
{
    /// <summary>The bytes of one place of an arrangement: the id of the computer, column, row.</summary>
    private const int PlaceLength = 16 + 4 + 4;

    /// <summary>The bytes of an offer before its title: id, bytes, files.</summary>
    private const int OfferLength = 16 + 8 + 4;

    /// <summary>The longest title of an offer that travels (characters).</summary>
    private const int MaxOfferTitle = 260;

    public static GlideMessage Enter(ScreenEdge edge, double fraction) => new(MessageKind.Enter, edge, fraction);

    public static GlideMessage Leave(ScreenEdge edge, double fraction) => new(MessageKind.Leave, edge, fraction);

    public static GlideMessage Move(int dx, int dy) => new(MessageKind.Move, X: dx, Y: dy);

    public static GlideMessage Click(PointerButton button, bool down) => new(MessageKind.Button, Button: button, Down: down);

    public static GlideMessage Scroll(int dx, int dy) => new(MessageKind.Wheel, X: dx, Y: dy);

    public static GlideMessage Press(ushort usage, bool down) => new(MessageKind.Key, Key: usage, Down: down);

    public static GlideMessage ClipboardText(string text) => new(MessageKind.Clipboard, Text: text);

    public static GlideMessage Simple(MessageKind kind) => new(kind);

    public static GlideMessage ArrangementOf(DateTimeOffset changedOn, IReadOnlyList<ArrangementPlace> places) =>
        new(MessageKind.Arrangement, ChangedOn: changedOn, Places: places);

    /// <summary>An offer of files (<see cref="MessageKind.Files"/>, <see cref="MessageKind.ClipboardFiles"/>, <see cref="MessageKind.ClipboardImage"/>).</summary>
    public static GlideMessage OfferOf(MessageKind kind, Guid offer, int count, long size, string title) =>
        new(kind, Offer: offer, X: count, Size: size, Text: title.Length > MaxOfferTitle ? title[..MaxOfferTitle] : title);

    public static GlideMessage Wanted(Guid offer) => new(MessageKind.FilesWanted, Offer: offer);

    public static GlideMessage TotalOf(MoveTotal total) => new(MessageKind.MoveTotal, Total: total);

    public static GlideMessage PausedState(bool paused) => new(MessageKind.Paused, Down: paused);

    /// <summary>A ping (or its pong) with the moment it was sent (<see cref="System.Diagnostics.Stopwatch"/> ticks of the pinging computer): the round trip.</summary>
    public static GlideMessage Stamped(MessageKind kind, long stamp) => new(kind, Stamp: stamp);

    public byte[] Encode()
    {
        switch (Kind)
        {
            case MessageKind.MoveTotal:
                var total = new byte[1 + 8 + 8 + 8];
                total[0] = (byte)Kind;
                BinaryPrimitives.WriteInt64BigEndian(total.AsSpan(1), Total.Number);
                BinaryPrimitives.WriteInt64BigEndian(total.AsSpan(9), Total.X);
                BinaryPrimitives.WriteInt64BigEndian(total.AsSpan(17), Total.Y);
                return total;
            case MessageKind.Ping or MessageKind.Pong when Stamp != 0:
                // an older version reads only the kind (and answers a pong without the stamp)
                var stamped = new byte[1 + 8];
                stamped[0] = (byte)Kind;
                BinaryPrimitives.WriteInt64BigEndian(stamped.AsSpan(1), Stamp);
                return stamped;
            case MessageKind.Files or MessageKind.ClipboardFiles or MessageKind.ClipboardImage:
                byte[] title = Encoding.UTF8.GetBytes(Text ?? "");
                var offer = new byte[1 + OfferLength + title.Length];
                offer[0] = (byte)Kind;
                Offer.TryWriteBytes(offer.AsSpan(1), bigEndian: true, out _);
                BinaryPrimitives.WriteInt64BigEndian(offer.AsSpan(17), Size);
                BinaryPrimitives.WriteInt32BigEndian(offer.AsSpan(25), X);
                title.CopyTo(offer, 1 + OfferLength);
                return offer;
            case MessageKind.FilesWanted:
                var wanted = new byte[1 + 16];
                wanted[0] = (byte)Kind;
                Offer.TryWriteBytes(wanted.AsSpan(1), bigEndian: true, out _);
                return wanted;
            case MessageKind.Enter or MessageKind.Leave:
                var edge = new byte[1 + 1 + 4];
                edge[0] = (byte)Kind;
                edge[1] = (byte)Edge;
                BinaryPrimitives.WriteSingleBigEndian(edge.AsSpan(2), (float)Fraction);
                return edge;
            case MessageKind.Move or MessageKind.Wheel:
                var move = new byte[1 + 4 + 4];
                move[0] = (byte)Kind;
                BinaryPrimitives.WriteInt32BigEndian(move.AsSpan(1), X);
                BinaryPrimitives.WriteInt32BigEndian(move.AsSpan(5), Y);
                return move;
            case MessageKind.Button:
                return [(byte)Kind, (byte)Button, Down ? (byte)1 : (byte)0];
            case MessageKind.Paused:
                return [(byte)Kind, Down ? (byte)1 : (byte)0];
            case MessageKind.Key:
                var key = new byte[1 + 2 + 1];
                key[0] = (byte)Kind;
                BinaryPrimitives.WriteUInt16BigEndian(key.AsSpan(1), Key);
                key[3] = Down ? (byte)1 : (byte)0;
                return key;
            case MessageKind.Clipboard:
                return [(byte)Kind, .. Encoding.UTF8.GetBytes(Text ?? "")];
            case MessageKind.Arrangement:
                var places = (Places ?? []).Take(GlideProtocol.MaxArrangementPlaces).ToList();
                var arrangement = new byte[1 + 8 + 2 + places.Count * PlaceLength];
                arrangement[0] = (byte)Kind;
                BinaryPrimitives.WriteInt64BigEndian(arrangement.AsSpan(1), ChangedOn.ToUnixTimeMilliseconds());
                BinaryPrimitives.WriteUInt16BigEndian(arrangement.AsSpan(9), (ushort)places.Count);
                for (var index = 0; index < places.Count; index++)
                {
                    var at = arrangement.AsSpan(11 + index * PlaceLength);
                    places[index].ComputerId.TryWriteBytes(at, bigEndian: true, out _);
                    BinaryPrimitives.WriteInt32BigEndian(at[16..], places[index].Column);
                    BinaryPrimitives.WriteInt32BigEndian(at[20..], places[index].Row);
                }

                return arrangement;
            default:
                return [(byte)Kind];
        }
    }

    /// <summary>A message from its bytes (null: unknown or broken – it is skipped).</summary>
    public static GlideMessage? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || !Enum.IsDefined((MessageKind)bytes[0]))
        {
            return null;
        }

        var kind = (MessageKind)bytes[0];
        var body = bytes[1..];
        switch (kind)
        {
            case MessageKind.MoveTotal:
                return body.Length < 24 ? null : new GlideMessage(kind, Total: new MoveTotal(BinaryPrimitives.ReadInt64BigEndian(body),
                    BinaryPrimitives.ReadInt64BigEndian(body[8..]), BinaryPrimitives.ReadInt64BigEndian(body[16..])));
            case MessageKind.Ping or MessageKind.Pong:
                return new GlideMessage(kind, Stamp: body.Length >= 8 ? BinaryPrimitives.ReadInt64BigEndian(body) : 0);
            case MessageKind.Paused:
                return body.Length < 1 ? null : new GlideMessage(kind, Down: body[0] != 0);
            case MessageKind.Files or MessageKind.ClipboardFiles or MessageKind.ClipboardImage:
                if (body.Length < OfferLength)
                {
                    return null;
                }

                var offerSize = BinaryPrimitives.ReadInt64BigEndian(body[16..]);
                var offerCount = BinaryPrimitives.ReadInt32BigEndian(body[24..]);
                var offerTitle = Encoding.UTF8.GetString(body[OfferLength..]);
                return offerSize < 0 || offerCount < 0 ? null : new GlideMessage(kind, Offer: new Guid(body[..16], bigEndian: true), Size: offerSize, X: offerCount,
                    Text: offerTitle.Length > MaxOfferTitle ? offerTitle[..MaxOfferTitle] : offerTitle);
            case MessageKind.FilesWanted:
                return body.Length < 16 ? null : new GlideMessage(kind, Offer: new Guid(body[..16], bigEndian: true));
            case MessageKind.Enter or MessageKind.Leave:
                if (body.Length < 5 || body[0] > (byte)ScreenEdge.Bottom)
                {
                    return null;
                }

                var fraction = BinaryPrimitives.ReadSingleBigEndian(body[1..]);
                return new GlideMessage(kind, (ScreenEdge)body[0], float.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0.5);
            case MessageKind.Move or MessageKind.Wheel:
                return body.Length < 8 ? null : new GlideMessage(kind, X: BinaryPrimitives.ReadInt32BigEndian(body), Y: BinaryPrimitives.ReadInt32BigEndian(body[4..]));
            case MessageKind.Button:
                return body.Length < 2 || body[0] > (byte)PointerButton.Forward ? null : new GlideMessage(kind, Button: (PointerButton)body[0], Down: body[1] != 0);
            case MessageKind.Key:
                return body.Length < 3 ? null : new GlideMessage(kind, Key: BinaryPrimitives.ReadUInt16BigEndian(body), Down: body[2] != 0);
            case MessageKind.Clipboard:
                var text = Encoding.UTF8.GetString(body);
                return new GlideMessage(kind, Text: text.Length > GlideProtocol.MaxClipboardLength ? text[..GlideProtocol.MaxClipboardLength] : text);
            case MessageKind.Arrangement:
                if (body.Length < 10)
                {
                    return null;
                }

                var milliseconds = BinaryPrimitives.ReadInt64BigEndian(body);
                var count = BinaryPrimitives.ReadUInt16BigEndian(body[8..]);
                if (count > GlideProtocol.MaxArrangementPlaces || body.Length < 10 + count * PlaceLength ||
                    milliseconds < 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                {
                    return null;
                }

                var list = new List<ArrangementPlace>(count);
                for (var index = 0; index < count; index++)
                {
                    var at = body.Slice(10 + index * PlaceLength, PlaceLength);
                    list.Add(new ArrangementPlace(new Guid(at[..16], bigEndian: true), BinaryPrimitives.ReadInt32BigEndian(at[16..]),
                        BinaryPrimitives.ReadInt32BigEndian(at[20..])));
                }

                return new GlideMessage(kind, ChangedOn: DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), Places: list);
            default:
                return new GlideMessage(kind);
        }
    }
}

/// <summary>
/// What a connection of its own is for (<see cref="Hello.Purpose"/>): files go from the computer that offered them to the one that wants them,
/// never over the link of mouse and keyboard (a pointer must not wait behind a big file).
/// </summary>
public static class TransferPurpose
{
    /// <summary>The caller wants an offer of the called computer: the called computer sends it.</summary>
    public const string Fetch = "fetch";

    /// <summary>The caller owns an offer the called computer asked for (<see cref="MessageKind.FilesWanted"/>): the caller sends it.</summary>
    public const string Deliver = "deliver";
}
