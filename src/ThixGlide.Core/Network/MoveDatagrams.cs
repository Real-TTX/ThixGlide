using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Core.Network;

/// <summary>
/// A move as a UDP datagram: the <see cref="MoveTotal"/> of a link, sealed with AES-256-GCM. A lost datagram does not matter (the next total holds
/// its movement as well) and none waits for another – on TCP every move waited behind a lost packet until it came again, and on Wi-Fi (a packet
/// in a hundred lost, round trips of 2 to 130 ms) the pointer stuck and jumped.
///
/// The bytes: "TG", version, 0 | the id of the sending computer (16) | the number of the total (8) – in the clear, authenticated – then x and y
/// (8 each) encrypted, then the tag (16). The nonce is the number (it counts up, never again under one key); the key is derived from the key of the
/// frames of that direction (<see cref="KeyOf"/>), so every connection has its own.
/// </summary>
public static class MoveDatagram
{
    public const int Length = HeaderLength + 16 + 16;

    private const int HeaderLength = 4 + 16 + 8;

    /// <summary>The key of the datagrams of one direction, from the key of its frames.</summary>
    public static byte[] KeyOf(byte[] frameKey) => HKDF.DeriveKey(HashAlgorithmName.SHA256, frameKey, 32, [], "ThixGlide move datagrams"u8.ToArray());

    public static byte[] Seal(AesGcm key, Guid sender, MoveTotal total)
    {
        var datagram = new byte[Length];
        datagram[0] = (byte)'T';
        datagram[1] = (byte)'G';
        datagram[2] = 1;
        sender.TryWriteBytes(datagram.AsSpan(4), bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(datagram.AsSpan(20), total.Number);
        Span<byte> plain = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(plain, total.X);
        BinaryPrimitives.WriteInt64BigEndian(plain[8..], total.Y);
        key.Encrypt(Nonce(total.Number), plain, datagram.AsSpan(HeaderLength, 16), datagram.AsSpan(HeaderLength + 16, 16), datagram.AsSpan(0, HeaderLength));
        return datagram;
    }

    /// <summary>The computer a datagram says it comes from (null: not a datagram of ThixGlide) – its key then tells whether that is true.</summary>
    public static Guid? SenderOf(ReadOnlySpan<byte> datagram) =>
        datagram.Length == Length && datagram[0] == 'T' && datagram[1] == 'G' && datagram[2] == 1 ? new Guid(datagram.Slice(4, 16), bigEndian: true) : null;

    /// <summary>The total of a datagram (null: changed, or sealed with another key).</summary>
    public static MoveTotal? Open(AesGcm key, ReadOnlySpan<byte> datagram)
    {
        if (SenderOf(datagram) is null)
        {
            return null;
        }

        var number = BinaryPrimitives.ReadInt64BigEndian(datagram[20..]);
        if (number <= 0)
        {
            return null;
        }

        Span<byte> plain = stackalloc byte[16];
        try
        {
            key.Decrypt(Nonce(number), datagram.Slice(HeaderLength, 16), datagram.Slice(HeaderLength + 16, 16), plain, datagram[..HeaderLength]);
        }
        catch (CryptographicException)
        {
            return null;
        }

        return new MoveTotal(number, BinaryPrimitives.ReadInt64BigEndian(plain), BinaryPrimitives.ReadInt64BigEndian(plain[8..]));
    }

    private static byte[] Nonce(long number)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), number);
        return nonce;
    }
}

/// <summary>
/// The UDP socket of the engine on the port of its connections (the same number as TCP): it sends the <see cref="MoveDatagram"/>s of every link
/// and hands those that arrive to <see cref="Received"/>. Sending never waits (a full buffer drops the datagram – the next total makes up for it).
/// </summary>
public sealed class DatagramSocket : IDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _stop = new();

    public DatagramSocket(int port, Guid computerId)
    {
        ComputerId = computerId;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // SIO_UDP_CONNRESET off: an ICMP "port unreachable" of a computer that went away would end the next receive with an error
                _socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
            }

            _socket.Bind(new IPEndPoint(IPAddress.Any, port));
            _socket.Blocking = false;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }

        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
    }

    /// <summary>This computer (the sender of what goes out).</summary>
    public Guid ComputerId { get; }

    public int Port { get; }

    /// <summary>A datagram arrived (the receive thread, one at a time).</summary>
    public event Action<byte[], IPEndPoint>? Received;

    public void Start() => _ = Task.Run(ReceiveAsync);

    /// <summary>Sends a datagram; false: it did not go out (the network, a full buffer).</summary>
    public bool Send(byte[] datagram, IPEndPoint target)
    {
        try
        {
            return _socket.SendTo(datagram, SocketFlags.None, target) == datagram.Length;
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _socket.Dispose();
    }

    private async Task ReceiveAsync()
    {
        var buffer = new byte[2048];
        var anywhere = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, anywhere, _stop.Token);
                if (result.ReceivedBytes == MoveDatagram.Length && result.RemoteEndPoint is IPEndPoint from)
                {
                    Received?.Invoke(buffer[..result.ReceivedBytes], from);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
            }
            catch (SocketException exception)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                Log.Warning($"Datagrams: {exception.SocketErrorCode}");
                await Task.Delay(500, CancellationToken.None);
            }
            catch (Exception exception)
            {
                Log.Warning($"A datagram failed: {exception.Message}");
            }
        }
    }
}
