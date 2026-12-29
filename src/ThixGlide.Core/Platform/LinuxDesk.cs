// LinuxDesk 1 – a copy from MatLauncher tools/linux/LinuxDesk.cs (docs/LINUX.md); the same in every app, only the namespace differs
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace ThixGlide.Core.Platform;

/// <summary>What the clipboard of Linux held. <paramref name="IsSecret"/>: a password manager marked it.</summary>
internal sealed record LinuxClip(string? Text, byte[]? Png, bool IsSecret);

/// <summary>
/// What an app that waits in the background needs of the desktop, through X11: a shortcut that works everywhere, the clipboard with a counter of its changes, and the window in front with a Ctrl+V for
/// it. Everything happens on one thread with a connection of its own. In a Wayland session X11 programs reach only each other: there the shortcut is not offered (<see cref="CanGrab"/>), the clipboard
/// still works as far as the desktop passes it on.
/// </summary>
internal static unsafe class LinuxDesk
{
    private const string X11 = "libX11.so.6", Fixes = "libXfixes.so.3", Test = "libXtst.so.6", C = "libc";
    private const int KeyPress = 2, SelectionClear = 29, SelectionRequest = 30, SelectionNotify = 31, PropertyNotify = 28, ClientMessage = 33;
    private const uint Shift = 1, CapsLock = 2, Control = 4, Alt = 8, NumLock = 16, Super = 64;

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<Action> Work = new();
    private static readonly delegate* unmanaged<IntPtr, IntPtr, int> Handler = &OnError;
    private static delegate* unmanaged<IntPtr, IntPtr, int> _handlerBefore;
    private static Thread? _thread;
    private static IntPtr _display;
    private static nuint _window, _root;
    private static int _wake = -1, _fixesEvent;
    private static volatile int _lastError;
    private static long _changes;
    private static (byte[]? Text, byte[]? Png, string[]? Files) _own;
    private static bool _isOwner;
    private static (int Code, uint Modifiers, Action Pressed)? _shortcut;
    private static volatile bool _isSuspended;
    private static nuint _remembered;

    /// <summary>Whether an X server (or the one of Wayland, Xwayland) answers.</summary>
    public static bool IsThere => Start();

    public static bool IsWayland => Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland" || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 };

    /// <summary>A shortcut and a Ctrl+V reach every program.</summary>
    public static bool CanGrab => !IsWayland && IsThere;

    // ---------------------------------------------------------------- the shortcut

    /// <summary>Takes a shortcut from every program. <paramref name="key"/>: "V", "7", "F5", "Space", "Insert". False: another program has it, or the desktop does not allow it.</summary>
    public static bool Register(string key, bool control, bool alt, bool shift, bool meta, Action pressed) => CanGrab && Ask(() =>
    {
        Release();
        var code = XKeysymToKeycode(_display, XStringToKeysym(key.Length == 1 || key == "Space" ? key.ToLowerInvariant() : key));
        if (code == 0)
        {
            return false;
        }

        var modifiers = (control ? Control : 0) | (alt ? Alt : 0) | (shift ? Shift : 0) | (meta ? Super : 0);
        _lastError = 0;
        foreach (var locks in new[] { 0u, CapsLock, NumLock, CapsLock | NumLock })
        {
            XGrabKey(_display, code, modifiers | locks, _root, 0, 1, 1);
        }

        XSync(_display, 0);
        _shortcut = (code, modifiers, pressed);
        if (_lastError == 0)
        {
            return true;
        }

        Release();
        return false;
    });

    public static void Unregister()
    {
        if (_thread is not null)
        {
            Ask(() =>
            {
                Release();
                return true;
            });
        }
    }

    /// <summary>While a new shortcut is recorded the present one does nothing.</summary>
    public static void Suspend(bool isSuspended) => _isSuspended = isSuspended;

    // ---------------------------------------------------------------- the clipboard

    /// <summary>A number that changes with the clipboard; 0 without an X server.</summary>
    public static long Changes => IsThere ? Interlocked.Read(ref _changes) : 0;

    /// <summary>The same number with every change up to this moment counted, also one that this program just made through Avalonia: it asks the X server.</summary>
    public static long ChangesNow => !IsThere ? 0 : Ask(() =>
    {
        CatchUp();
        return Interlocked.Read(ref _changes);
    });

    public static LinuxClip Read(bool withPicture) => !IsThere ? new LinuxClip(null, null, false) : Ask(() =>
    {
        if (_isOwner)
        {
            return new LinuxClip(_own.Text is { } text ? Encoding.UTF8.GetString(text) : null, _own.Png, false);
        }

        if (Convert("TARGETS") is not { } offered)
        {
            return new LinuxClip(null, null, false);
        }

        var targets = MemoryMarshal.Cast<byte, nuint>(offered).ToArray().ToHashSet();
        bool Has(string target) => targets.Contains(Atom(target));
        var isSecret = Has("x-kde-passwordManagerHint") && Convert("x-kde-passwordManagerHint") is { } hint && Encoding.UTF8.GetString(hint) == "secret";
        var kind = Has("UTF8_STRING") ? "UTF8_STRING" : Has("text/plain;charset=utf-8") ? "text/plain;charset=utf-8" : null;
        return new LinuxClip(!isSecret && kind is not null && Convert(kind) is { } found ? Encoding.UTF8.GetString(found).TrimEnd('\0') : null,
            !isSecret && withPicture && Has("image/png") ? Convert("image/png") : null, isSecret);
    }) ?? new LinuxClip(null, null, false);

    /// <summary>Puts a text or a picture (PNG) on the clipboard; it is there as long as the app runs, or the clipboard manager of the desktop keeps it.</summary>
    public static void Write(string? text, byte[]? png) => Offer((text is null ? null : Encoding.UTF8.GetBytes(text), png, null));

    /// <summary>Puts files and folders on the clipboard, for a file manager to paste. (Avalonia 11.3 offers files too, but its list arrives empty: it reads the text before the writer has written it.)</summary>
    public static bool WriteFiles(IEnumerable<string> paths) => Offer((null, null, [.. paths.Select(path => "file://" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)))]));

    private static bool Offer((byte[]? Text, byte[]? Png, string[]? Files) what) => IsThere && Ask(() =>
    {
        _own = what;
        XSetSelectionOwner(_display, Atom("CLIPBOARD"), _window, 0);
        _isOwner = XGetSelectionOwner(_display, Atom("CLIPBOARD")) == _window;
        CatchUp(); // its own change is counted before anybody asks
        return _isOwner;
    });

    // ---------------------------------------------------------------- the window in front

    public static void RememberFront()
    {
        if (CanGrab)
        {
            Ask(() =>
            {
                _remembered = Front();
                return true;
            });
        }
    }

    /// <summary>Brings the remembered window back.</summary>
    public static bool ReturnToFront() => CanGrab && Ask(() =>
    {
        if (_remembered == 0)
        {
            return false;
        }

        Tell(_remembered, "_NET_ACTIVE_WINDOW", 2, 0); // 2: a pager asks, not the window itself: nobody holds that back
        for (var turn = 0; turn < 25 && Front() != _remembered; turn++)
        {
            Thread.Sleep(20);
        }

        return Front() == _remembered;
    });

    /// <summary>Brings the remembered window back and presses Ctrl+V in it.</summary>
    public static Task PasteAsync() => Task.Run(() =>
    {
        if (ReturnToFront())
        {
            Thread.Sleep(60);
            Ask(() =>
            {
                var (control, key) = (XKeysymToKeycode(_display, XStringToKeysym("Control_L")), XKeysymToKeycode(_display, XStringToKeysym("v")));
                XTestFakeKeyEvent(_display, control, 1, 0);
                XTestFakeKeyEvent(_display, key, 1, 0);
                XTestFakeKeyEvent(_display, key, 0, 0);
                XTestFakeKeyEvent(_display, control, 0, 0);
                XFlush(_display);
                return true;
            });
        }
    });

    // ---------------------------------------------------------------- the windows of programs

    /// <summary>The programs with a window, by process; in a Wayland session only those that use X11.</summary>
    public static IReadOnlyList<(int Process, string Title)> Windows() => !IsThere ? [] : Ask(() =>
        Clients().Select(window => (Process: (int)Number(window, "_NET_WM_PID"), Title: Title(window))).Where(window => window is { Process: > 0, Title.Length: > 0 }).ToList()) ?? [];

    /// <summary>Asks the windows of a program to close; false when it has none.</summary>
    public static bool Close(int process) => IsThere && Ask(() =>
    {
        var windows = Clients().Where(window => Number(window, "_NET_WM_PID") == process).ToList();
        foreach (var window in windows)
        {
            Tell(window, "_NET_CLOSE_WINDOW", 0, 2);
        }

        return windows.Count > 0;
    });

    private static nuint[] Clients() => Property(_root, "_NET_CLIENT_LIST") is { } list ? MemoryMarshal.Cast<byte, nuint>(list).ToArray() : [];

    private static long Number(nuint window, string name) => Property(window, name) is { Length: >= 8 } value ? BitConverter.ToInt64(value) : 0;

    private static string Title(nuint window) => Encoding.UTF8.GetString(Property(window, "_NET_WM_NAME") ?? []).TrimEnd('\0');

    private static byte[]? Property(nuint window, string name)
    {
        if (XGetWindowProperty(_display, window, Atom(name), 0, 65536, 0, 0, out _, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero)
        {
            return null;
        }

        var content = new ReadOnlySpan<byte>((void*)data, checked((int)count * (format == 32 ? sizeof(nuint) : format / 8))).ToArray();
        XFree(data);
        return content;
    }

    /// <summary>A message to the window manager about a window.</summary>
    private static void Tell(nuint window, string what, long first, long second)
    {
        var message = stackalloc long[24];
        new Span<long>(message, 24).Clear();
        *(int*)message = ClientMessage;
        message[4] = (long)window;
        message[5] = (long)Atom(what);
        *(int*)(message + 6) = 32;
        (message[7], message[8]) = (first, second);
        XSendEvent(_display, _root, 0, 0x180000, message);
        XSync(_display, 0);
    }

    // ---------------------------------------------------------------- the thread

    private static bool Start()
    {
        lock (Gate)
        {
            if (_thread is not null)
            {
                return _display != IntPtr.Zero;
            }

            using var isReady = new ManualResetEventSlim();
            _thread = new Thread(() => Run(isReady)) { IsBackground = true, Name = "X11" };
            _thread.Start();
            isReady.Wait();
            return _display != IntPtr.Zero;
        }
    }

    private static T? Ask<T>(Func<T> question)
    {
        if (Thread.CurrentThread == _thread)
        {
            return question();
        }

        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Enqueue(() =>
        {
            try
            {
                answer.SetResult(question());
            }
            catch (Exception exception)
            {
                answer.SetException(exception);
            }
        });
        var one = 1L;
        write(_wake, &one, 8);
        return answer.Task.Wait(TimeSpan.FromSeconds(5)) ? answer.Task.Result : default;
    }

    private static void Run(ManualResetEventSlim isReady)
    {
        try
        {
            XInitThreads();
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                return;
            }

            _handlerBefore = XSetErrorHandler(Handler); // the one of Xlib would end the program
            _root = XDefaultRootWindow(display);
            _window = XCreateSimpleWindow(display, _root, -10, -10, 1, 1, 0, 0, 0);
            XSelectInput(display, _window, 0x400000); // property changes: a large clipboard comes in parts
            _wake = eventfd(0, 0x80000);
            _display = display;
            if (XFixesQueryExtension(display, out _fixesEvent, out _) != 0)
            {
                XFixesSelectSelectionInput(display, _root, Atom("CLIPBOARD"), 1);
            }

            _changes = 1;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            _display = IntPtr.Zero;
            return; // no X11 on this computer, or not all of it
        }
        finally
        {
            isReady.Set();
        }

        var data = stackalloc long[24];
        var waits = stackalloc PollItem[2];
        waits[0] = new PollItem { File = XConnectionNumber(_display), Events = 1 };
        waits[1] = new PollItem { File = _wake, Events = 1 };
        while (true)
        {
            while (Work.TryDequeue(out var work))
            {
                work();
            }

            while (XPending(_display) > 0)
            {
                XNextEvent(_display, data);
                Handle(data);
            }

            if (Work.IsEmpty)
            {
                poll(waits, 2, -1);
                if (waits[1].Answer != 0)
                {
                    long read;
                    LinuxDesk.read(_wake, &read, 8);
                }
            }
        }
    }

    /// <summary>Handles everything the X server has sent up to now.</summary>
    private static void CatchUp()
    {
        var data = stackalloc long[24];
        XSync(_display, 0);
        while (XPending(_display) > 0)
        {
            XNextEvent(_display, data);
            Handle(data);
        }
    }

    private static void Handle(long* data)
    {
        var type = *(int*)data;
        if (type == KeyPress && _shortcut is { } shortcut && !_isSuspended && *(uint*)((byte*)data + 84) == shortcut.Code && (*(uint*)((byte*)data + 80) & (Shift | Control | Alt | Super)) == shortcut.Modifiers)
        {
            shortcut.Pressed();
        }
        else if (type == _fixesEvent && _fixesEvent != 0)
        {
            Interlocked.Increment(ref _changes);
        }
        else if (type == SelectionClear && XGetSelectionOwner(_display, Atom("CLIPBOARD")) != _window) // else a late message: the clipboard is this program's again
        {
            (_isOwner, _own) = (false, default);
        }
        else if (type == SelectionRequest)
        {
            Serve(data);
        }
    }

    /// <summary>Another program wants what this one put on the clipboard.</summary>
    private static void Serve(long* request)
    {
        var (requestor, selection, target, property, time) = ((nuint)request[5], request[6], (nuint)request[7], (nuint)request[8], request[9]);
        property = property == 0 ? target : property;
        if (target == Atom("TARGETS"))
        {
            var offered = new List<nuint> { target };
            if (_own.Text is not null)
            {
                offered.AddRange([Atom("UTF8_STRING"), Atom("text/plain;charset=utf-8"), Atom("text/plain")]);
            }

            if (_own.Png is not null)
            {
                offered.Add(Atom("image/png"));
            }

            if (_own.Files is not null)
            {
                offered.AddRange([Atom("text/uri-list"), Atom("x-special/gnome-copied-files")]);
            }

            fixed (nuint* list = offered.ToArray())
            {
                XChangeProperty(_display, requestor, property, Atom("ATOM"), 32, 0, (byte*)list, offered.Count);
            }
        }
        else if (Own(target) is { } content && content.Length < Largest())
        {
            fixed (byte* bytes = content)
            {
                XChangeProperty(_display, requestor, property, target, 8, 0, bytes, content.Length);
            }
        }
        else
        {
            property = 0; // refused
        }

        var answer = stackalloc long[24];
        new Span<long>(answer, 24).Clear();
        *(int*)answer = SelectionNotify;
        (answer[4], answer[5], answer[6], answer[7], answer[8]) = ((long)requestor, selection, (long)target, (long)property, time);
        XSendEvent(_display, requestor, 0, 0, answer);
        XFlush(_display);
    }

    /// <summary>What this program put on the clipboard, in the form another one asks for; null: not in this one.</summary>
    private static byte[]? Own(nuint target) =>
        target == Atom("UTF8_STRING") || target == Atom("text/plain;charset=utf-8") || target == Atom("text/plain") ? _own.Text
        : target == Atom("image/png") ? _own.Png
        : _own.Files is not { } files ? null
        : target == Atom("text/uri-list") ? Encoding.UTF8.GetBytes(string.Concat(files.Select(file => file + "\r\n")))
        : target == Atom("x-special/gnome-copied-files") ? Encoding.UTF8.GetBytes("copy\n" + string.Join('\n', files)) : null; // Thunar, Nemo and Caja ask for this one

    private static long Largest() => Math.Max((long)XExtendedMaxRequestSize(_display), (long)XMaxRequestSize(_display)) * 4 - 100;

    /// <summary>The clipboard in one of its forms; null when its owner does not answer within a second.</summary>
    private static byte[]? Convert(string target)
    {
        var place = Atom("MAT_CLIPBOARD");
        XDeleteProperty(_display, _window, place);
        XConvertSelection(_display, Atom("CLIPBOARD"), Atom(target), place, _window, 0);
        var data = stackalloc long[24];
        if (!Await(data, SelectionNotify, _ => true) || data[7] == 0)
        {
            return null;
        }

        var content = Take(place, out var type);
        if (type != Atom("INCR"))
        {
            return content;
        }

        using var all = new MemoryStream();
        while (Await(data, PropertyNotify, answer => ((long*)answer)[5] == (long)Atom("MAT_CLIPBOARD") && *(int*)((byte*)answer + 56) == 0))
        {
            var part = Take(place, out _);
            if (part.Length == 0)
            {
                return all.ToArray();
            }

            all.Write(part);
        }

        return null;
    }

    private static bool Await(long* data, int type, Func<IntPtr, bool> isIt)
    {
        var until = Environment.TickCount64 + 1000;
        var wait = new PollItem { File = XConnectionNumber(_display), Events = 1 };
        while (true)
        {
            while (XPending(_display) > 0)
            {
                XNextEvent(_display, data);
                if (*(int*)data == type && (nuint)data[4] == _window && isIt((IntPtr)data))
                {
                    return true;
                }

                Handle(data);
            }

            var left = until - Environment.TickCount64;
            if (left <= 0)
            {
                return false;
            }

            poll(&wait, 1, (int)left);
        }
    }

    private static byte[] Take(nuint property, out nuint type)
    {
        if (XGetWindowProperty(_display, _window, property, 0, int.MaxValue / 4, 1, 0, out type, out var format, out var count, out _, out var data) != 0 || data == IntPtr.Zero)
        {
            return [];
        }

        var content = new ReadOnlySpan<byte>((void*)data, checked((int)count * (format == 32 ? sizeof(nuint) : format / 8))).ToArray();
        XFree(data);
        return content;
    }

    private static nuint Front()
    {
        return (nuint)Number(_root, "_NET_ACTIVE_WINDOW");
    }

    private static void Release()
    {
        if (_shortcut is { } shortcut)
        {
            foreach (var locks in new[] { 0u, CapsLock, NumLock, CapsLock | NumLock })
            {
                XUngrabKey(_display, shortcut.Code, shortcut.Modifiers | locks, _root);
            }

            XSync(_display, 0);
            _shortcut = null;
        }
    }

    private static nuint Atom(string name) => XInternAtom(_display, name, 0);

    [UnmanagedCallersOnly]
    private static int OnError(IntPtr display, IntPtr error)
    {
        if (display != _display && _handlerBefore != null)
        {
            return _handlerBefore(display, error);
        }

        _lastError = *((byte*)error + 32);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollItem
    {
        public int File;
        public short Events;
        public short Answer;
    }

    [DllImport(C)] private static extern int poll(PollItem* items, nuint count, int timeout);

    [DllImport(C)] private static extern int eventfd(uint start, int flags);

    [DllImport(C)] private static extern nint read(int file, void* data, nuint count);

    [DllImport(C)] private static extern nint write(int file, void* data, nuint count);

    [DllImport(X11)] private static extern int XInitThreads();

    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);

    [DllImport(X11)] private static extern delegate* unmanaged<IntPtr, IntPtr, int> XSetErrorHandler(delegate* unmanaged<IntPtr, IntPtr, int> handler);

    [DllImport(X11)] private static extern nuint XDefaultRootWindow(IntPtr display);

    [DllImport(X11)] private static extern nuint XCreateSimpleWindow(IntPtr display, nuint parent, int x, int y, uint width, uint height, uint border, nuint borderColor, nuint background);

    [DllImport(X11)] private static extern int XSelectInput(IntPtr display, nuint window, nint mask);

    [DllImport(X11)] private static extern int XConnectionNumber(IntPtr display);

    [DllImport(X11)] private static extern int XPending(IntPtr display);

    [DllImport(X11)] private static extern int XNextEvent(IntPtr display, void* data);

    [DllImport(X11)] private static extern int XSync(IntPtr display, int discard);

    [DllImport(X11)] private static extern int XFlush(IntPtr display);

    [DllImport(X11)] private static extern int XFree(IntPtr data);

    [DllImport(X11)] private static extern nuint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);

    [DllImport(X11)] private static extern nuint XStringToKeysym([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(X11)] private static extern byte XKeysymToKeycode(IntPtr display, nuint symbol);

    [DllImport(X11)] private static extern int XGrabKey(IntPtr display, int code, uint modifiers, nuint window, int ownerEvents, int pointerMode, int keyboardMode);

    [DllImport(X11)] private static extern int XUngrabKey(IntPtr display, int code, uint modifiers, nuint window);

    [DllImport(X11)] private static extern int XSetSelectionOwner(IntPtr display, nuint selection, nuint owner, nuint time);

    [DllImport(X11)] private static extern nuint XGetSelectionOwner(IntPtr display, nuint selection);

    [DllImport(X11)] private static extern int XConvertSelection(IntPtr display, nuint selection, nuint target, nuint property, nuint requestor, nuint time);

    [DllImport(X11)] private static extern int XChangeProperty(IntPtr display, nuint window, nuint property, nuint type, int format, int mode, byte* data, int count);

    [DllImport(X11)] private static extern int XDeleteProperty(IntPtr display, nuint window, nuint property);

    [DllImport(X11)] private static extern int XGetWindowProperty(IntPtr display, nuint window, nuint property, nint offset, nint length, int delete, nuint wanted, out nuint type, out int format, out nuint count, out nuint left, out IntPtr data);

    [DllImport(X11)] private static extern int XSendEvent(IntPtr display, nuint window, int propagate, nint mask, void* data);

    [DllImport(X11)] private static extern nint XMaxRequestSize(IntPtr display);

    [DllImport(X11)] private static extern nint XExtendedMaxRequestSize(IntPtr display);

    [DllImport(Fixes)] private static extern int XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);

    [DllImport(Fixes)] private static extern void XFixesSelectSelectionInput(IntPtr display, nuint window, nuint selection, nuint mask);

    [DllImport(Test)] private static extern int XTestFakeKeyEvent(IntPtr display, uint code, int isPress, nuint delay);
}
