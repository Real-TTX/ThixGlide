namespace ThixGlide.Core.Input;

public enum PointerButton : byte
{
    Left = 0,
    Right = 1,
    Middle = 2,
    Back = 3,
    Forward = 4,
}

/// <summary>
/// What the input layer of a system tells ThixGlide (on its own thread – keep it short). While the layer captures, the events are swallowed:
/// they belong to the computer the mouse glided to.
/// </summary>
public interface IInputSink
{
    /// <summary>
    /// The pointer of this computer moves to (x, y) (not captured) – by (dx, dy), the movement of the mouse or touchpad in this event; 0, 0 when
    /// nothing moved (a driver repeating the position, a finger resting on the touchpad). (x, y) may lie past the edge of the desktop.
    /// </summary>
    void OnLocalMove(int x, int y, int dx, int dy);

    /// <summary>A button of this computer while it is not captured (a drag may begin or end here).</summary>
    void OnLocalButton(PointerButton button, bool down);

    /// <summary>The pointer moved by (dx, dy) while captured.</summary>
    void OnCapturedMove(int dx, int dy);

    /// <summary>A button while captured.</summary>
    void OnCapturedButton(PointerButton button, bool down);

    /// <summary>The wheel while captured (120 = one notch; dx sideways).</summary>
    void OnCapturedWheel(int dx, int dy);

    /// <summary>
    /// A key while captured (HID usage). Return false to let it through to this computer (ThixGlide's own keys: the way back).
    /// </summary>
    bool OnCapturedKey(ushort usage, bool down);
}

/// <summary>
/// The input of one system: reading mouse and keyboard (and swallowing them while the mouse is elsewhere), and typing what another computer sends.
/// Windows: low-level hooks and SendInput (<see cref="WindowsInput"/>); macOS: an event tap and CGEventPost (<see cref="MacInput"/>, needs the
/// permission "Bedienungshilfen"); Linux: XInput 2 and XTest (<see cref="LinuxInput"/>, X11 only); everywhere else and in tests: <see cref="NullInput"/>.
/// </summary>
public interface IInputPlatform : IDisposable
{
    /// <summary>
    /// Why this system cannot share now (null: it can), e.g. the permission of macOS is missing – or a remote desktop session of Windows: the
    /// layer started, but nobody sees the pointer it moves.
    /// </summary>
    string? Problem { get; }

    /// <summary>Starts reading. Returns false when the system refused (see <see cref="Problem"/>; it may name a problem after a start, too).</summary>
    bool Start(IInputSink sink);

    void Stop();

    /// <summary>While true, mouse and keyboard of this computer go to <see cref="IInputSink"/> only (the mouse is elsewhere).</summary>
    bool IsCapturing { get; set; }

    /// <summary>Hide the pointer of this computer while capturing (where the system allows it).</summary>
    bool HidePointerWhileCapturing { get; set; }

    ScreenLayout Screens { get; }

    (int X, int Y) PointerPosition { get; }

    /// <summary>Whether the system draws the pointer, for the log ("shown", "hidden", "suppressed (touch or pen was used last)").</summary>
    string PointerState { get; }

    void MovePointer(int x, int y);

    void Button(PointerButton button, bool down);

    void Wheel(int dx, int dy);

    void Key(ushort usage, bool down);

    /// <summary>The key is held on this computer now (the keyboard of this computer, not captured): <see cref="Models.AppSettings.SwitchKey"/>.</summary>
    bool IsKeyDown(Models.SwitchKey key);

    /// <summary>Lets go of every key and button this layer typed (a connection ended in the middle of a shortcut).</summary>
    void ReleaseAll();

    /// <summary>macOS: asks for the permission "Bedienungshilfen" (opens the system settings). Elsewhere nothing.</summary>
    void RequestPermission();
}

/// <summary>The input layer of the platform this program runs on.</summary>
public static class InputPlatforms
{
    private static Func<IInputPlatform>? _factory;

    public static IInputPlatform Create()
    {
        if (_factory is not null)
        {
            return _factory();
        }

        if (OperatingSystem.IsWindows())
        {
            return new WindowsInput();
        }

        return OperatingSystem.IsMacOS() ? new MacInput() : OperatingSystem.IsLinux() ? new LinuxInput() : new NullInput(T("Dieses System wird nicht unterstützt.", "This system is not supported."));
    }

    /// <summary>Tests put a recording layer in.</summary>
    internal static void UseForTests(Func<IInputPlatform>? factory) => _factory = factory;
}

/// <summary>An input layer that reads nothing and records what it would type (tests, other systems).</summary>
public class NullInput(string? problem = null) : IInputPlatform
{
    private readonly object _gate = new();
    private readonly List<string> _typed = [];
    private (int X, int Y) _pointer = (960, 540);

    public string? Problem { get; } = problem;

    public IInputSink? Sink { get; private set; }

    public bool IsCapturing { get; set; }

    public bool HidePointerWhileCapturing { get; set; }

    public ScreenLayout Screens { get; set; } = ScreenLayout.Default;

    public (int X, int Y) PointerPosition
    {
        get
        {
            lock (_gate)
            {
                return IsPositionUnknown ? (0, 0) : _pointer;
            }
        }
    }

    public string PointerState => "shown";

    /// <summary>Tests: the keys held on this computer.</summary>
    public HashSet<Models.SwitchKey> KeysDown { get; } = [];

    public bool IsKeyDown(Models.SwitchKey key)
    {
        lock (_gate)
        {
            return KeysDown.Contains(key);
        }
    }

    /// <summary>Tests: the system cannot tell where the pointer is (it answers 0, 0 – as GetCursorPos does when it fails).</summary>
    public bool IsPositionUnknown { get; set; }

    /// <summary>What this layer typed, in order ("move 2,540", "button Left down", "key 0x04 down", "wheel 0,120").</summary>
    public IReadOnlyList<string> Typed
    {
        get
        {
            lock (_gate)
            {
                return _typed.ToList();
            }
        }
    }

    public bool Start(IInputSink sink)
    {
        Sink = sink;
        return Problem is null;
    }

    public void Stop() => Sink = null;

    public void MovePointer(int x, int y)
    {
        lock (_gate)
        {
            _pointer = (x, y);
            _typed.Add($"move {x},{y}");
        }
    }

    public void Button(PointerButton button, bool down) => Record($"button {button} {(down ? "down" : "up")}");

    public void Wheel(int dx, int dy) => Record($"wheel {dx},{dy}");

    public void Key(ushort usage, bool down) => Record($"key 0x{usage:X2} {(down ? "down" : "up")}");

    public void ReleaseAll() => Record("release all");

    public void RequestPermission()
    {
    }

    public void Dispose() => Stop();

    private void Record(string text)
    {
        lock (_gate)
        {
            _typed.Add(text);
        }
    }
}
