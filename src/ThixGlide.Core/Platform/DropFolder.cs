using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Platform.Mac;

namespace ThixGlide.Core.Platform;

/// <summary>
/// Where files that were let go at a point of the screen belong: on the desktop → the desktop folder; over a window of Explorer (Windows) or
/// Finder (macOS) → the folder it shows; anywhere else → null (the caller takes Downloads).
/// </summary>
public static class DropFolder
{
    /// <summary>Tests: the folder under every point (never the real screen).</summary>
    internal static Func<int, int, string?>? ForTests { get; set; }

    /// <summary>The folder under (x, y) of the input layer's desktop (null: no folder there).</summary>
    public static string? At(int x, int y)
    {
        if (ForTests is { } test)
        {
            return test(x, y);
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsDropFolder.At(x, y);
            }

            return OperatingSystem.IsMacOS() ? MacDropFolder.At(x, y) : null;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ExternalException or EntryPointNotFoundException or DllNotFoundException)
        {
            Log.Warning($"The folder under the pointer: {exception.Message}");
            return null;
        }
    }

    public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
}

/// <summary>
/// Windows: the window under the point; the desktop (Progman / WorkerW) is the desktop folder; a window of Explorer is found in the shell's
/// list of its windows (ShellWindows) – the one whose browser window (a tab of it) holds the point – and asked for the folder of its view.
/// Plain vtable calls (no built-in COM: the program is trimmed), on a thread of its own in a single-threaded apartment.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsDropFolder
{
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid ShellWindowsInterface = new("85CB6900-4D95-11CF-960C-0080C7F4EE85");
    private static readonly Guid ServiceProviderInterface = new("6D5140C1-7436-11CE-8034-00AA006009FA");
    private static readonly Guid TopLevelBrowserService = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid ShellBrowserInterface = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid FolderViewInterface = new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");
    private static readonly Guid PersistFolder2Interface = new("1AC3D9F0-175C-11D1-95BE-00609797EA4F");

    public static string? At(int x, int y) => FolderOfWindow(WindowFromPoint(new Point(x, y)));

    /// <summary>The folder a window (or a child window of it) shows: the desktop, a tab of Explorer – null: none.</summary>
    internal static string? FolderOfWindow(nint window)
    {
        if (window == 0)
        {
            return null;
        }

        var root = GetAncestor(window, 2 /* GA_ROOT */);
        var name = ClassName(root);
        if (name is "Progman" or "WorkerW")
        {
            return DropFolder.Desktop;
        }

        if (name is not ("CabinetWClass" or "ExploreWClass"))
        {
            return null;
        }

        // the windows from the point up to the top: the browser window of the right tab is one of them
        var chain = new HashSet<nint>();
        for (var current = window; current != 0; current = GetAncestor(current, 1 /* GA_PARENT */))
        {
            chain.Add(current);
            if (current == root)
            {
                break;
            }
        }

        string? folder = null;
        var thread = new Thread(() => folder = ExplorerFolder(chain)) { IsBackground = true, Name = "ThixGlide drop folder" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread.Join(TimeSpan.FromSeconds(3)) ? folder : null;
    }

    private static string? ExplorerFolder(HashSet<nint> chain)
    {
        var initialized = CoInitializeEx(0, 2 /* COINIT_APARTMENTTHREADED */) >= 0;
        nint windows = 0;
        try
        {
            if (CoCreateInstance(ShellWindowsClass, 0, 0x17 /* CLSCTX_ALL */, ShellWindowsInterface, out windows) < 0 || windows == 0)
            {
                return null;
            }

            int count;
            if (Call<int>(windows, 7, out count) < 0)
            {
                return null;
            }

            for (var index = 0; index < count; index++)
            {
                var item = Item(windows, index);
                if (item == 0)
                {
                    continue;
                }

                try
                {
                    if (FolderOf(item, chain) is { } folder)
                    {
                        return folder;
                    }
                }
                finally
                {
                    Marshal.Release(item);
                }
            }

            return null;
        }
        finally
        {
            if (windows != 0)
            {
                Marshal.Release(windows);
            }

            if (initialized)
            {
                CoUninitialize();
            }
        }
    }

    /// <summary>IShellWindows::Item(VARIANT index) – the IDispatch of one window (0: none).</summary>
    private static nint Item(nint windows, int index)
    {
        var variant = new Variant { Type = 3 /* VT_I4 */, Value = index };
        nint item = 0;
        var method = (delegate* unmanaged[Stdcall]<nint, Variant, nint*, int>)VTable(windows)[8];
        return method(windows, variant, &item) < 0 ? 0 : item;
    }

    /// <summary>The folder of one window of the shell, when its browser window is one of <paramref name="chain"/>.</summary>
    private static string? FolderOf(nint dispatch, HashSet<nint> chain)
    {
        nint provider = 0, browser = 0, view = 0, folderView = 0, persist = 0;
        try
        {
            if (Marshal.QueryInterface(dispatch, ServiceProviderInterface, out provider) < 0)
            {
                return null;
            }

            var service = TopLevelBrowserService;
            var browserInterface = ShellBrowserInterface;
            var queryService = (delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)VTable(provider)[3];
            if (queryService(provider, &service, &browserInterface, &browser) < 0 || browser == 0)
            {
                return null;
            }

            // IOleWindow::GetWindow: the window of this browser (a tab of Explorer)
            if (Call<nint>(browser, 3, out var browserWindow) < 0 || !chain.Contains(browserWindow))
            {
                return null;
            }

            // IShellBrowser::QueryActiveShellView
            if (Call<nint>(browser, 15, out view) < 0 || view == 0 || Marshal.QueryInterface(view, FolderViewInterface, out folderView) < 0)
            {
                return null;
            }

            var persistInterface = PersistFolder2Interface;
            var getFolder = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)VTable(folderView)[5];
            if (getFolder(folderView, &persistInterface, &persist) < 0 || persist == 0)
            {
                return null;
            }

            // IPersistFolder2::GetCurFolder → a path (none for "Dieser PC", libraries, the network …)
            if (Call<nint>(persist, 5, out var idList) < 0 || idList == 0)
            {
                return null;
            }

            try
            {
                var buffer = stackalloc char[1024];
                return SHGetPathFromIDListEx(idList, buffer, 1024, 0) && new string(buffer) is { Length: > 0 } path && Directory.Exists(path) ? path : null;
            }
            finally
            {
                Marshal.FreeCoTaskMem(idList);
            }
        }
        finally
        {
            foreach (var pointer in new[] { persist, folderView, view, browser, provider })
            {
                if (pointer != 0)
                {
                    Marshal.Release(pointer);
                }
            }
        }
    }

    /// <summary>A method with one out value (index in the vtable).</summary>
    private static int Call<T>(nint instance, int index, out T value)
        where T : unmanaged
    {
        T result = default;
        var method = (delegate* unmanaged[Stdcall]<nint, T*, int>)VTable(instance)[index];
        var hr = method(instance, &result);
        value = result;
        return hr;
    }

    private static nint* VTable(nint instance) => *(nint**)instance;

    private static string ClassName(nint window)
    {
        var buffer = stackalloc char[256];
        var length = GetClassName(window, buffer, 256);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    /// <summary>VARIANT (16 bytes on 32 bit, 24 on 64 bit).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Variant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Value;
        public nint Extra;
    }

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Point point);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint window, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static partial int GetClassName(nint window, char* name, int length);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId, out nint instance);

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SHGetPathFromIDListEx(nint idList, char* path, int length, int options);
}

/// <summary>
/// macOS: the windows on screen (front to back, without the desktop); none at the point → the desktop; a window of Finder → the folder of the
/// front Finder window (AppleScript – macOS asks once whether ThixGlide may control Finder); another window → none.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacDropFolder
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    public static string? At(int x, int y)
    {
        using var pool = ObjC.Pool();
        var windows = CGWindowListCopyWindowInfo(1 /* on screen only */ | 16 /* without desktop elements */, 0);
        if (windows == 0)
        {
            return null;
        }

        string? owner = null;
        var found = false;
        try
        {
            for (var index = 0; index < ObjC.Count(windows) && !found; index++)
            {
                var window = ObjC.At(windows, index);
                var bounds = Value(window, "kCGWindowBounds");
                if (bounds == 0)
                {
                    continue;
                }

                var left = Number(bounds, "X");
                var top = Number(bounds, "Y");
                if (x < left || y < top || x >= left + Number(bounds, "Width") || y >= top + Number(bounds, "Height"))
                {
                    continue;
                }

                found = true;
                // the Dock, the menu bar, panels: not a folder
                owner = Number(window, "kCGWindowLayer") == 0 ? ObjC.ToManagedString(Value(window, "kCGWindowOwnerName")) : "";
            }
        }
        finally
        {
            CFRelease(windows);
        }

        if (!found)
        {
            return DropFolder.Desktop;
        }

        return owner == "Finder" ? FrontFinderFolder() : null;
    }

    private static string? FrontFinderFolder()
    {
        var result = ProcessRunner.Run("/usr/bin/osascript",
            ["-e", "tell application \"Finder\" to POSIX path of (target of front Finder window as alias)"], TimeSpan.FromSeconds(3));
        var path = result.Output.Trim();
        return result.ExitCode == 0 && path.Length > 0 && Directory.Exists(path) ? path : null;
    }

    private static nint Value(nint dictionary, string key) => ObjC.Send(dictionary, ObjC.Selector("objectForKey:"), ObjC.String(key));

    private static long Number(nint dictionary, string key) => Value(dictionary, key) is var number and not 0 ? ObjC.SendInteger(number, ObjC.Selector("integerValue")) : 0;

    [DllImport(CoreGraphics)]
    private static extern nint CGWindowListCopyWindowInfo(uint option, uint relativeToWindow);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint value);
}
