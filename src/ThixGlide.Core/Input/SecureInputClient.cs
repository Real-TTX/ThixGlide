using System.IO.Pipes;
using System.Runtime.Versioning;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Platform.Windows;

namespace ThixGlide.Core.Input;

/// <summary>
/// The app's side of the sign-in service (<see cref="SecureInputService"/>): <see cref="IsSecureDesktopInFront"/> says whether Windows shows the
/// secure desktop (this program may not open the input desktop – cached 100 ms, the moves come up to 500 times a second); <see cref="TrySend"/>
/// hands an event to the service. The pipe is trusted only when its server is the process the service control manager names for the service
/// (no program of the user can stand in for it and read the keys of a password); without the service it tries again every 5 s.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SecureInputClient : IDisposable
{
    private const int ConnectTimeoutMilliseconds = 300;
    private const long RetryMilliseconds = 5000;

    private readonly object _gate = new();
    private readonly byte[] _frame = new byte[SecureInputProtocol.FrameLength];
    private NamedPipeClientStream? _pipe;
    private long _nextAttempt;
    private long _checkedAt = long.MinValue;
    private bool _secure;
    private bool _wasSecure;

    public bool IsSecureDesktopInFront
    {
        get
        {
            var now = Environment.TickCount64;
            if (now - _checkedAt < 100)
            {
                return _secure;
            }

            _checkedAt = now;
            _secure = SecureDesktopNative.InputDesktopName() is null;
            if (_secure != _wasSecure)
            {
                _wasSecure = _secure;
                Log.Info(_secure
                    ? "The secure desktop is in front (lock screen with the password, sign-in, UAC): what arrives goes to the sign-in service"
                    : "The secure desktop is gone: ThixGlide types here itself again");
            }

            return _secure;
        }
    }

    /// <summary>Hands the event to the service; false when there is none (or it stopped).</summary>
    public bool TrySend(SecureInputEvent input)
    {
        lock (_gate)
        {
            if (_pipe is null && !Connect())
            {
                return false;
            }

            SecureInputProtocol.Write(input, _frame);
            try
            {
                _pipe!.Write(_frame);
                return true;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Log.Warning($"The sign-in service went away: {exception.Message}");
                Drop();
                return false;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Drop();
        }
    }

    /// <summary>The protocol version of the running service (null: none or not trusted) – for the settings.</summary>
    public static int? ProbeVersion()
    {
        using var pipe = Open(out var version);
        return pipe is null ? null : version;
    }

    private bool Connect()
    {
        var now = Environment.TickCount64;
        if (now < _nextAttempt)
        {
            return false;
        }

        _nextAttempt = now + RetryMilliseconds;
        var pipe = Open(out var version);
        if (pipe is null)
        {
            SecureInputService.ReportNeeded();
            return false;
        }

        if (version != SecureInputProtocol.Version)
        {
            Log.Warning($"The sign-in service speaks protocol {version}, this ThixGlide {SecureInputProtocol.Version}: not used (Einstellungen › Teilen: aktualisieren)");
            pipe.Dispose();
            SecureInputService.ReportNeeded();
            return false;
        }

        Log.Info("Connected to the sign-in service");
        _pipe = pipe;
        return true;
    }

    /// <summary>Opens the pipe of the running service and reads its greeting; null when there is no service or its pipe is not the service's.</summary>
    private static NamedPipeClientStream? Open(out int version)
    {
        version = 0;
        var (state, serviceProcess) = SecureDesktopNative.QueryService(SecureInputService.ServiceName);
        if (state != 4 || serviceProcess == 0)
        {
            return null;
        }

        var pipe = new NamedPipeClientStream(".", SecureInputService.PipeName, PipeDirection.InOut);
        try
        {
            pipe.Connect(ConnectTimeoutMilliseconds);
            if (SecureDesktopNative.ServerProcess(pipe.SafePipeHandle) != serviceProcess)
            {
                Log.Warning($"The pipe {SecureInputService.PipeName} is not served by the sign-in service (process {serviceProcess}): not used");
                pipe.Dispose();
                return null;
            }

            var greeting = new byte[SecureInputProtocol.GreetingLength];
            var read = pipe.ReadAsync(greeting).AsTask();
            if (!read.Wait(ConnectTimeoutMilliseconds) || read.Result != greeting.Length
                                                       || SecureInputProtocol.ReadGreeting(greeting) is not { } spoken)
            {
                pipe.Dispose();
                return null;
            }

            version = spoken;
            return pipe;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException or AggregateException)
        {
            Log.Warning($"The sign-in service does not answer: {exception.Message}");
            pipe.Dispose();
            return null;
        }
    }

    private void Drop()
    {
        _pipe?.Dispose();
        _pipe = null;
    }
}
