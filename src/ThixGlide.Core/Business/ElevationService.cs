using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Business;

/// <summary>What needs administrator rights: only the sign-in service (ThixGlide itself never runs elevated).</summary>
public enum ElevatedJobKind
{
    InstallSecureInput,
    RemoveSecureInput,
}

/// <summary>One elevated job: only WHAT to do – it names no path (the elevated side copies its own program file and knows every folder).</summary>
public sealed record ElevatedJob(ElevatedJobKind Kind)
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;

    public Guid Id { get; init; } = Guid.NewGuid();
}

/// <summary>What an elevated job answered: whether it worked and – in German, complete – what happened.</summary>
public sealed record ElevatedResult(bool Success, string Message);

/// <summary>
/// The one way to administrator rights (ThixSense's pattern): the job is written as JSON into ThixGlide's temp folder and
/// "ThixGlide --elevated &lt;job.json&gt; &lt;sha256&gt;" is started with UAC. The elevated side (<see cref="RunHost"/>) trusts nothing it
/// reads: the hash in its command line (what UAC showed) must match the file, the format and the kind must be known, the process must really
/// be elevated – and nothing but the kind is used. It writes &lt;job&gt;.result.json and ends. A declined prompt (1223) is a
/// <see cref="BusinessException"/> "Abgebrochen …". Windows only.
/// </summary>
public static class ElevationService
{
    public const string HostArgument = "--elevated";

    /// <summary>Windows' ERROR_CANCELLED: the person declined the UAC prompt.</summary>
    public const int DeclinedCode = 1223;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Tests answer instead of UAC (the whole job).</summary>
    internal static Func<ElevatedJob, ElevatedResult>? ForTests { get; set; }

    /// <summary>Whether this process has administrator rights (it should not: ThixGlide runs as the user).</summary>
    public static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return Environment.IsPrivilegedProcess;
            }

            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>Runs a job with administrator rights: asks Windows (UAC) and waits for the answer.</summary>
    public static async Task<ElevatedResult> RunAsync(ElevatedJob job, string executablePath, CancellationToken cancellationToken = default)
    {
        if (ForTests is { } answer)
        {
            return answer(job);
        }

        Directory.CreateDirectory(AppPaths.TempDirectory);
        var jobFile = Path.Combine(AppPaths.TempDirectory, $"elevated-{job.Id:N}.json");
        var resultFile = ResultFileOf(jobFile);
        var json = JsonSerializer.Serialize(job, Json);
        await File.WriteAllTextAsync(jobFile, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        try
        {
            int exitCode;
            try
            {
                var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                startInfo.ArgumentList.Add(HostArgument);
                startInfo.ArgumentList.Add(jobFile);
                startInfo.ArgumentList.Add(HashOf(json));
                using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The elevated program did not start");
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (Win32Exception exception) when (exception.NativeErrorCode == DeclinedCode)
            {
                throw new BusinessException(DeclinedMessageOf(job.Kind));
            }

            return ReadResult(resultFile) ?? new ElevatedResult(false, F("Der Auftrag endete ohne Antwort (Code {0}).", "The job ended without an answer (code {0}).", exitCode));
        }
        finally
        {
            TryDelete(jobFile);
            TryDelete(resultFile);
        }
    }

    /// <summary>
    /// The elevated side ("ThixGlide --elevated &lt;job.json&gt; &lt;sha256&gt;"): checks the job, runs it (<see cref="SecureInputService.RunElevated"/>)
    /// and writes &lt;job&gt;.result.json next to it. Exit code 0 when it worked, 1 when it failed or was refused, 2 when no result could be written.
    /// </summary>
    public static int RunHost(string jobFile, string expectedHash)
    {
        if (!IsJobFilePath(jobFile))
        {
            Log.Error($"The elevated job {jobFile} is no job file.");
            return 2;
        }

        ElevatedResult result;
        try
        {
            var job = ReadJob(File.ReadAllText(jobFile, Encoding.UTF8), expectedHash);
            if (!IsElevated)
            {
                throw new BusinessException(T("Ohne Administratorrechte – nichts ausgeführt.", "Without administrator rights – nothing was done."));
            }

            Log.Info($"Elevated job {job.Kind} ({job.Id:N})");
            result = SecureInputService.RunElevated(job);
        }
        catch (BusinessException exception)
        {
            result = new ElevatedResult(false, exception.Message);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Log.Error("The elevated job failed", exception);
            result = new ElevatedResult(false, F("Der Auftrag ist fehlgeschlagen: {0}", "The job failed: {0}", exception.Message));
        }

        Log.Info($"Elevated job: {(result.Success ? "done" : "failed")} – {result.Message}");
        try
        {
            File.WriteAllText(ResultFileOf(jobFile), JsonSerializer.Serialize(result, Json), new UTF8Encoding(false));
            return result.Success ? 0 : 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error("The result of the elevated job could not be written", exception);
            return 2;
        }
    }

    /// <summary>
    /// Reads and checks a job: the SHA-256 of the file must be the one of the command line (not changed after the prompt), format and kind known.
    /// </summary>
    internal static ElevatedJob ReadJob(string json, string expectedHash)
    {
        if (!string.Equals(HashOf(json), expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException(T("Der Auftrag wurde nach der Abfrage verändert – nichts ausgeführt.", "The job was changed after the prompt – nothing was done."));
        }

        ElevatedJob? job;
        try
        {
            job = JsonSerializer.Deserialize<ElevatedJob>(json, Json);
        }
        catch (JsonException)
        {
            throw new BusinessException(T("Der Auftrag ist ungültig – nichts ausgeführt.", "The job is not valid – nothing was done."));
        }

        if (job is null || job.Format != ElevatedJob.CurrentFormat || !Enum.IsDefined(job.Kind))
        {
            throw new BusinessException(T("Diesen Auftrag gibt es nicht – nichts ausgeführt.", "This job does not exist – nothing was done."));
        }

        return job;
    }

    internal static string HashOf(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    /// <summary>A job file is a full path to a .json file without ".." (the result goes next to it).</summary>
    internal static bool IsJobFilePath(string jobFile) =>
        Path.IsPathFullyQualified(jobFile)
        && jobFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        && !jobFile.Replace('\\', '/').Split('/').Contains("..");

    private static string DeclinedMessageOf(ElevatedJobKind kind) => kind == ElevatedJobKind.InstallSecureInput
        ? T("Abgebrochen – ohne Administratorrechte lässt sich der Anmeldedienst nicht einrichten.", "Canceled – without administrator rights the sign-in service cannot be set up.")
        : T("Abgebrochen – ohne Administratorrechte lässt sich der Anmeldedienst nicht entfernen.", "Canceled – without administrator rights the sign-in service cannot be removed.");

    private static string ResultFileOf(string jobFile) => jobFile[..^".json".Length] + ".result.json";

    private static ElevatedResult? ReadResult(string resultFile)
    {
        try
        {
            return File.Exists(resultFile) ? JsonSerializer.Deserialize<ElevatedResult>(File.ReadAllText(resultFile), Json) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"The result of the elevated job could not be read: {exception.Message}");
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"{path} could not be deleted: {exception.Message}");
        }
    }
}
