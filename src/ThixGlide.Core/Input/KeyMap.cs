namespace ThixGlide.Core.Input;

/// <summary>A key as it travels between computers: its USB HID usage (page 7), the same on Windows and macOS.</summary>
/// <param name="Usage">The HID usage, e.g. 0x04 = A.</param>
/// <param name="WindowsScan">The scan code of set 1 on Windows (0: none).</param>
/// <param name="WindowsExtended">The scan code has the prefix E0.</param>
/// <param name="MacKey">The virtual key code of macOS (-1: none).</param>
/// <param name="Name">A name for logs and tests.</param>
public sealed record KeyEntry(ushort Usage, ushort WindowsScan, bool WindowsExtended, int MacKey, string Name);

/// <summary>
/// The keys of both systems on one neutral code (USB HID usages): a key read on Windows (scan code) is typed on a Mac (virtual key code) and the
/// other way round – the place on the keyboard travels, not the letter, so the layout of the computer that types decides (like a real keyboard
/// plugged into it). Pure tables, tested.
/// </summary>
public static class KeyMap
{
    public const ushort LeftControl = 0xE0;
    public const ushort LeftShift = 0xE1;
    public const ushort LeftAlt = 0xE2;
    public const ushort LeftGui = 0xE3;
    public const ushort RightControl = 0xE4;
    public const ushort RightShift = 0xE5;
    public const ushort RightAlt = 0xE6;
    public const ushort RightGui = 0xE7;
    public const ushort Escape = 0x29;
    public const ushort CapsLock = 0x39;
    public const ushort ScrollLock = 0x47;
    public const ushort Pause = 0x48;
    public const ushort NumLock = 0x53;

    /// <summary>Every key both systems know (and those only one of them has).</summary>
    public static readonly IReadOnlyList<KeyEntry> Entries =
    [
        new(0x04, 0x1E, false, 0x00, "A"), new(0x05, 0x30, false, 0x0B, "B"), new(0x06, 0x2E, false, 0x08, "C"), new(0x07, 0x20, false, 0x02, "D"),
        new(0x08, 0x12, false, 0x0E, "E"), new(0x09, 0x21, false, 0x03, "F"), new(0x0A, 0x22, false, 0x05, "G"), new(0x0B, 0x23, false, 0x04, "H"),
        new(0x0C, 0x17, false, 0x22, "I"), new(0x0D, 0x24, false, 0x26, "J"), new(0x0E, 0x25, false, 0x28, "K"), new(0x0F, 0x26, false, 0x25, "L"),
        new(0x10, 0x32, false, 0x2E, "M"), new(0x11, 0x31, false, 0x2D, "N"), new(0x12, 0x18, false, 0x1F, "O"), new(0x13, 0x19, false, 0x23, "P"),
        new(0x14, 0x10, false, 0x0C, "Q"), new(0x15, 0x13, false, 0x0F, "R"), new(0x16, 0x1F, false, 0x01, "S"), new(0x17, 0x14, false, 0x11, "T"),
        new(0x18, 0x16, false, 0x20, "U"), new(0x19, 0x2F, false, 0x09, "V"), new(0x1A, 0x11, false, 0x0D, "W"), new(0x1B, 0x2D, false, 0x07, "X"),
        new(0x1C, 0x15, false, 0x10, "Y"), new(0x1D, 0x2C, false, 0x06, "Z"),
        new(0x1E, 0x02, false, 0x12, "1"), new(0x1F, 0x03, false, 0x13, "2"), new(0x20, 0x04, false, 0x14, "3"), new(0x21, 0x05, false, 0x15, "4"),
        new(0x22, 0x06, false, 0x17, "5"), new(0x23, 0x07, false, 0x16, "6"), new(0x24, 0x08, false, 0x1A, "7"), new(0x25, 0x09, false, 0x1C, "8"),
        new(0x26, 0x0A, false, 0x19, "9"), new(0x27, 0x0B, false, 0x1D, "0"),
        new(0x28, 0x1C, false, 0x24, "Enter"), new(Escape, 0x01, false, 0x35, "Escape"), new(0x2A, 0x0E, false, 0x33, "Backspace"),
        new(0x2B, 0x0F, false, 0x30, "Tab"), new(0x2C, 0x39, false, 0x31, "Space"), new(0x2D, 0x0C, false, 0x1B, "Minus"), new(0x2E, 0x0D, false, 0x18, "Equal"),
        new(0x2F, 0x1A, false, 0x21, "LeftBracket"), new(0x30, 0x1B, false, 0x1E, "RightBracket"), new(0x31, 0x2B, false, 0x2A, "Backslash"),
        new(0x33, 0x27, false, 0x29, "Semicolon"), new(0x34, 0x28, false, 0x27, "Quote"), new(0x35, 0x29, false, 0x32, "Grave"),
        new(0x36, 0x33, false, 0x2B, "Comma"), new(0x37, 0x34, false, 0x2F, "Period"), new(0x38, 0x35, false, 0x2C, "Slash"),
        new(CapsLock, 0x3A, false, 0x39, "CapsLock"),
        new(0x3A, 0x3B, false, 0x7A, "F1"), new(0x3B, 0x3C, false, 0x78, "F2"), new(0x3C, 0x3D, false, 0x63, "F3"), new(0x3D, 0x3E, false, 0x76, "F4"),
        new(0x3E, 0x3F, false, 0x60, "F5"), new(0x3F, 0x40, false, 0x61, "F6"), new(0x40, 0x41, false, 0x62, "F7"), new(0x41, 0x42, false, 0x64, "F8"),
        new(0x42, 0x43, false, 0x65, "F9"), new(0x43, 0x44, false, 0x6D, "F10"), new(0x44, 0x57, false, 0x67, "F11"), new(0x45, 0x58, false, 0x6F, "F12"),
        new(0x46, 0x37, true, -1, "PrintScreen"), new(ScrollLock, 0x46, false, -1, "ScrollLock"), new(Pause, 0x45, false, -1, "Pause"),
        new(0x49, 0x52, true, 0x72, "Insert"), new(0x4A, 0x47, true, 0x73, "Home"), new(0x4B, 0x49, true, 0x74, "PageUp"),
        new(0x4C, 0x53, true, 0x75, "Delete"), new(0x4D, 0x4F, true, 0x77, "End"), new(0x4E, 0x51, true, 0x79, "PageDown"),
        new(0x4F, 0x4D, true, 0x7C, "Right"), new(0x50, 0x4B, true, 0x7B, "Left"), new(0x51, 0x50, true, 0x7D, "Down"), new(0x52, 0x48, true, 0x7E, "Up"),
        new(NumLock, 0x45, true, 0x47, "NumLock"), new(0x54, 0x35, true, 0x4B, "KeypadDivide"), new(0x55, 0x37, false, 0x43, "KeypadMultiply"),
        new(0x56, 0x4A, false, 0x4E, "KeypadMinus"), new(0x57, 0x4E, false, 0x45, "KeypadPlus"), new(0x58, 0x1C, true, 0x4C, "KeypadEnter"),
        new(0x59, 0x4F, false, 0x53, "Keypad1"), new(0x5A, 0x50, false, 0x54, "Keypad2"), new(0x5B, 0x51, false, 0x55, "Keypad3"),
        new(0x5C, 0x4B, false, 0x56, "Keypad4"), new(0x5D, 0x4C, false, 0x57, "Keypad5"), new(0x5E, 0x4D, false, 0x58, "Keypad6"),
        new(0x5F, 0x47, false, 0x59, "Keypad7"), new(0x60, 0x48, false, 0x5B, "Keypad8"), new(0x61, 0x49, false, 0x5C, "Keypad9"),
        new(0x62, 0x52, false, 0x52, "Keypad0"), new(0x63, 0x53, false, 0x41, "KeypadDecimal"),
        new(0x64, 0x56, false, 0x0A, "IntlBackslash"), new(0x65, 0x5D, true, 0x6E, "Application"), new(0x67, 0x59, false, 0x51, "KeypadEqual"),
        new(0x68, 0x64, false, 0x69, "F13"), new(0x69, 0x65, false, 0x6B, "F14"), new(0x6A, 0x66, false, 0x71, "F15"), new(0x6B, 0x67, false, 0x6A, "F16"),
        new(0x6C, 0x68, false, 0x40, "F17"), new(0x6D, 0x69, false, 0x4F, "F18"), new(0x6E, 0x6A, false, 0x50, "F19"), new(0x6F, 0x6B, false, 0x5A, "F20"),
        new(0x70, 0x6C, false, -1, "F21"), new(0x71, 0x6D, false, -1, "F22"), new(0x72, 0x6E, false, -1, "F23"), new(0x73, 0x76, false, -1, "F24"),
        new(0x7F, 0x20, true, 0x4A, "Mute"), new(0x80, 0x30, true, 0x48, "VolumeUp"), new(0x81, 0x2E, true, 0x49, "VolumeDown"),
        new(0x85, 0x7E, false, 0x5F, "KeypadComma"), new(0x87, 0x73, false, 0x5E, "IntlRo"), new(0x88, 0x70, false, 0x68, "KanaMode"),
        new(0x89, 0x7D, false, 0x5D, "IntlYen"), new(0x8A, 0x79, false, -1, "Convert"), new(0x8B, 0x7B, false, 0x66, "NonConvert"),
        new(LeftControl, 0x1D, false, 0x3B, "LeftControl"), new(LeftShift, 0x2A, false, 0x38, "LeftShift"), new(LeftAlt, 0x38, false, 0x3A, "LeftAlt"),
        new(LeftGui, 0x5B, true, 0x37, "LeftGui"), new(RightControl, 0x1D, true, 0x3E, "RightControl"), new(RightShift, 0x36, false, 0x3C, "RightShift"),
        new(RightAlt, 0x38, true, 0x3D, "RightAlt"), new(RightGui, 0x5C, true, 0x36, "RightGui"),
    ];

    private static readonly Dictionary<ushort, KeyEntry> ByUsage = Entries.ToDictionary(entry => entry.Usage);

    private static readonly Dictionary<(ushort Scan, bool Extended), KeyEntry> ByWindowsScan = Entries
        .Where(entry => entry.WindowsScan != 0)
        .GroupBy(entry => (entry.WindowsScan, entry.WindowsExtended))
        .ToDictionary(group => group.Key, group => group.First());

    private static readonly Dictionary<int, KeyEntry> ByMacKey = Entries.Where(entry => entry.MacKey >= 0).ToDictionary(entry => entry.MacKey);

    public static KeyEntry? Find(ushort usage) => ByUsage.GetValueOrDefault(usage);

    /// <summary>
    /// The usage of a key read on Windows. A few keys share their scan code and differ only by their virtual key (Pause and NumLock both send
    /// 0x45 through the low-level hook): <paramref name="virtualKey"/> decides those.
    /// </summary>
    public static ushort FromWindows(ushort scanCode, bool extended, int virtualKey)
    {
        switch (virtualKey)
        {
            case 0x13:
                return Pause;
            case 0x90:
                return NumLock;
            case 0x2C:
                return 0x46; // print screen comes with and without E0
        }

        if (ByWindowsScan.TryGetValue((scanCode, extended), out var entry))
        {
            return entry.Usage;
        }

        return ByWindowsScan.TryGetValue((scanCode, !extended), out var other) ? other.Usage : (ushort)0;
    }

    /// <summary>The scan code to type a usage on Windows (null: Windows has no such key).</summary>
    public static (ushort Scan, bool Extended)? ToWindows(ushort usage) =>
        ByUsage.TryGetValue(usage, out var entry) && entry.WindowsScan != 0 ? (entry.WindowsScan, entry.WindowsExtended) : null;

    /// <summary>The usage of a key read on macOS (0: unknown).</summary>
    public static ushort FromMac(int keyCode) => ByMacKey.TryGetValue(keyCode, out var entry) ? entry.Usage : (ushort)0;

    /// <summary>The virtual key code to type a usage on macOS (null: the Mac has no such key).</summary>
    public static int? ToMac(ushort usage) => ByUsage.TryGetValue(usage, out var entry) && entry.MacKey >= 0 ? entry.MacKey : null;

    /// <summary>The keys whose number in the kernel (evdev) differs from the scan code of set 1.</summary>
    private static readonly Dictionary<int, ushort> LinuxOnly = new()
    {
        [69] = NumLock, [89] = 0x87, [92] = 0x8A, [93] = 0x88, [94] = 0x8B, [96] = 0x58, [97] = RightControl, [98] = 0x54, [99] = 0x46, [100] = RightAlt, [102] = 0x4A, [103] = 0x52, [104] = 0x4B, [105] = 0x50,
        [106] = 0x4F, [107] = 0x4D, [108] = 0x51, [109] = 0x4E, [110] = 0x49, [111] = 0x4C, [113] = 0x7F, [114] = 0x81, [115] = 0x80, [117] = 0x67, [119] = Pause, [121] = 0x85, [124] = 0x89, [125] = LeftGui,
        [126] = RightGui, [127] = 0x65, [183] = 0x68, [184] = 0x69, [185] = 0x6A, [186] = 0x6B, [187] = 0x6C, [188] = 0x6D, [189] = 0x6E, [190] = 0x6F, [191] = 0x70, [192] = 0x71, [193] = 0x72, [194] = 0x73,
    };

    private static readonly Dictionary<ushort, int> ToLinuxCode = Entries.Where(entry => entry is { WindowsExtended: false, WindowsScan: > 0 and <= 88 } && entry.Usage != Pause).Select(entry => (entry.Usage, Code: (int)entry.WindowsScan))
        .Concat(LinuxOnly.Select(entry => (Usage: entry.Value, Code: entry.Key))).ToDictionary(entry => entry.Usage, entry => entry.Code);

    private static readonly Dictionary<int, ushort> FromLinuxCode = ToLinuxCode.ToDictionary(entry => entry.Value, entry => entry.Key);

    /// <summary>The usage of a key read on Linux (its number in the kernel; X11 counts 8 more); 0: unknown.</summary>
    public static ushort FromLinux(int code) => FromLinuxCode.GetValueOrDefault(code);

    /// <summary>The number of the key in the kernel to type a usage on Linux (null: there is no such key).</summary>
    public static int? ToLinux(ushort usage) => ToLinuxCode.TryGetValue(usage, out var code) ? code : null;

    public static bool IsModifier(ushort usage) => usage is >= LeftControl and <= RightGui;

    /// <summary>Ctrl becomes Cmd (Windows key) and the other way round – for a computer where the person wants the shortcuts of their keyboard.</summary>
    public static ushort SwapControlAndCommand(ushort usage) => usage switch
    {
        LeftControl => LeftGui,
        LeftGui => LeftControl,
        RightControl => RightGui,
        RightGui => RightControl,
        _ => usage,
    };
}
