using System.Buffers.Binary;

namespace ThixGlide.Core.Input;

public enum SecureInputKind : byte
{
    Mouse = 1,
    Key = 2,
}

/// <summary>
/// One event for the sign-in screen, as SendInput takes it: a mouse event (<see cref="X"/>, <see cref="Y"/> = dx, dy – absolute on the virtual
/// desktop –, <see cref="Data"/> = mouseData, <see cref="Flags"/> = MOUSEEVENTF_*) or a key (<see cref="X"/> = the scan code, <see cref="Flags"/>
/// = KEYEVENTF_*).
/// </summary>
public readonly record struct SecureInputEvent(SecureInputKind Kind, int X, int Y, int Data, uint Flags);

/// <summary>
/// The pipe between ThixGlide and the sign-in service (<c>ThixGlide.SecureInput</c>): the service greets with "TGSI" and its protocol version
/// (8 bytes), then the app sends events of <see cref="FrameLength"/> bytes (kind, x, y, data, flags – little endian) and hears nothing back.
/// A frame with an unknown kind or a flag outside <see cref="AllowedMouseFlags"/> / <see cref="AllowedKeyFlags"/> is dropped by the service:
/// only what ThixGlide's own input layer types (never KEYEVENTF_UNICODE, never MOUSEEVENTF_MOVE_NOCOALESCE …).
/// </summary>
public static class SecureInputProtocol
{
    public const int Version = 1;

    public const int FrameLength = 17;

    public const int GreetingLength = 8;

    /// <summary>MOVE, the buttons (left, right, middle, X), WHEEL, HWHEEL, VIRTUALDESK, ABSOLUTE.</summary>
    public const uint AllowedMouseFlags = 0x0001 | 0x0002 | 0x0004 | 0x0008 | 0x0010 | 0x0020 | 0x0040 | 0x0080 | 0x0100 | 0x0800 | 0x1000 | 0x4000 | 0x8000;

    /// <summary>EXTENDEDKEY, KEYUP, SCANCODE (a key is its place on the keyboard, never a character).</summary>
    public const uint AllowedKeyFlags = 0x0001 | 0x0002 | 0x0008;

    private static ReadOnlySpan<byte> Magic => "TGSI"u8;

    public static byte[] Greeting()
    {
        var greeting = new byte[GreetingLength];
        Magic.CopyTo(greeting);
        BinaryPrimitives.WriteInt32LittleEndian(greeting.AsSpan(4), Version);
        return greeting;
    }

    /// <summary>The version of a greeting; null when it is none.</summary>
    public static int? ReadGreeting(ReadOnlySpan<byte> greeting) =>
        greeting.Length == GreetingLength && greeting[..4].SequenceEqual(Magic) ? BinaryPrimitives.ReadInt32LittleEndian(greeting[4..]) : null;

    public static void Write(SecureInputEvent input, Span<byte> frame)
    {
        frame[0] = (byte)input.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(frame[1..], input.X);
        BinaryPrimitives.WriteInt32LittleEndian(frame[5..], input.Y);
        BinaryPrimitives.WriteInt32LittleEndian(frame[9..], input.Data);
        BinaryPrimitives.WriteUInt32LittleEndian(frame[13..], input.Flags);
    }

    /// <summary>Reads a frame; false for anything ThixGlide never sends (an unknown kind, a flag not allowed, a scan code past 0x7F).</summary>
    public static bool TryRead(ReadOnlySpan<byte> frame, out SecureInputEvent input)
    {
        input = default;
        if (frame.Length != FrameLength)
        {
            return false;
        }

        var kind = (SecureInputKind)frame[0];
        var x = BinaryPrimitives.ReadInt32LittleEndian(frame[1..]);
        var y = BinaryPrimitives.ReadInt32LittleEndian(frame[5..]);
        var data = BinaryPrimitives.ReadInt32LittleEndian(frame[9..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(frame[13..]);
        var valid = kind switch
        {
            SecureInputKind.Mouse => (flags & ~AllowedMouseFlags) == 0,
            SecureInputKind.Key => (flags & ~AllowedKeyFlags) == 0 && (flags & 0x0008) != 0 && x is > 0 and <= 0x7F && y == 0 && data == 0,
            _ => false,
        };
        if (!valid)
        {
            return false;
        }

        input = new SecureInputEvent(kind, x, y, data, flags);
        return true;
    }
}
