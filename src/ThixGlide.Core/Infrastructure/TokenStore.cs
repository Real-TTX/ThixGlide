using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace ThixGlide.Core.Infrastructure;

/// <summary>
/// Keeps secrets (the device token of the cloud, the passwords of SMB shares) where only this user can read them: Windows DPAPI (the protected value lives in
/// settings.json), macOS Keychain (generic password "info.schmoldt.thixglide.cloud"). No secret ever goes into a log.
/// </summary>
internal static class TokenStore
{
    private const string KeychainService = "info.schmoldt.thixglide.cloud";
    private static readonly byte[] Entropy = "ThixGlide.Cloud.DeviceToken"u8.ToArray();

    private static readonly Dictionary<string, string> TestTokens = [];
    private static volatile bool _useTestStore;
    private static volatile bool _testProcess;

    /// <summary>Stores the token; returns the value to keep in the settings (Windows) or an empty string (Keychain).</summary>
    public static string Save(string account, string token)
    {
        if (_useTestStore)
        {
            lock (TestTokens)
            {
                TestTokens[TestKey(account)] = token;
            }

            return "test";
        }

        if (OperatingSystem.IsWindows())
        {
            return Convert.ToBase64String(Protect(token));
        }

        if (OperatingSystem.IsMacOS())
        {
            RunSecurity("add-generic-password", "-U", "-a", account, "-s", KeychainService, "-w", token);
            return "";
        }

        if (OperatingSystem.IsLinux())
        {
            Business.LinuxApp.SaveSecret(KeychainService, account, token);
            return "";
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
    }

    public static string? Read(string account, string protectedValue)
    {
        if (_useTestStore)
        {
            lock (TestTokens)
            {
                return TestTokens.GetValueOrDefault(TestKey(account));
            }
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return protectedValue.Length == 0 ? null : Unprotect(Convert.FromBase64String(protectedValue));
            }

            if (OperatingSystem.IsMacOS())
            {
                var token = RunSecurity("find-generic-password", "-a", account, "-s", KeychainService, "-w").Trim();
                return token.Length == 0 ? null : token;
            }

            if (OperatingSystem.IsLinux())
            {
                return Business.LinuxApp.ReadSecret(KeychainService, account);
            }

            return protectedValue.Length == 0 ? null : Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or InvalidOperationException or IOException)
        {
            Log.Warning($"The device token could not be read: {exception.GetType().Name}");
            return null;
        }
    }

    public static void Delete(string account)
    {
        if (_useTestStore)
        {
            lock (TestTokens)
            {
                TestTokens.Remove(TestKey(account));
            }

            return;
        }

        if (OperatingSystem.IsLinux())
        {
            Business.LinuxApp.DeleteSecret(KeychainService, account);
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                RunSecurity("delete-generic-password", "-a", account, "-s", KeychainService);
            }
            catch (InvalidOperationException)
            {
                // not there
            }
        }
    }

    /// <summary>In the tests every data folder is a computer of its own: its tokens are its own, like the Keychain of each Mac.</summary>
    private static string TestKey(string account) => $"{AppPaths.DataDirectory}|{account}";

    /// <summary>
    /// Switches the store in memory on (self test, snapshots, each test) or back off. In the test process (<see cref="UseMemoryForTestProcess"/>) it stays on: a
    /// page refresh still queued on the dispatcher when one test ends and the next begins (DeviceIdentity → Save) must never reach the real Keychain.
    /// </summary>
    internal static void UseMemoryForTests(bool enabled)
    {
        _useTestStore = enabled || _testProcess;
        lock (TestTokens)
        {
            TestTokens.Clear();
        }
    }

    /// <summary>For the whole test process: the real store (Keychain, DPAPI) is never used, whatever a snapshot or self test switches back.</summary>
    internal static void UseMemoryForTestProcess()
    {
        _testProcess = true;
        UseMemoryForTests(true);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Protect(string token) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static string Unprotect(byte[] data) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));

    private static string RunSecurity(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("/usr/bin/security")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("security could not be started");
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"security {arguments[0]} failed ({process.ExitCode})");
        }

        return output;
    }
}
