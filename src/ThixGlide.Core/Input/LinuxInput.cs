using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Core.Input;

/// <summary>
/// The input of Linux in an X11 session: XInput 2 tells every movement and button of the devices, a grab takes pointer and keyboard from the other programs while the mouse is elsewhere (the pointer then
/// stands still: it is confined to a window of one pixel), XTest types what another computer sends. What ThixGlide typed itself comes from the XTEST devices and is passed over. Wayland lets no program do
/// any of this: <see cref="Problem"/> says so.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe class LinuxInput : IInputPlatform
{
    private const string X11 = "libX11.so.6", Xi = "libXi.so.6", Test = "libXtst.so.6", RandR = "libXrandr.so.2";
    private const int KeyPress = 2, KeyRelease = 3, GenericEvent = 35;
    private const int RawButtonPress = 15, RawButtonRelease = 16, RawMotion = 17;

    private readonly object _gate = new();
    private readonly HashSet<ushort> _keysDown = [];
    private readonly HashSet<PointerButton> _buttonsDown = [];
    private readonly HashSet<int> _ownDevices = [];
    private readonly Dictionary<(int Device, int Axis), (double Factor, double? Last)> _absolute = [];
    private IntPtr _typing;
    private IntPtr _display;
    private nuint _root;
    private nuint _cage;
    private nuint _blank;
    private int _xi;
    private Thread? _thread;
    private volatile bool _stopping;
    private volatile bool _capturing;
    private volatile bool _grabbed;
    private volatile IInputSink? _sink;
    private int _scrollRemainderX;
    private int _scrollRemainderY;
    private double _moveRemainderX;
    private double _moveRemainderY;

    public string? Problem { get; private set; }

    public bool HidePointerWhileCapturing { get; set; } = true;

    public bool IsCapturing
    {
        get => _capturing;
        set
        {
            lock (_gate)
            {
                if (_capturing == value || _display == IntPtr.Zero)
                {
                    return;
                }

                _capturing = value;
                if (value)
                {
                    Grab();
                }
                else
                {
                    Ungrab();
                }
            }
        }
    }

    public ScreenLayout Screens
    {
        get
        {
            var display = Typing();
            if (display == IntPtr.Zero)
            {
                return ScreenLayout.Default;
            }

            var list = XRRGetMonitors(display, XDefaultRootWindow(display), 1, out var count);
            var screens = new List<(bool IsMain, ScreenRect Place)>();
            for (var index = 0; index < count; index++)
            {
                var monitor = (byte*)list + index * 56; // XRRMonitorInfo
                screens.Add((*(int*)(monitor + 8) != 0, new ScreenRect(*(int*)(monitor + 20), *(int*)(monitor + 24), *(int*)(monitor + 28), *(int*)(monitor + 32))));
            }

            if (list != IntPtr.Zero)
            {
                XRRFreeMonitors(list);
            }

            return screens.Count == 0 ? ScreenLayout.Default : new ScreenLayout([.. screens.OrderByDescending(screen => screen.IsMain).Select(screen => screen.Place)]);
        }
    }

    public (int X, int Y) PointerPosition
    {
        get
        {
            var (x, y, _) = Pointer(Typing());
            return (x, y);
        }
    }

    public string PointerState => _grabbed && HidePointerWhileCapturing ? "hidden" : "shown";

    public bool Start(IInputSink sink)
    {
        Stop();
        Problem = null;
        if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland" || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 })
        {
            Problem = T("ThixGlide braucht unter Linux eine X11-Sitzung. Melde dich ab und wähle bei der Anmeldung zum Beispiel „Ubuntu unter Xorg“.", "On Linux, ThixGlide needs an X11 session. Sign out and choose for example “Ubuntu on Xorg” when you sign in.");
            Log.Warning("Input: a Wayland session");
            return false;
        }

        try
        {
            XInitThreads();
            _display = XOpenDisplay(IntPtr.Zero);
            var (major, minor) = (2, 2); // from 2.1 on raw events come during a grab, too
            if (_display == IntPtr.Zero || Typing() == IntPtr.Zero || XQueryExtension(_display, "XInputExtension", out _xi, out _, out _) == 0 || XIQueryVersion(_display, ref major, ref minor) != 0)
            {
                return Fail("no X server with XInput 2");
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return Fail(exception.Message);
        }

        _sink = sink;
        _root = XDefaultRootWindow(_display);
        var attributes = stackalloc byte[112]; // XSetWindowAttributes: override_redirect at 88
        new Span<byte>(attributes, 112).Clear();
        *(int*)(attributes + 88) = 1;
        _cage = XCreateWindow(_display, _root, 0, 0, 1, 1, 0, 0, 2, IntPtr.Zero, 1 << 9, attributes);
        var nothing = stackalloc byte[1];
        nothing[0] = 0;
        var color = stackalloc byte[16];
        new Span<byte>(color, 16).Clear();
        var bitmap = XCreateBitmapFromData(_display, _root, nothing, 1, 1);
        _blank = XCreatePixmapCursor(_display, bitmap, bitmap, color, color, 0, 0);
        XFreePixmap(_display, bitmap);
        XkbSetDetectableAutoRepeat(_display, 1, out _); // a held key: presses only, as on a real keyboard

        ReadDevices();
        var bits = stackalloc byte[4];
        new Span<byte>(bits, 4).Clear();
        foreach (var wanted in new[] { RawButtonPress, RawButtonRelease, RawMotion })
        {
            bits[wanted / 8] |= (byte)(1 << wanted % 8);
        }

        var mask = new EventMask { Device = 1, Length = 4, Bits = bits }; // 1: every master device
        XISelectEvents(_display, _root, &mask, 1);
        XFlush(_display);
        _stopping = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "ThixGlide X11 input" };
        _thread.Start();
        Log.Info("XInput 2 events selected");
        return true;
    }

    public void Stop()
    {
        IsCapturing = false;
        _stopping = true;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _sink = null;
        ReleaseAll();
        if (_display != IntPtr.Zero)
        {
            XCloseDisplay(_display);
            _display = IntPtr.Zero;
        }

        lock (_absolute)
        {
            _absolute.Clear();
        }
    }

    public bool IsKeyDown(Models.SwitchKey key)
    {
        var (_, _, state) = Pointer(Typing());
        return key switch
        {
            Models.SwitchKey.Control => (state & 4) != 0,
            Models.SwitchKey.Alt => (state & 8) != 0,
            Models.SwitchKey.Shift => (state & 1) != 0,
            _ => true,
        };
    }

    public void MovePointer(int x, int y) => Type(display => XTestFakeMotionEvent(display, -1, x, y, 0));

    public void Button(PointerButton button, bool down)
    {
        Remember(_buttonsDown, button, down);
        Type(display => XTestFakeButtonEvent(display, button switch { PointerButton.Left => 1, PointerButton.Middle => 2, PointerButton.Right => 3, PointerButton.Back => 8, _ => 9 }, down ? 1 : 0, 0));
    }

    public void Wheel(int dx, int dy)
    {
        // 120 = one notch = one press of button 4 (up), 5 (down), 6 (left) or 7 (right)
        Notches(ref _scrollRemainderY, dy, 4, 5);
        Notches(ref _scrollRemainderX, dx, 7, 6);

        void Notches(ref int remainder, int value, uint more, uint less)
        {
            remainder += value;
            var whole = remainder / 120;
            remainder -= whole * 120;
            for (var left = Math.Abs(whole); left > 0; left--)
            {
                Type(display =>
                {
                    XTestFakeButtonEvent(display, whole > 0 ? more : less, 1, 0);
                    XTestFakeButtonEvent(display, whole > 0 ? more : less, 0, 0);
                });
            }
        }
    }

    public void Key(ushort usage, bool down)
    {
        if (KeyMap.ToLinux(usage) is { } code)
        {
            Remember(_keysDown, usage, down);
            Type(display => XTestFakeKeyEvent(display, (uint)code + 8, down ? 1 : 0, 0));
        }
    }

    public void ReleaseAll()
    {
        ushort[] keys;
        PointerButton[] buttons;
        lock (_keysDown)
        {
            keys = [.. _keysDown];
        }

        lock (_buttonsDown)
        {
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
    }

    public void RequestPermission()
    {
    }

    public void Dispose()
    {
        Stop();
        lock (_keysDown)
        {
            if (_typing != IntPtr.Zero)
            {
                XCloseDisplay(_typing);
                _typing = IntPtr.Zero;
            }
        }
    }

    private bool Fail(string why)
    {
        Problem = T("ThixGlide erreicht Maus und Tastatur dieses Computers nicht (X11 mit XInput 2 fehlt).", "ThixGlide cannot reach the mouse and keyboard of this computer (X11 with XInput 2 is missing).");
        Log.Warning($"Input: {why}");
        return false;
    }

    private static void Remember<TItem>(HashSet<TItem> held, TItem item, bool down)
    {
        lock (held)
        {
            _ = down ? held.Add(item) : held.Remove(item);
        }
    }

    /// <summary>The connection that types and asks; the other one reads.</summary>
    private IntPtr Typing()
    {
        lock (_keysDown)
        {
            if (_typing == IntPtr.Zero)
            {
                try
                {
                    XInitThreads();
                    _typing = XOpenDisplay(IntPtr.Zero);
                }
                catch (DllNotFoundException)
                {
                    // Start tells
                }
            }

            return _typing;
        }
    }

    private void Type(Action<IntPtr> what)
    {
        if (Typing() is var display && display != IntPtr.Zero)
        {
            what(display);
            XFlush(display);
        }
    }

    private static (int X, int Y, uint State) Pointer(IntPtr display)
    {
        if (display == IntPtr.Zero)
        {
            return (0, 0, 0);
        }

        XQueryPointer(display, XDefaultRootWindow(display), out _, out _, out var x, out var y, out _, out _, out var state);
        return (x, y, state);
    }

    // ---- Taking pointer and keyboard -----------------------------------------------------------------------------------

    private void Grab()
    {
        var (x, y, _) = Pointer(_display);
        XMoveWindow(_display, _cage, x, y);
        XMapRaised(_display, _cage);
        XSync(_display, 0);
        var pointer = XGrabPointer(_display, _root, 0, 0, 1, 1, _cage, HidePointerWhileCapturing ? _blank : 0, 0);
        var keyboard = XGrabKeyboard(_display, _root, 0, 1, 1, 0);
        XFlush(_display);
        if ((pointer, keyboard) == (0, 0))
        {
            _grabbed = true;
        }
        else
        {
            // another program holds them (an open menu, a drag): the thread tries again
            XUngrabPointer(_display, 0);
            XUngrabKeyboard(_display, 0);
            XFlush(_display);
        }
    }

    private void Ungrab()
    {
        _grabbed = false;
        XUngrabKeyboard(_display, 0);
        XUngrabPointer(_display, 0);
        XUnmapWindow(_display, _cage);
        XFlush(_display);
    }

    // ---- Reading -------------------------------------------------------------------------------------------------------

    private void Run()
    {
        var data = stackalloc long[24];
        var wait = new PollItem { File = XConnectionNumber(_display), Events = 1 };
        while (!_stopping)
        {
            while (!_stopping && XPending(_display) > 0)
            {
                XNextEvent(_display, data);
                try
                {
                    Handle(data);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Log.Warning($"Input: {exception.Message}");
                }
            }

            if (_capturing && !_grabbed)
            {
                lock (_gate)
                {
                    if (_capturing && !_grabbed)
                    {
                        Grab();
                    }
                }
            }

            poll(&wait, 1, 100);
        }
    }

    private void Handle(long* data)
    {
        var type = *(int*)data;
        if (type is KeyPress or KeyRelease)
        {
            if (_capturing && KeyMap.FromLinux(*(int*)((byte*)data + 84) - 8) is var usage and not 0)
            {
                _sink?.OnCapturedKey(usage, type == KeyPress);
            }
        }
        else if (type == GenericEvent && *(int*)((byte*)data + 32) == _xi && XGetEventData(_display, data) != 0)
        {
            try
            {
                Raw(*(int*)((byte*)data + 36), (byte*)data[6]);
            }
            finally
            {
                XFreeEventData(_display, data);
            }
        }
        else if (type == 34) // MappingNotify
        {
            XRefreshKeyboardMapping(data);
        }
    }

    private void Raw(int type, byte* raw)
    {
        // XIRawEvent: sourceid at 52, detail at 56, the axes at 64 (length of the mask), 72 (mask) and 80 (values)
        var (source, detail) = (*(int*)(raw + 52), *(int*)(raw + 56));
        if (_sink is not { } sink || _ownDevices.Contains(source))
        {
            return;
        }

        if (type == RawMotion)
        {
            var (dx, dy) = Moved(source, *(int*)(raw + 64), *(byte**)(raw + 72), *(double**)(raw + 80));
            if (_capturing)
            {
                if (dx != 0 || dy != 0)
                {
                    sink.OnCapturedMove(dx, dy);
                }
            }
            else
            {
                var (x, y, _) = Pointer(_display);
                sink.OnLocalMove(x, y, dx, dy);
            }

            return;
        }

        var down = type == RawButtonPress;
        PointerButton? button = detail switch { 1 => PointerButton.Left, 2 => PointerButton.Middle, 3 => PointerButton.Right, 8 => PointerButton.Back, 9 => PointerButton.Forward, _ => null };
        if (button is { } pressed)
        {
            if (_capturing)
            {
                sink.OnCapturedButton(pressed, down);
            }
            else
            {
                sink.OnLocalButton(pressed, down);
            }
        }
        else if (_capturing && down && detail is >= 4 and <= 7)
        {
            sink.OnCapturedWheel(detail switch { 6 => -120, 7 => 120, _ => 0 }, detail switch { 4 => 120, 5 => -120, _ => 0 });
        }
    }

    /// <summary>The movement in whole pixels; what is left over waits for the next event. A tablet or a virtual machine tells places instead of ways.</summary>
    private (int X, int Y) Moved(int source, int length, byte* mask, double* values)
    {
        for (int axis = 0, index = 0; axis < length * 8 && axis < 2; axis++)
        {
            if ((mask[axis / 8] & 1 << axis % 8) == 0)
            {
                continue;
            }

            var value = values[index++];
            lock (_absolute)
            {
                if (_absolute.TryGetValue((source, axis), out var place))
                {
                    _absolute[(source, axis)] = (place.Factor, value);
                    value = place.Last is { } last ? (value - last) * place.Factor : 0;
                }
            }

            _ = axis == 0 ? _moveRemainderX += value : _moveRemainderY += value;
        }

        var moved = ((int)_moveRemainderX, (int)_moveRemainderY);
        (_moveRemainderX, _moveRemainderY) = (_moveRemainderX - moved.Item1, _moveRemainderY - moved.Item2);
        return moved;
    }

    private void ReadDevices()
    {
        _ownDevices.Clear();
        var bounds = Screens.Bounds;
        var list = XIQueryDevice(_display, 0, out var count);
        for (var index = 0; index < count; index++)
        {
            // XIDeviceInfo: the id at 0, the name at 8, the number of classes at 28, the classes at 32
            var device = (byte*)list + index * 40;
            var id = *(int*)device;
            if (Marshal.PtrToStringUTF8(*(IntPtr*)(device + 8))?.Contains("XTEST", StringComparison.Ordinal) == true)
            {
                _ownDevices.Add(id);
            }

            for (var at = 0; at < *(int*)(device + 28); at++)
            {
                // XIValuatorClassInfo: type 2, the number at 8, min at 24, max at 32, the mode at 52 (1: places)
                var part = (*(byte***)(device + 32))[at];
                if (*(int*)part == 2 && *(int*)(part + 52) == 1 && *(int*)(part + 8) is var axis and < 2 && *(double*)(part + 32) - *(double*)(part + 24) is var range and > 0)
                {
                    lock (_absolute)
                    {
                        _absolute[(id, axis)] = ((axis == 0 ? bounds.Width : bounds.Height) / range, null);
                    }
                }
            }
        }

        XIFreeDeviceInfo(list);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventMask
    {
        public int Device;
        public int Length;
        public byte* Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollItem
    {
        public int File;
        public short Events;
        public short Answer;
    }

    [DllImport("libc")] private static extern int poll(PollItem* items, nuint count, int timeout);

    [DllImport(X11)] private static extern int XInitThreads();

    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);

    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr display);

    [DllImport(X11)] private static extern nuint XDefaultRootWindow(IntPtr display);

    [DllImport(X11)] private static extern int XConnectionNumber(IntPtr display);

    [DllImport(X11)] private static extern int XPending(IntPtr display);

    [DllImport(X11)] private static extern int XNextEvent(IntPtr display, void* data);

    [DllImport(X11)] private static extern int XFlush(IntPtr display);

    [DllImport(X11)] private static extern int XSync(IntPtr display, int discard);

    [DllImport(X11)] private static extern int XRefreshKeyboardMapping(void* data);

    [DllImport(X11)] private static extern int XGetEventData(IntPtr display, void* data);

    [DllImport(X11)] private static extern void XFreeEventData(IntPtr display, void* data);

    [DllImport(X11)] private static extern int XQueryExtension(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, out int opcode, out int firstEvent, out int firstError);

    [DllImport(X11)] private static extern int XQueryPointer(IntPtr display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int x, out int y, out uint state);

    [DllImport(X11)] private static extern nuint XCreateWindow(IntPtr display, nuint parent, int x, int y, uint width, uint height, uint border, int depth, uint kind, IntPtr visual, nuint valueMask, void* attributes);

    [DllImport(X11)] private static extern int XMoveWindow(IntPtr display, nuint window, int x, int y);

    [DllImport(X11)] private static extern int XMapRaised(IntPtr display, nuint window);

    [DllImport(X11)] private static extern int XUnmapWindow(IntPtr display, nuint window);

    [DllImport(X11)] private static extern nuint XCreateBitmapFromData(IntPtr display, nuint window, byte* data, uint width, uint height);

    [DllImport(X11)] private static extern nuint XCreatePixmapCursor(IntPtr display, nuint source, nuint mask, void* foreground, void* background, uint x, uint y);

    [DllImport(X11)] private static extern int XFreePixmap(IntPtr display, nuint pixmap);

    [DllImport(X11)] private static extern int XGrabPointer(IntPtr display, nuint window, int ownerEvents, uint mask, int pointerMode, int keyboardMode, nuint confineTo, nuint cursor, nuint time);

    [DllImport(X11)] private static extern int XGrabKeyboard(IntPtr display, nuint window, int ownerEvents, int pointerMode, int keyboardMode, nuint time);

    [DllImport(X11)] private static extern int XUngrabPointer(IntPtr display, nuint time);

    [DllImport(X11)] private static extern int XUngrabKeyboard(IntPtr display, nuint time);

    [DllImport(X11)] private static extern int XkbSetDetectableAutoRepeat(IntPtr display, int isOn, out int isSupported);

    [DllImport(Xi)] private static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);

    [DllImport(Xi)] private static extern int XISelectEvents(IntPtr display, nuint window, EventMask* masks, int count);

    [DllImport(Xi)] private static extern IntPtr XIQueryDevice(IntPtr display, int device, out int count);

    [DllImport(Xi)] private static extern void XIFreeDeviceInfo(IntPtr info);

    [DllImport(RandR)] private static extern IntPtr XRRGetMonitors(IntPtr display, nuint window, int onlyActive, out int count);

    [DllImport(RandR)] private static extern void XRRFreeMonitors(IntPtr monitors);

    [DllImport(Test)] private static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, nuint delay);

    [DllImport(Test)] private static extern int XTestFakeButtonEvent(IntPtr display, uint button, int isPress, nuint delay);

    [DllImport(Test)] private static extern int XTestFakeKeyEvent(IntPtr display, uint code, int isPress, nuint delay);
}
