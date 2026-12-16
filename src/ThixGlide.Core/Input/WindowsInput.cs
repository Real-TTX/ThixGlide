using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Core.Input;

/// <summary>
/// The input of Windows: low-level hooks for mouse and keyboard on a thread of their own (with its message loop), SendInput to type what another
/// computer sends. While capturing, the hooks swallow every event and the pointer waits in the middle of the first screen (a move is where the
/// event goes minus where the pointer stands), optionally invisible (the system cursors replaced by an empty one, restored from the user's scheme
/// afterwards). Events ThixGlide typed itself carry a mark and pass. Limits of Windows: no input into windows of administrators (UIPI) unless
/// ThixGlide runs elevated, none on the secure desktop (the lock screen once it asks for the password, sign-in, UAC prompt, Ctrl+Alt+Del) – there
/// the sign-in service types while this session is locked (<see cref="SecureInputClient"/>, <see cref="Business.SecureInputService"/>) –, nothing
/// visible in a remote desktop session (its pointer is drawn by the remote desktop client at that client's mouse – <see cref="RemoteSessionProblem"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInput : IInputPlatform
{
    /// <summary>The mark of the events ThixGlide types (dwExtraInfo): "tgld".</summary>
    private static readonly IntPtr OwnMark = 0x74676C64;

    private static readonly uint[] SystemCursors = [32512, 32513, 32514, 32515, 32516, 32640, 32641, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651];

    /// <summary>
    /// The problem of a remote desktop session (RDP): its pointer is drawn by the remote desktop client at that client's own mouse, and the client
    /// reports that mouse back – the pointer a glide moves is not to be seen there, and the reported mouse gives it back at once.
    /// </summary>
    public static string RemoteSessionProblem => T(
        "ThixGlide läuft in einer Remotedesktop-Sitzung – dort ist der Zeiger eines anderen Computers nicht zu sehen. " +
        "Bitte am Bildschirm dieses Computers anmelden und ThixGlide dort starten.",
        "ThixGlide is running in a remote desktop session – the pointer of another computer cannot be seen there. " +
        "Please sign in at the screen of this computer and start ThixGlide there.");

    /// <summary>A hook callback that takes longer is in the log: Windows passes the event on after LowLevelHooksTimeout (and removes a slow hook).</summary>
    private const long SlowHookMilliseconds = 100;

    private readonly object _gate = new();
    private readonly HashSet<ushort> _keysDown = [];
    private readonly HashSet<PointerButton> _buttonsDown = [];
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private HookProc? _mouseProc;
    private HookProc? _keyboardProc;
    private IInputSink? _sink;
    private volatile bool _capturing;
    private (int X, int Y) _parking;
    private bool _pointerHidden;
    private ScreenLayout? _screens;
    private long _screensRead;
    private bool _positionProblemLogged;
    private bool _parkingMissLogged;
    private long _slowHookLoggedAt = -60_000;
    private long _sendRefusedLoggedAt = -60_000;
    private readonly SecureInputClient _secureInput = new();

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

            if (value)
            {
                _parking = Screens.ParkingPoint;
                _parkingMissLogged = false;
                SetCursorPos(_parking.X, _parking.Y);
                _capturing = true;
                if (HidePointerWhileCapturing)
                {
                    HidePointer();
                }
            }
            else
            {
                _capturing = false;
                ShowPointer();
            }
        }
    }

    public ScreenLayout Screens
    {
        get
        {
            var now = Environment.TickCount64;
            if (_screens is { } cached && now - _screensRead < 2000)
            {
                return cached;
            }

            var screens = new List<ScreenRect>();
            MonitorEnumProc callback = (IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    var r = info.Monitor;
                    screens.Add(new ScreenRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
                }

                return true;
            };
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            GC.KeepAlive(callback);

            // the primary screen first: it holds (0, 0)
            screens.Sort((a, b) => (b.Contains(0, 0) ? 1 : 0) - (a.Contains(0, 0) ? 1 : 0));
            _screens = screens.Count > 0 ? new ScreenLayout(screens) : ScreenLayout.Default;
            _screensRead = now;
            return _screens;
        }
    }

    public (int X, int Y) PointerPosition
    {
        get
        {
            if (GetCursorPos(out var point))
            {
                return (point.X, point.Y);
            }

            if (!_positionProblemLogged)
            {
                _positionProblemLogged = true;
                Log.Warning($"GetCursorPos failed ({Marshal.GetLastWin32Error()})");
            }

            return (0, 0);
        }
    }

    public string PointerState
    {
        get
        {
            var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            var state = _pointerHidden ? "hidden by ThixGlide"
                : !GetCursorInfo(ref info) ? $"unknown ({Marshal.GetLastWin32Error()})"
                : (info.Flags & 0x02) != 0 ? "suppressed (touch or pen was used last)"
                : (info.Flags & 0x01) != 0 ? "shown"
                : "hidden";
            return GetSystemMetrics(19) == 0 ? state + ", no mouse attached" : state;
        }
    }

    public bool Start(IInputSink sink)
    {
        Stop();
        _sink = sink;
        Problem = null;
        // a crash while the pointer was hidden left the empty cursors: the scheme of the user again
        SystemParametersInfo(SpiSetCursors, 0, IntPtr.Zero, 0);

        using var started = new ManualResetEventSlim();
        _thread = new Thread(() => RunHooks(started)) { IsBackground = true, Name = "ThixGlide input hooks", Priority = ThreadPriority.Highest };
        _thread.Start();
        started.Wait(TimeSpan.FromSeconds(5));
        var hooked = Problem is null;
        if (hooked && GetSystemMetrics(SmRemoteSession) != 0)
        {
            // the hooks work, but nobody sees the pointer they move: said in the window and the tray
            Problem = RemoteSessionProblem;
            Log.Warning("Running in a remote desktop session (RDP): its pointer is drawn by the remote desktop client at that client's mouse, " +
                        "and the client reports its mouse back – a mouse that glides here is not to be seen and is given back at once");
        }

        return hooked;
    }

    public void Stop()
    {
        IsCapturing = false;
        if (_thread is { } thread)
        {
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _thread = null;
        _sink = null;
        ReleaseAll();
    }

    public bool IsKeyDown(Models.SwitchKey key) => key switch
    {
        // the state of the keyboard now (not of the message queue): VK_CONTROL, VK_MENU, VK_SHIFT – left or right
        Models.SwitchKey.Control => (GetAsyncKeyState(0x11) & 0x8000) != 0,
        Models.SwitchKey.Alt => (GetAsyncKeyState(0x12) & 0x8000) != 0,
        Models.SwitchKey.Shift => (GetAsyncKeyState(0x10) & 0x8000) != 0,
        _ => true,
    };

    public void MovePointer(int x, int y)
    {
        var virtualLeft = GetSystemMetrics(76);
        var virtualTop = GetSystemMetrics(77);
        var virtualWidth = Math.Max(2, GetSystemMetrics(78));
        var virtualHeight = Math.Max(2, GetSystemMetrics(79));
        var input = MouseInput(
            (int)Math.Round((x - virtualLeft) * 65535.0 / (virtualWidth - 1)),
            (int)Math.Round((y - virtualTop) * 65535.0 / (virtualHeight - 1)),
            0, MouseEventMove | MouseEventAbsolute | MouseEventVirtualDesk);
        Send(input);
    }

    public void Button(PointerButton button, bool down)
    {
        var (flags, data) = button switch
        {
            PointerButton.Left => (down ? 0x0002u : 0x0004u, 0),
            PointerButton.Right => (down ? 0x0008u : 0x0010u, 0),
            PointerButton.Middle => (down ? 0x0020u : 0x0040u, 0),
            PointerButton.Back => (down ? 0x0080u : 0x0100u, 1),
            _ => (down ? 0x0080u : 0x0100u, 2),
        };
        lock (_gate)
        {
            if (down)
            {
                _buttonsDown.Add(button);
            }
            else
            {
                _buttonsDown.Remove(button);
            }
        }

        Send(MouseInput(0, 0, data, flags));
    }

    public void Wheel(int dx, int dy)
    {
        if (dy != 0)
        {
            Send(MouseInput(0, 0, dy, 0x0800));
        }

        if (dx != 0)
        {
            Send(MouseInput(0, 0, dx, 0x1000));
        }
    }

    public void Key(ushort usage, bool down)
    {
        if (KeyMap.ToWindows(usage) is not { } key)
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

        var flags = KeyEventScanCode | (key.Extended ? KeyEventExtended : 0) | (down ? 0 : KeyEventUp);
        Send(new Input { Type = 1, Union = new InputUnion { Keyboard = new KeyboardInput { Scan = key.Scan, Flags = flags, ExtraInfo = OwnMark } } });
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
    }

    public void RequestPermission()
    {
    }

    public void Dispose()
    {
        Stop();
        _secureInput.Dispose();
    }

    // ---- Hooks -------------------------------------------------------------------------------------------------------

    private void RunHooks(ManualResetEventSlim started)
    {
        _threadId = GetCurrentThreadId();
        _mouseProc = OnMouse;
        _keyboardProc = OnKeyboard;
        var module = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(14, _mouseProc, module, 0);
        _keyboardHook = SetWindowsHookEx(13, _keyboardProc, module, 0);
        if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
        {
            Problem = F("Windows hat die Eingabe nicht freigegeben ({0}).", "Windows did not grant access to the input ({0}).", new Win32Exception(Marshal.GetLastWin32Error()).Message);
            Log.Warning($"Input hooks: {Problem}");
            Unhook();
            started.Set();
            return;
        }

        started.Set();
        Log.Info("Input hooks installed");
        while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        Unhook();
        Log.Info("Input hooks removed");
    }

    private void Unhook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code < 0 || _sink is not { } sink)
        {
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        var info = Marshal.PtrToStructure<MouseHookInfo>(data);
        if ((info.Flags & 0x01) != 0)
        {
            // typed by a program (ThixGlide itself, a remote control): never swallowed
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        var kind = (int)message;
        var begun = Environment.TickCount64;
        try
        {
            if (!_capturing)
            {
                if (kind == 0x0200)
                {
                    // the movement of this event: where it goes minus where the pointer is (measured: inside the hook the pointer has not moved
                    // yet, and the point is not held at the edge of the desktop – pushed past the left edge it says -4)
                    var (dx, dy) = GetCursorPos(out var now) ? (info.Point.X - now.X, info.Point.Y - now.Y) : (1, 0);
                    sink.OnLocalMove(info.Point.X, info.Point.Y, dx, dy);
                    LogIfSlow(begun, "a move here");
                }
                else if (kind is 0x0201 or 0x0202)
                {
                    sink.OnLocalButton(PointerButton.Left, kind == 0x0201);
                }

                // the move that began the capture is swallowed as well: passed on, Windows put the pointer at its point – back at the edge, away
                // from the parking point it had just been set to
                return _capturing ? 1 : CallNextHookEx(IntPtr.Zero, code, message, data);
            }

            var wheel = (short)((info.MouseData >> 16) & 0xFFFF);
            switch (kind)
            {
                case 0x0200:
                    OnCapturedMove(sink, info.Point);
                    break;
                case 0x0201 or 0x0202:
                    sink.OnCapturedButton(PointerButton.Left, kind == 0x0201);
                    break;
                case 0x0204 or 0x0205:
                    sink.OnCapturedButton(PointerButton.Right, kind == 0x0204);
                    break;
                case 0x0207 or 0x0208:
                    sink.OnCapturedButton(PointerButton.Middle, kind == 0x0207);
                    break;
                case 0x020B or 0x020C:
                    sink.OnCapturedButton(wheel == 1 ? PointerButton.Back : PointerButton.Forward, kind == 0x020B);
                    break;
                case 0x020A:
                    sink.OnCapturedWheel(0, wheel);
                    break;
                case 0x020E:
                    sink.OnCapturedWheel(wheel, 0);
                    break;
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Mouse hook: {exception.Message}");
        }

        return _capturing ? 1 : CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    /// <summary>
    /// A move while capturing: where the event goes minus where the pointer stands – the same measurement as a move here, not minus the parking
    /// point: the pointer is not always there (a move Windows passed on while the capture began put it back at the edge), and then every move was
    /// the whole distance from the parking point (970 px each time: the pointer on the other computer raced to its far edge). A pointer that does
    /// not stand at the parking point is put there again.
    /// </summary>
    private void OnCapturedMove(IInputSink sink, Point point)
    {
        var standing = GetCursorPos(out var now) ? (X: now.X, Y: now.Y) : _parking;
        var dx = point.X - standing.X;
        var dy = point.Y - standing.Y;
        if (dx != 0 || dy != 0)
        {
            sink.OnCapturedMove(dx, dy);
        }

        if (standing == _parking)
        {
            return;
        }

        SetCursorPos(_parking.X, _parking.Y);
        if (!_parkingMissLogged)
        {
            _parkingMissLogged = true;
            Log.Info($"While capturing the pointer stood at {standing.X},{standing.Y}, not at the parking point {_parking.X},{_parking.Y}: parked again");
        }
    }

    /// <summary>A hook callback that took long is in the log (at most once a minute): Windows passes the event on after LowLevelHooksTimeout.</summary>
    private void LogIfSlow(long begun, string what)
    {
        var now = Environment.TickCount64;
        var took = now - begun;
        if (took < SlowHookMilliseconds || now - _slowHookLoggedAt < 60_000)
        {
            return;
        }

        _slowHookLoggedAt = now;
        Log.Warning($"The mouse hook took {took} ms for {what}: Windows passes an event on when its hooks are too slow");
    }

    private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
    {
        if (code < 0 || !_capturing || _sink is not { } sink)
        {
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        var info = Marshal.PtrToStructure<KeyboardHookInfo>(data);
        if ((info.Flags & 0x10) != 0)
        {
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        var usage = KeyMap.FromWindows((ushort)info.ScanCode, (info.Flags & 0x01) != 0, (int)info.VirtualKey);
        var down = (info.Flags & 0x80) == 0;
        try
        {
            if (usage != 0 && !sink.OnCapturedKey(usage, down))
            {
                return CallNextHookEx(IntPtr.Zero, code, message, data);
            }
        }
        catch (Exception exception)
        {
            Log.Warning($"Keyboard hook: {exception.Message}");
        }

        return 1;
    }

    // ---- The pointer -------------------------------------------------------------------------------------------------

    private void HidePointer()
    {
        if (_pointerHidden)
        {
            return;
        }

        var and = Enumerable.Repeat((byte)0xFF, 32 * 4).ToArray();
        var xor = new byte[32 * 4];
        foreach (var id in SystemCursors)
        {
            var empty = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, and, xor);
            if (empty != IntPtr.Zero && !SetSystemCursor(empty, id))
            {
                DestroyCursor(empty);
            }
        }

        _pointerHidden = true;
    }

    private void ShowPointer()
    {
        if (!_pointerHidden)
        {
            return;
        }

        SystemParametersInfo(SpiSetCursors, 0, IntPtr.Zero, 0);
        _pointerHidden = false;
    }

    private static Input MouseInput(int dx, int dy, int data, uint flags) => new()
    {
        Type = 0,
        Union = new InputUnion { Mouse = new MouseInputData { X = dx, Y = dy, MouseData = data, Flags = flags, ExtraInfo = OwnMark } },
    };

    /// <summary>
    /// Types one event: here – or, while the secure desktop is in front (the lock screen asking for the password, sign-in, UAC), through the
    /// sign-in service, which types it there while this session is locked (<see cref="Business.SecureInputService"/>). A refusal is logged at
    /// most every 10 s (a mouse over a locked computer refused 500 times a second).
    /// </summary>
    private void Send(Input input)
    {
        if (_secureInput.IsSecureDesktopInFront && _secureInput.TrySend(ToSecure(input)))
        {
            return;
        }

        var inputs = new[] { input };
        if (SendInput(1, inputs, Marshal.SizeOf<Input>()) != 0)
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        var now = Environment.TickCount64;
        if (now - _sendRefusedLoggedAt >= 10_000)
        {
            _sendRefusedLoggedAt = now;
            Log.Warning($"SendInput refused ({error}): a window of an administrator or the secure desktop is in front");
        }
    }

    private static SecureInputEvent ToSecure(Input input) => input.Type == 1
        ? new SecureInputEvent(SecureInputKind.Key, input.Union.Keyboard.Scan, 0, 0, input.Union.Keyboard.Flags)
        : new SecureInputEvent(SecureInputKind.Mouse, input.Union.Mouse.X, input.Union.Mouse.Y, input.Union.Mouse.MouseData, input.Union.Mouse.Flags);

    /// <summary>The sign-in helper (SYSTEM, on the Winlogon desktop): types an event the service passed on. False when Windows refused it.</summary>
    internal static bool SendSecure(SecureInputEvent secure)
    {
        var input = secure.Kind == SecureInputKind.Key
            ? new Input { Type = 1, Union = new InputUnion { Keyboard = new KeyboardInput { Scan = (ushort)secure.X, Flags = secure.Flags, ExtraInfo = OwnMark } } }
            : MouseInput(secure.X, secure.Y, secure.Data, secure.Flags);
        return SendInput(1, [input], Marshal.SizeOf<Input>()) != 0;
    }

    // ---- Native ------------------------------------------------------------------------------------------------------

    private const int SmRemoteSession = 0x1000;
    private const uint WmQuit = 0x0012;
    private const uint SpiSetCursors = 0x0057;
    private const uint MouseEventMove = 0x0001;
    private const uint MouseEventAbsolute = 0x8000;
    private const uint MouseEventVirtualDesk = 0x4000;
    private const uint KeyEventExtended = 0x0001;
    private const uint KeyEventUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref Rect rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Cursor;
        public Point Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookInfo
    {
        public Point Point;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardHookInfo
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Kind;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Point;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInputData Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData
    {
        public int X;
        public int Y;
        public int MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hook, HookProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Message message);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateCursor(IntPtr instance, int hotX, int hotY, int width, int height, byte[] andPlane, byte[] xorPlane);

    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern bool SetSystemCursor(IntPtr cursor, uint id);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint parameter, IntPtr value, uint flags);
}
