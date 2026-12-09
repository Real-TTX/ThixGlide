using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Platform.Windows;

namespace ThixGlide.Core.Input;

/// <summary>
/// The sign-in service's work (LocalSystem, session 0): serves the pipe <see cref="SecureInputService.PipeName"/> (network denied, SYSTEM full,
/// interactive users read/write; FirstPipeInstance – a name somebody else holds is never served under), learns from Windows which session a
/// client is in and – <b>only while that session is locked</b> – passes its events to a helper in that session: "ThixGlide.exe
/// --secure-input-helper" as SYSTEM on "winsta0\winlogon", its standard input a pipe of the service (<see cref="SecureInputHelper"/>). A session
/// that is not locked gets nothing typed (a UAC prompt of an unlocked session stays the person's). Helpers end when the service stops (their
/// input closes).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SecureInputHost
{
    private const int MaxInstances = 8;
    private static readonly object Gate = new();
    private static readonly Dictionary<int, SessionHelper> Helpers = [];
    private static readonly Dictionary<int, (long At, bool Locked)> LockStates = [];

    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        Log.Info($"Sign-in service {AppInfo.Version} starting (protocol {SecureInputProtocol.Version})");
        var holdsName = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(SecureInputService.PipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | (holdsName ? PipeOptions.None : PipeOptions.FirstPipeInstance), 0, 0, CreateSecurity());
                holdsName = true;
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
                Log.Warning($"The pipe {SecureInputService.PipeName} could not be created ({exception.Message}): again in 30 s");
                holdsName = false;
                await Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch (IOException exception)
            {
                Log.Warning($"A client of the sign-in service failed to connect: {exception.Message}");
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => ServeAsync(pipe, cancellationToken), CancellationToken.None);
        }

        lock (Gate)
        {
            foreach (var helper in Helpers.Values)
            {
                helper.Dispose();
            }

            Helpers.Clear();
        }

        Log.Info("Sign-in service stopped");
    }

    /// <summary>Network denied, SYSTEM full, interactive users (the person at a screen) read and write.</summary>
    internal static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using var owned = pipe.ConfigureAwait(false);
        var session = SecureDesktopNative.ClientSession(pipe.SafePipeHandle);
        var process = SecureDesktopNative.ClientProcess(pipe.SafePipeHandle);
        if (session is not > 0)
        {
            Log.Warning($"A client of the sign-in service without a session of a person (process {process}, session {session}): ended");
            return;
        }

        Log.Info($"Client {process} in session {session} connected");
        var refusedLogged = false;
        var frame = new byte[SecureInputProtocol.FrameLength];
        try
        {
            await pipe.WriteAsync(SecureInputProtocol.Greeting(), cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                await pipe.ReadExactlyAsync(frame, cancellationToken).ConfigureAwait(false);
                if (!SecureInputProtocol.TryRead(frame, out _))
                {
                    continue;
                }

                if (!IsLocked(session.Value))
                {
                    if (!refusedLogged)
                    {
                        refusedLogged = true;
                        Log.Info($"Session {session} is not locked: nothing typed for client {process} (once per connection)");
                    }

                    continue;
                }

                refusedLogged = false;
                HelperFor(session.Value)?.Send(frame);
            }
        }
        catch (Exception exception) when (exception is IOException or EndOfStreamException or OperationCanceledException or ObjectDisposedException)
        {
            // the client went (ThixGlide ended, the session signed out)
        }

        Log.Info($"Client {process} in session {session} gone");
    }

    /// <summary>Whether the session is locked (asked at most every 250 ms per session; unknown counts as not locked).</summary>
    private static bool IsLocked(int session)
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (LockStates.TryGetValue(session, out var known) && now - known.At < 250)
            {
                return known.Locked;
            }
        }

        var locked = SecureDesktopNative.IsSessionLocked(session) == true;
        lock (Gate)
        {
            LockStates[session] = (now, locked);
        }

        return locked;
    }

    private static SessionHelper? HelperFor(int session)
    {
        lock (Gate)
        {
            if (Helpers.TryGetValue(session, out var helper) && helper.IsAlive)
            {
                return helper;
            }

            helper?.Dispose();
            Helpers.Remove(session);
            try
            {
                helper = SessionHelper.Start(session);
                Helpers[session] = helper;
                return helper;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                Log.Error($"The helper for session {session} did not start", exception);
                return null;
            }
        }
    }

    /// <summary>"ThixGlide.exe --secure-input-helper" in one session on its secure desktop; its standard input is the write end held here.</summary>
    private sealed class SessionHelper : IDisposable
    {
        private readonly AnonymousPipeServerStream _input;
        private readonly Process? _process;
        private readonly int _session;

        private SessionHelper(int session, AnonymousPipeServerStream input, Process? process)
        {
            _session = session;
            _input = input;
            _process = process;
        }

        public bool IsAlive => _input.IsConnected && _process is { HasExited: false };

        public static SessionHelper Start(int session)
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The program path of the service is unknown.");
            var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            try
            {
                var id = SecureDesktopNative.StartInSession(executable, $"\"{executable}\" {SecureInputService.HelperArgument}", session, @"winsta0\winlogon",
                    input.ClientSafePipeHandle);
                input.DisposeLocalCopyOfClientHandle();
                Process? process = null;
                try
                {
                    process = Process.GetProcessById(id);
                }
                catch (ArgumentException)
                {
                    // it ended at once: the next event starts another
                }

                Log.Info($"Helper {id} started in session {session}");
                return new SessionHelper(session, input, process);
            }
            catch
            {
                input.Dispose();
                throw;
            }
        }

        public void Send(byte[] frame)
        {
            try
            {
                _input.Write(frame);
            }
            catch (IOException exception)
            {
                Log.Warning($"The helper of session {_session} went away: {exception.Message}");
            }
        }

        public void Dispose()
        {
            _input.Dispose();
            _process?.Dispose();
        }
    }

    private static async Task Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>
/// The helper in a session ("ThixGlide.exe --secure-input-helper", started by the service as SYSTEM on "winsta0\winlogon"): reads events from
/// its standard input and types them with SendInput on the input desktop – only when that is the Winlogon desktop (the service already checked
/// that the session is locked). Ends when its input closes (the service stopped).
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SecureInputHelper
{
    public static int Run()
    {
        // a thread of its own: SetThreadDesktop refuses a thread with windows, and the STA main thread may own COM's hidden window
        var exitCode = 0;
        var worker = new Thread(() => exitCode = Pump()) { Name = "ThixGlide sign-in helper" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
        worker.Join();
        return exitCode;
    }

    private static int Pump()
    {
        Log.Info($"Sign-in helper {AppInfo.Version} in session {Process.GetCurrentProcess().SessionId}");
        // the pipe the service handed over as standard input (read with ReadFile – a GUI program has no console)
        using var input = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(SecureDesktopNative.StandardInput(), ownsHandle: false), FileAccess.Read, 1);
        var first = true;
        var frame = new byte[SecureInputProtocol.FrameLength];
        var desktop = IntPtr.Zero;
        var refusedLogged = false;
        var failedLogged = false;
        try
        {
            while (true)
            {
                try
                {
                    input.ReadExactly(frame);
                }
                catch (EndOfStreamException)
                {
                    break;
                }

                if (first)
                {
                    first = false;
                    Log.Info("First event from the service");
                }

                if (!SecureInputProtocol.TryRead(frame, out var secure))
                {
                    continue;
                }

                // the input desktop now – typed only on Winlogon
                var current = SecureDesktopNative.OpenInputDesktopForInput();
                if (current == IntPtr.Zero || !string.Equals(SecureDesktopNative.NameOf(current), "Winlogon", StringComparison.OrdinalIgnoreCase))
                {
                    if (current != IntPtr.Zero)
                    {
                        SecureDesktopNative.CloseDesktop(current);
                    }

                    if (!refusedLogged)
                    {
                        refusedLogged = true;
                        Log.Info("The input desktop is not Winlogon: nothing typed");
                    }

                    continue;
                }

                refusedLogged = false;
                if (!SecureDesktopNative.SetThreadDesktop(current))
                {
                    Log.Warning($"SetThreadDesktop failed ({Marshal.GetLastWin32Error()})");
                    SecureDesktopNative.CloseDesktop(current);
                    continue;
                }

                if (desktop != IntPtr.Zero)
                {
                    SecureDesktopNative.CloseDesktop(desktop);
                }

                desktop = current;
                if (!WindowsInput.SendSecure(secure) && !failedLogged)
                {
                    failedLogged = true;
                    Log.Warning($"SendInput on the Winlogon desktop refused ({Marshal.GetLastWin32Error()})");
                }
            }
        }
        finally
        {
            if (desktop != IntPtr.Zero)
            {
                SecureDesktopNative.CloseDesktop(desktop);
            }
        }

        Log.Info("Sign-in helper ended (the service closed its input)");
        return 0;
    }
}

/// <summary>"ThixGlide.exe --secure-input-service" under the service control manager: the host runs on a worker until stop or shutdown.</summary>
[SupportedOSPlatform("windows")]
internal sealed class SecureInputWindowsService : ServiceBase
{
    private CancellationTokenSource? _stop;
    private Task? _worker;

    public SecureInputWindowsService()
    {
        ServiceName = SecureInputService.ServiceName;
        AutoLog = false;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
    }

    /// <summary>Program.Main: the service (its data folder is the admin-only service folder).</summary>
    public static int Run()
    {
        Run(new SecureInputWindowsService());
        return 0;
    }

    protected override void OnStart(string[] args)
    {
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _worker = Task.Run(() => SecureInputHost.RunAsync(token), CancellationToken.None);
    }

    protected override void OnStop() => StopWorker();

    protected override void OnShutdown() => StopWorker();

    private void StopWorker()
    {
        _stop?.Cancel();
        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException exception)
        {
            Log.Warning($"The sign-in service ended with an error: {exception.InnerException?.Message}");
        }
    }
}
