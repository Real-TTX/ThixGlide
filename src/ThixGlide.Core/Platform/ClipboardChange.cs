using System.Runtime.InteropServices;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Platform.Mac;

namespace ThixGlide.Core.Platform;

/// <summary>
/// A number that changes whenever the clipboard of the system changes (Windows: its sequence number, macOS: the change count of the general
/// pasteboard + 1); 0: unknown. What another computer put on the clipboard is not sent back while this number stays.
/// </summary>
public static partial class ClipboardChange
{
    public static long Current
    {
        get
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    return GetClipboardSequenceNumber();
                }

                if (OperatingSystem.IsMacOS())
                {
                    using var pool = ObjC.Pool();
                    var board = ObjC.Send(ObjC.Class("NSPasteboard"), ObjC.Selector("generalPasteboard"));
                    return board == IntPtr.Zero ? 0 : ObjC.SendInteger(board, ObjC.Selector("changeCount")) + 1;
                }

                if (OperatingSystem.IsLinux())
                {
                    return LinuxDesk.ChangesNow;
                }
            }
            catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
            {
                Log.Warning($"Clipboard change count: {exception.Message}");
            }

            return 0;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();
}
