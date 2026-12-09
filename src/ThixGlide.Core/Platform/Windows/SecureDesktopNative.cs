using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ThixGlide.Core.Platform.Windows;

/// <summary>The calls of Windows the sign-in service, its helper and the app's client need (desktops, sessions, tokens, pipes, the SCM).</summary>
[SupportedOSPlatform("windows")]
internal static class SecureDesktopNative
{
    public const uint DesktopReadObjects = 0x0001;
    public const uint DesktopSwitchAll = 0x01FF;
    public const uint GenericAll = 0x10000000;
    private const int UoiName = 2;
    private const int WtsSessionInfoEx = 25;
    private const int TokenSessionId = 12;
    private const uint TokenAllAccess = 0xF01FF;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;

    /// <summary>
    /// The name of the desktop that gets the input now ("Default", "Winlogon" …); null when this process may not open it – for a program of the
    /// user that means the secure desktop (sign-in, lock screen with the password, UAC, Ctrl+Alt+Del).
    /// </summary>
    public static string? InputDesktopName(uint access = DesktopReadObjects)
    {
        var desktop = OpenInputDesktop(0, false, access);
        if (desktop == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return NameOf(desktop);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    public static string? NameOf(IntPtr desktop)
    {
        var buffer = new byte[256];
        return GetUserObjectInformation(desktop, UoiName, buffer, buffer.Length, out var needed) && needed >= 2
            ? Encoding.Unicode.GetString(buffer, 0, needed - 2)
            : null;
    }

    /// <summary>Opens the input desktop with every right (SYSTEM: also the secure desktop); zero when refused.</summary>
    public static IntPtr OpenInputDesktopForInput() => OpenInputDesktop(0, false, GenericAll);

    /// <summary>
    /// Whether the Windows session is locked (WTSSessionInfoEx, SessionFlags = WTS_SESSIONSTATE_LOCK). Null when Windows does not tell.
    /// </summary>
    public static bool? IsSessionLocked(int session)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, WtsSessionInfoEx, out var buffer, out var bytes) || buffer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // WTSINFOEXW: Level (4), then the union WTSINFOEX_LEVEL1_W – aligned to 8 (it holds LARGE_INTEGERs): SessionId @8,
            // SessionState @12, SessionFlags @16 (measured: read at 12, an active session looked locked)
            if (bytes < 20 || Marshal.ReadInt32(buffer) != 1 || Marshal.ReadInt32(buffer, 8) != session)
            {
                return null;
            }

            return Marshal.ReadInt32(buffer, 16) switch
            {
                0 => true,
                1 => false,
                _ => null,
            };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    /// <summary>The Windows session of the program at the other end of a pipe (told by the system, not by the program).</summary>
    public static int? ClientSession(SafePipeHandle pipe) => GetNamedPipeClientSessionId(pipe, out var session) ? (int)session : null;

    public static int? ClientProcess(SafePipeHandle pipe) => GetNamedPipeClientProcessId(pipe, out var process) ? (int)process : null;

    public static int? ServerProcess(SafePipeHandle pipe) => GetNamedPipeServerProcessId(pipe, out var process) ? (int)process : null;

    /// <summary>
    /// Starts <paramref name="commandLine"/> as SYSTEM (this service's token) in <paramref name="session"/> on <paramref name="desktop"/>
    /// ("winsta0\winlogon"), its standard input = <paramref name="standardInput"/> (inherited). Returns the process id; throws Win32Exception.
    /// </summary>
    public static int StartInSession(string executable, string commandLine, int session, string desktop, SafePipeHandle standardInput)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAllAccess, out var own))
        {
            throw new System.ComponentModel.Win32Exception();
        }

        IntPtr token = IntPtr.Zero;
        try
        {
            // a primary token of SYSTEM, moved into the session (needs SeTcbPrivilege: LocalSystem has it)
            if (!DuplicateTokenEx(own, TokenAllAccess, IntPtr.Zero, 2, 1, out token))
            {
                throw new System.ComponentModel.Win32Exception();
            }

            var sessionId = session;
            if (!SetTokenInformation(token, TokenSessionId, ref sessionId, sizeof(int)))
            {
                throw new System.ComponentModel.Win32Exception();
            }

            var startup = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfo>(),
                Desktop = desktop,
                Flags = StartfUseStdHandles,
                StandardInput = standardInput.DangerousGetHandle(),
            };
            var line = new StringBuilder(commandLine);
            if (!CreateProcessAsUser(token, executable, line, IntPtr.Zero, IntPtr.Zero, true, CreateNoWindow | CreateUnicodeEnvironment, IntPtr.Zero,
                    Path.GetDirectoryName(executable), ref startup, out var process))
            {
                throw new System.ComponentModel.Win32Exception();
            }

            CloseHandle(process.Thread);
            CloseHandle(process.Process);
            return process.ProcessId;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }

            CloseHandle(own);
        }
    }

    /// <summary>The state and process of a service: (1 stopped, 2 start pending, 3 stop pending, 4 running …; 0 = not installed, -1 = unknown).</summary>
    public static (int State, int ProcessId) QueryService(string name)
    {
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero)
        {
            return (-1, 0);
        }

        try
        {
            var service = OpenService(manager, name, 0x0004);
            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == 1060 ? (0, 0) : (-1, 0);
            }

            try
            {
                var buffer = new byte[36];
                return QueryServiceStatusEx(service, 0, buffer, buffer.Length, out _)
                    ? (BitConverter.ToInt32(buffer, 4), BitConverter.ToInt32(buffer, 28))
                    : (-1, 0);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int CountCharsX;
        public int CountCharsY;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetThreadDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetUserObjectInformationW")]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, byte[] info, int length, out int needed);

    [DllImport("wtsapi32.dll", SetLastError = true, EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);

    /// <summary>STD_INPUT_HANDLE of this process (the helper: the pipe of the service).</summary>
    public static IntPtr StandardInput() => GetStdHandle(-10);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref int info, int length);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUser(IntPtr token, string? application, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup,
        out ProcessInformation information);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenSCManagerW")]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenServiceW")]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, byte[] buffer, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
