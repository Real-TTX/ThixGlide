using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Core.Input;

/// <summary>
/// The input of macOS: an event tap of the session (CoreGraphics) on a thread with its own run loop reads mouse and keyboard and swallows them
/// while capturing (the pointer then stands still: CGAssociateMouseAndMouseCursorPosition, the moves come as deltas); CGEventPost types what
/// another computer sends – drags while a button is held, double clicks counted, the modifiers as flags. Both need the permission
/// "Bedienungshilfen" (System Settings › Privacy &amp; Security › Accessibility); without it <see cref="Problem"/> says so and
/// <see cref="RequestPermission"/> asks. Events ThixGlide typed carry a mark in their user data and pass. Never run here (CI builds it).
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacInput : IInputPlatform
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ApplicationServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    /// <summary>The mark of the events ThixGlide posts (kCGEventSourceUserData).</summary>
    private const long OwnMark = 0x74676C64;

    // event types
    private const uint LeftMouseDown = 1, LeftMouseUp = 2, RightMouseDown = 3, RightMouseUp = 4, MouseMoved = 5, LeftMouseDragged = 6,
        RightMouseDragged = 7, KeyDown = 10, KeyUp = 11, FlagsChanged = 12, ScrollWheel = 22, OtherMouseDown = 25, OtherMouseUp = 26,
        OtherMouseDragged = 27, TapDisabledByTimeout = 0xFFFFFFFE, TapDisabledByUserInput = 0xFFFFFFFF;

    // fields
    private const int FieldClickState = 1, FieldButtonNumber = 3, FieldDeltaX = 4, FieldDeltaY = 5, FieldKeyCode = 9, FieldScrollAxis1 = 11,
        FieldScrollAxis2 = 12, FieldUserData = 42, FieldScrollPointAxis1 = 96, FieldScrollPointAxis2 = 97, FieldScrollContinuous = 88;

    // device-dependent modifier bits (left / right) and the device-independent masks
    private const ulong FlagCapsLock = 0x10000, FlagShift = 0x20000, FlagControl = 0x40000, FlagAlternate = 0x80000, FlagCommand = 0x100000;

    private static readonly (int KeyCode, ulong DeviceBit, ulong Mask)[] Modifiers =
    [
        (0x38, 0x02, FlagShift), (0x3C, 0x04, FlagShift), (0x3B, 0x01, FlagControl), (0x3E, 0x2000, FlagControl),
        (0x3A, 0x20, FlagAlternate), (0x3D, 0x40, FlagAlternate), (0x37, 0x08, FlagCommand), (0x36, 0x10, FlagCommand),
    ];

    private readonly object _gate = new();
    private readonly HashSet<ushort> _keysDown = [];
    private readonly HashSet<PointerButton> _buttonsDown = [];
    private Thread? _thread;
    private IntPtr _runLoop;
    private IntPtr _tap;
    private TapCallback? _callback;
    private IInputSink? _sink;
    private volatile bool _capturing;
    private ulong _typedFlags;
    private (PointerButton Button, long At, double X, double Y, int Count) _lastClick;
    private int _scrollRemainderX;
    private int _scrollRemainderY;
    private (int X, int Y) _placed;

    public string? Problem { get; private set; }

    public bool HidePointerWhileCapturing { get; set; } = true;

    public bool IsCapturing
    {
        get => _capturing;
        set
        {
            if (_capturing == value)
            {
                return;
            }

            _capturing = value;
            CGAssociateMouseAndMouseCursorPosition(value ? 0 : 1);
            if (HidePointerWhileCapturing)
            {
                if (value)
                {
                    CGDisplayHideCursor(CGMainDisplayID());
                }
                else
                {
                    CGDisplayShowCursor(CGMainDisplayID());
                }
            }
        }
    }

    public ScreenLayout Screens
    {
        get
        {
            var ids = new uint[16];
            if (CGGetActiveDisplayList((uint)ids.Length, ids, out var count) != 0 || count == 0)
            {
                return ScreenLayout.Default;
            }

            var main = CGMainDisplayID();
            var screens = ids.Take((int)count)
                .OrderByDescending(id => id == main)
                .Select(id => CGDisplayBounds(id))
                .Select(bounds => new ScreenRect((int)bounds.X, (int)bounds.Y, (int)bounds.Width, (int)bounds.Height))
                .ToList();
            return new ScreenLayout(screens);
        }
    }

    public (int X, int Y) PointerPosition
    {
        get
        {
            var e = CGEventCreate(IntPtr.Zero);
            if (e == IntPtr.Zero)
            {
                // the system cannot tell: where ThixGlide put the pointer last
                return _placed;
            }

            var point = CGEventGetLocation(e);
            CFRelease(e);
            return ((int)point.X, (int)point.Y);
        }
    }

    public string PointerState
    {
        get
        {
            try
            {
                return CGCursorIsVisible() != 0 ? "shown" : "hidden";
            }
            catch (EntryPointNotFoundException)
            {
                return "unknown";
            }
        }
    }

    public bool Start(IInputSink sink)
    {
        Stop();
        _sink = sink;
        if (!AXIsProcessTrusted())
        {
            Problem = T("ThixGlide braucht die Erlaubnis „Bedienungshilfen“ (Systemeinstellungen › Datenschutz & Sicherheit › Bedienungshilfen).",
                "ThixGlide needs the permission “Accessibility” (System Settings › Privacy & Security › Accessibility).");
            Log.Warning("Input: the permission Accessibility is missing");
            return false;
        }

        Problem = null;
        using var started = new ManualResetEventSlim();
        _thread = new Thread(() => RunTap(started)) { IsBackground = true, Name = "ThixGlide event tap" };
        _thread.Start();
        started.Wait(TimeSpan.FromSeconds(5));
        return Problem is null;
    }

    public void Stop()
    {
        IsCapturing = false;
        if (_runLoop != IntPtr.Zero)
        {
            CFRunLoopStop(_runLoop);
        }

        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _sink = null;
        ReleaseAll();
    }

    public bool IsKeyDown(Models.SwitchKey key)
    {
        // the modifier flags of the keyboard now (combined session state): control, option, shift
        var flags = CGEventSourceFlagsState(0);
        return key switch
        {
            Models.SwitchKey.Control => (flags & 0x40000) != 0,
            Models.SwitchKey.Alt => (flags & 0x80000) != 0,
            Models.SwitchKey.Shift => (flags & 0x20000) != 0,
            _ => true,
        };
    }

    public void MovePointer(int x, int y)
    {
        var current = PointerPosition;
        var type = MouseMoved;
        var button = 0;
        lock (_gate)
        {
            if (_buttonsDown.Contains(PointerButton.Left))
            {
                type = LeftMouseDragged;
            }
            else if (_buttonsDown.Contains(PointerButton.Right))
            {
                type = RightMouseDragged;
                button = 1;
            }
            else if (_buttonsDown.Count > 0)
            {
                type = OtherMouseDragged;
                button = 2;
            }
        }

        var e = CGEventCreateMouseEvent(IntPtr.Zero, type, new CGPoint(x, y), (uint)button);
        CGEventSetIntegerValueField(e, FieldDeltaX, x - current.X);
        CGEventSetIntegerValueField(e, FieldDeltaY, y - current.Y);
        Post(e);
        _placed = (x, y);
    }

    public void Button(PointerButton button, bool down)
    {
        var (type, cgButton) = button switch
        {
            PointerButton.Left => (down ? LeftMouseDown : LeftMouseUp, 0u),
            PointerButton.Right => (down ? RightMouseDown : RightMouseUp, 1u),
            _ => (down ? OtherMouseDown : OtherMouseUp, 2u),
        };
        var position = PointerPosition;
        int clicks;
        lock (_gate)
        {
            if (down)
            {
                _buttonsDown.Add(button);
                var now = Environment.TickCount64;
                var near = Math.Abs(_lastClick.X - position.X) <= 4 && Math.Abs(_lastClick.Y - position.Y) <= 4;
                var count = _lastClick.Button == button && now - _lastClick.At < 500 && near ? _lastClick.Count + 1 : 1;
                _lastClick = (button, now, position.X, position.Y, count);
            }
            else
            {
                _buttonsDown.Remove(button);
            }

            clicks = _lastClick.Button == button ? _lastClick.Count : 1;
        }

        var e = CGEventCreateMouseEvent(IntPtr.Zero, type, new CGPoint(position.X, position.Y), cgButton);
        CGEventSetIntegerValueField(e, FieldClickState, clicks);
        if (cgButton == 2)
        {
            CGEventSetIntegerValueField(e, FieldButtonNumber, button switch { PointerButton.Back => 3, PointerButton.Forward => 4, _ => 2 });
        }

        Post(e);
    }

    public void Wheel(int dx, int dy)
    {
        // 120 = one notch = one line
        int lines(ref int remainder, int value)
        {
            remainder += value;
            var whole = remainder / 120;
            remainder -= whole * 120;
            return whole;
        }

        var vertical = lines(ref _scrollRemainderY, dy);
        var horizontal = lines(ref _scrollRemainderX, dx);
        if (vertical == 0 && horizontal == 0)
        {
            return;
        }

        Post(CGEventCreateScrollWheelEvent2(IntPtr.Zero, 1, 2, vertical, horizontal, 0));
    }

    public void Key(ushort usage, bool down)
    {
        if (KeyMap.ToMac(usage) is not { } keyCode)
        {
            return;
        }

        lock (_gate)
        {
            if (down)
            {
                _keysDown.Add(usage);
            }
            else
            {
                _keysDown.Remove(usage);
            }
        }

        var e = CGEventCreateKeyboardEvent(IntPtr.Zero, (ushort)keyCode, down);
        var modifier = Modifiers.FirstOrDefault(entry => entry.KeyCode == keyCode);
        if (modifier.Mask != 0)
        {
            _typedFlags = down ? _typedFlags | modifier.DeviceBit | modifier.Mask : _typedFlags & ~modifier.DeviceBit;
            if (!Modifiers.Any(entry => entry.Mask == modifier.Mask && (_typedFlags & entry.DeviceBit) != 0))
            {
                _typedFlags &= ~modifier.Mask;
            }

            CGEventSetType(e, FlagsChanged);
        }
        else if (usage == KeyMap.CapsLock && down)
        {
            _typedFlags ^= FlagCapsLock;
        }

        CGEventSetFlags(e, _typedFlags);
        Post(e);
    }

    public void ReleaseAll()
    {
        ushort[] keys;
        PointerButton[] buttons;
        lock (_gate)
        {
            keys = [.. _keysDown];
            buttons = [.. _buttonsDown];
        }

        foreach (var key in keys)
        {
            Key(key, false);
        }

        foreach (var button in buttons)
        {
            Button(button, false);
        }

        _typedFlags &= FlagCapsLock;
    }

    /// <summary>Asks for "Bedienungshilfen": the dialog of the system that leads to its settings.</summary>
    public void RequestPermission()
    {
        try
        {
            var services = NativeLibrary.Load(ApplicationServices);
            var foundation = NativeLibrary.Load(CoreFoundation);
            var promptKey = Marshal.ReadIntPtr(NativeLibrary.GetExport(services, "kAXTrustedCheckOptionPrompt"));
            var yes = Marshal.ReadIntPtr(NativeLibrary.GetExport(foundation, "kCFBooleanTrue"));
            var keyCallbacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryKeyCallBacks");
            var valueCallbacks = NativeLibrary.GetExport(foundation, "kCFTypeDictionaryValueCallBacks");
            var options = CFDictionaryCreate(IntPtr.Zero, [promptKey], [yes], 1, keyCallbacks, valueCallbacks);
            AXIsProcessTrustedWithOptions(options);
            CFRelease(options);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warning($"Could not ask for Accessibility: {exception.Message}");
        }
    }

    public void Dispose() => Stop();

    // ---- The tap -----------------------------------------------------------------------------------------------------

    private void RunTap(ManualResetEventSlim started)
    {
        ulong mask = 0;
        foreach (var type in new[] { LeftMouseDown, LeftMouseUp, RightMouseDown, RightMouseUp, MouseMoved, LeftMouseDragged, RightMouseDragged,
                     KeyDown, KeyUp, FlagsChanged, ScrollWheel, OtherMouseDown, OtherMouseUp, OtherMouseDragged })
        {
            mask |= 1UL << (int)type;
        }

        _callback = OnEvent;
        _tap = CGEventTapCreate(1, 0, 0, mask, _callback, IntPtr.Zero);
        if (_tap == IntPtr.Zero)
        {
            Problem = T("macOS hat die Eingabe nicht freigegeben – bitte „Bedienungshilfen“ für ThixGlide erlauben und ThixGlide neu starten.",
                "macOS did not grant access to the input – please allow “Accessibility” for ThixGlide and restart ThixGlide.");
            Log.Warning("Input: CGEventTapCreate refused");
            started.Set();
            return;
        }

        var source = CFMachPortCreateRunLoopSource(IntPtr.Zero, _tap, 0);
        _runLoop = CFRunLoopGetCurrent();
        var foundation = NativeLibrary.Load(CoreFoundation);
        var commonModes = Marshal.ReadIntPtr(NativeLibrary.GetExport(foundation, "kCFRunLoopCommonModes"));
        CFRunLoopAddSource(_runLoop, source, commonModes);
        CGEventTapEnable(_tap, true);
        started.Set();
        Log.Info("Event tap installed");
        CFRunLoopRun();
        CGEventTapEnable(_tap, false);
        CFRelease(source);
        CFRelease(_tap);
        _tap = IntPtr.Zero;
        _runLoop = IntPtr.Zero;
        Log.Info("Event tap removed");
    }

    private IntPtr OnEvent(IntPtr proxy, uint type, IntPtr e, IntPtr userInfo)
    {
        if (type is TapDisabledByTimeout or TapDisabledByUserInput)
        {
            CGEventTapEnable(_tap, true);
            return e;
        }

        if (_sink is not { } sink || CGEventGetIntegerValueField(e, FieldUserData) == OwnMark)
        {
            return e;
        }

        try
        {
            if (!_capturing)
            {
                if (type is MouseMoved or LeftMouseDragged or RightMouseDragged or OtherMouseDragged)
                {
                    // the location is held at the edge of the desktop, the delta fields are the movement of the mouse or trackpad
                    var point = CGEventGetLocation(e);
                    var moveX = (int)CGEventGetIntegerValueField(e, FieldDeltaX);
                    var moveY = (int)CGEventGetIntegerValueField(e, FieldDeltaY);
                    sink.OnLocalMove((int)Math.Floor(point.X), (int)Math.Floor(point.Y), moveX, moveY);
                }
                else if (type is LeftMouseDown or LeftMouseUp)
                {
                    sink.OnLocalButton(PointerButton.Left, type == LeftMouseDown);
                }

                return e;
            }

            switch (type)
            {
                case MouseMoved or LeftMouseDragged or RightMouseDragged or OtherMouseDragged:
                    var dx = (int)CGEventGetIntegerValueField(e, FieldDeltaX);
                    var dy = (int)CGEventGetIntegerValueField(e, FieldDeltaY);
                    if (dx != 0 || dy != 0)
                    {
                        sink.OnCapturedMove(dx, dy);
                    }

                    break;
                case LeftMouseDown or LeftMouseUp:
                    sink.OnCapturedButton(PointerButton.Left, type == LeftMouseDown);
                    break;
                case RightMouseDown or RightMouseUp:
                    sink.OnCapturedButton(PointerButton.Right, type == RightMouseDown);
                    break;
                case OtherMouseDown or OtherMouseUp:
                    var number = CGEventGetIntegerValueField(e, FieldButtonNumber);
                    sink.OnCapturedButton(number switch { 3 => PointerButton.Back, 4 => PointerButton.Forward, _ => PointerButton.Middle }, type == OtherMouseDown);
                    break;
                case ScrollWheel:
                    var continuous = CGEventGetIntegerValueField(e, FieldScrollContinuous) != 0;
                    var vertical = continuous ? CGEventGetIntegerValueField(e, FieldScrollPointAxis1) * 12 : CGEventGetIntegerValueField(e, FieldScrollAxis1) * 120;
                    var horizontal = continuous ? CGEventGetIntegerValueField(e, FieldScrollPointAxis2) * 12 : CGEventGetIntegerValueField(e, FieldScrollAxis2) * 120;
                    sink.OnCapturedWheel((int)horizontal, (int)vertical);
                    break;
                case KeyDown or KeyUp:
                    var usage = KeyMap.FromMac((int)CGEventGetIntegerValueField(e, FieldKeyCode));
                    if (usage != 0 && !sink.OnCapturedKey(usage, type == KeyDown))
                    {
                        return e;
                    }

                    break;
                case FlagsChanged:
                    var keyCode = (int)CGEventGetIntegerValueField(e, FieldKeyCode);
                    var flags = CGEventGetFlags(e);
                    var modifierUsage = KeyMap.FromMac(keyCode);
                    if (modifierUsage == KeyMap.CapsLock)
                    {
                        sink.OnCapturedKey(modifierUsage, true);
                        sink.OnCapturedKey(modifierUsage, false);
                    }
                    else if (modifierUsage != 0)
                    {
                        var entry = Modifiers.FirstOrDefault(candidate => candidate.KeyCode == keyCode);
                        sink.OnCapturedKey(modifierUsage, entry.DeviceBit != 0 && (flags & entry.DeviceBit) != 0);
                    }

                    break;
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Event tap: {exception.Message}");
        }

        return _capturing ? IntPtr.Zero : e;
    }

    private static void Post(IntPtr e)
    {
        if (e == IntPtr.Zero)
        {
            return;
        }

        CGEventSetIntegerValueField(e, FieldUserData, OwnMark);
        CGEventPost(0, e);
        CFRelease(e);
    }

    // ---- Native ------------------------------------------------------------------------------------------------------

    private delegate IntPtr TapCallback(IntPtr proxy, uint type, IntPtr e, IntPtr userInfo);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CGPoint(double X, double Y);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CGRect(double X, double Y, double Width, double Height);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventTapCreate(uint tap, uint place, uint options, ulong mask, TapCallback callback, IntPtr userInfo);

    [DllImport(CoreGraphics)]
    private static extern void CGEventTapEnable(IntPtr tap, [MarshalAs(UnmanagedType.I1)] bool enable);

    [DllImport(CoreGraphics)]
    private static extern ulong CGEventSourceFlagsState(int stateId);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreate(IntPtr source);

    [DllImport(CoreGraphics)]
    private static extern CGPoint CGEventGetLocation(IntPtr e);

    [DllImport(CoreGraphics)]
    private static extern long CGEventGetIntegerValueField(IntPtr e, int field);

    [DllImport(CoreGraphics)]
    private static extern void CGEventSetIntegerValueField(IntPtr e, int field, long value);

    [DllImport(CoreGraphics)]
    private static extern ulong CGEventGetFlags(IntPtr e);

    [DllImport(CoreGraphics)]
    private static extern void CGEventSetFlags(IntPtr e, ulong flags);

    [DllImport(CoreGraphics)]
    private static extern void CGEventSetType(IntPtr e, uint type);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, CGPoint position, uint button);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort keyCode, [MarshalAs(UnmanagedType.I1)] bool down);

    [DllImport(CoreGraphics)]
    private static extern IntPtr CGEventCreateScrollWheelEvent2(IntPtr source, uint units, uint wheelCount, int wheel1, int wheel2, int wheel3);

    [DllImport(CoreGraphics)]
    private static extern void CGEventPost(uint tap, IntPtr e);

    [DllImport(CoreGraphics)]
    private static extern int CGAssociateMouseAndMouseCursorPosition(int connected);

    [DllImport(CoreGraphics)]
    private static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    private static extern int CGDisplayHideCursor(uint display);

    [DllImport(CoreGraphics)]
    private static extern int CGDisplayShowCursor(uint display);

    [DllImport(CoreGraphics)]
    private static extern int CGCursorIsVisible();

    [DllImport(CoreGraphics)]
    private static extern int CGGetActiveDisplayList(uint max, [Out] uint[] displays, out uint count);

    [DllImport(CoreGraphics)]
    private static extern CGRect CGDisplayBounds(uint display);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr port, long order);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFRunLoopGetCurrent();

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopAddSource(IntPtr runLoop, IntPtr source, IntPtr mode);

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopRun();

    [DllImport(CoreFoundation)]
    private static extern void CFRunLoopStop(IntPtr runLoop);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDictionaryCreate(IntPtr allocator, IntPtr[] keys, IntPtr[] values, long count, IntPtr keyCallbacks, IntPtr valueCallbacks);

    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool AXIsProcessTrusted();

    [DllImport(ApplicationServices)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool AXIsProcessTrustedWithOptions(IntPtr options);
}
