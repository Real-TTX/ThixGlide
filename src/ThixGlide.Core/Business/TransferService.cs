using System.Collections.Concurrent;
using System.Net.Sockets;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Core.Business;

/// <summary>What a computer offered: how many files, how many bytes, the first name.</summary>
public sealed record OfferSummary(Guid Id, int FileCount, long TotalBytes, string Title);

/// <summary>
/// Files between computers, and the queue of these transfers (the page "Übertragungen").
///
/// <b>Offers.</b> The computer the files are on offers them to one computer (dragged over the edge, or copied): an id, how many files, how many
/// bytes – the link says only that much (<see cref="MessageKind.Files"/>). The files stay where they are until the other computer fetches them.
/// An offer is good for the computers it was made for and for <see cref="OfferLifetime"/>.
///
/// <b>Fetching.</b> The computer that wants an offer calls its owner over a connection of its own (the same handshake as the link, purpose
/// <see cref="TransferPurpose.Fetch"/> – never the link: the pointer must not wait behind a big file). When it cannot reach the owner (a
/// firewall lets the link only one way), it asks over the link (<see cref="MessageKind.FilesWanted"/>) and the owner calls and delivers
/// (<see cref="TransferPurpose.Deliver"/>). Only connected, paired computers get through, only what was offered to them goes out, and only what
/// was asked for comes in.
///
/// <b>The stream</b> (frames of <see cref="FrameStream"/>, encrypted): a summary (count, bytes – or why not), then per entry its header (the
/// path below the folder it lands in, its size; a folder has none) and its bytes in chunks of <see cref="ChunkSize"/>, then the end. A file is
/// written as "name.thixglide-part" and gets its name when it is complete; a name that is taken gets " (2)". Names are made safe (no "..", no
/// drive, no characters the system refuses).
/// </summary>
public static class TransferService
{
    /// <summary>The most copied files (together) that go along with the clipboard.</summary>
    public const long MaxClipboardBytes = 200_000_000;

    /// <summary>The bytes of one frame of a file.</summary>
    public const int ChunkSize = 256 * 1024;

    /// <summary>The most files and folders one offer may hold.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>The ending of a file that is still arriving.</summary>
    public const string PartExtension = ".thixglide-part";

    public static readonly TimeSpan OfferLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a transfer may stay silent before it counts as broken.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<Guid, FileOffer> Offers = new();
    private static readonly ConcurrentDictionary<Guid, Delivery> Awaited = new();
    private static readonly ConcurrentDictionary<Guid, CancellationTokenSource> Running = new();
    private static readonly object QueueGate = new();
    private static readonly List<TransferInfo> Queue = [];

    /// <summary>The queue changed (any thread).</summary>
    public static event EventHandler? Changed;

    /// <summary>A transfer ended – done, failed or canceled (any thread).</summary>
    public static event EventHandler<TransferInfo>? Finished;

    /// <summary>Where files land that were not let go over the desktop or a folder: the Downloads folder.</summary>
    public static string DefaultFolder => DefaultFolderForTests ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Tests: never the real Downloads.</summary>
    internal static string? DefaultFolderForTests { get; set; }

    /// <summary>Where files of another computer's clipboard wait (pasted from there).</summary>
    public static string ClipboardFolder => Path.Combine(AppPaths.TempDirectory, "clipboard");

    /// <summary>The queue, newest first.</summary>
    public static IReadOnlyList<TransferInfo> List()
    {
        lock (QueueGate)
        {
            return Queue.OrderByDescending(transfer => transfer.StartedAt).ToList();
        }
    }

    public static TransferInfo? Get(Guid id)
    {
        lock (QueueGate)
        {
            return Queue.FirstOrDefault(transfer => transfer.Id == id);
        }
    }

    /// <summary>Stops a transfer that waits or runs (both sides see it end).</summary>
    public static void Cancel(Guid id)
    {
        if (Running.TryGetValue(id, out var stop))
        {
            stop.Cancel();
        }
    }

    /// <summary>Takes the finished transfers off the list (the files stay where they are).</summary>
    public static void ClearFinished()
    {
        lock (QueueGate)
        {
            Queue.RemoveAll(transfer => transfer.IsFinished);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Shows what a transfer brought (or sent) selected in its folder; false: it is no longer there.</summary>
    public static bool Reveal(Guid id)
    {
        if (Get(id) is not { } transfer)
        {
            return false;
        }

        var path = transfer.Paths.FirstOrDefault(path => File.Exists(path) || Directory.Exists(path));
        if (path is null && transfer.Folder is { } folder && Directory.Exists(folder))
        {
            Platform.FileSystemActions.Open(folder);
            return true;
        }

        if (path is null)
        {
            return false;
        }

        Platform.FileSystemActions.Reveal(path);
        return true;
    }

    /// <summary>The queue the snapshots and tests show.</summary>
    internal static void Seed(IEnumerable<TransferInfo> transfers)
    {
        lock (QueueGate)
        {
            Queue.Clear();
            Queue.AddRange(transfers);
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    // ---- The computer the files are on ----------------------------------------------------------------------------------

    /// <summary>
    /// Offers files and folders to <paramref name="recipient"/> (null: nothing to offer – no file exists, too many, or more bytes than
    /// <paramref name="maxBytes"/>). Reads the sizes (a folder with everything in it).
    /// </summary>
    public static OfferSummary? Offer(IReadOnlyList<string> paths, TransferKind kind, Guid recipient, long maxBytes = long.MaxValue)
    {
        var existing = paths.Where(path => path.Length > 0 && (File.Exists(path) || Directory.Exists(path)))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (existing.Count == 0)
        {
            return null;
        }

        var files = 0;
        long bytes = 0;
        var entries = 0;
        foreach (var entry in Walk(existing))
        {
            if (++entries > MaxEntries)
            {
                Log.Warning($"An offer of more than {MaxEntries} files and folders is not made");
                return null;
            }

            if (!entry.IsDirectory)
            {
                files++;
                bytes += entry.Size;
            }
        }

        if (bytes > maxBytes)
        {
            return null;
        }

        Forget();
        var offer = new FileOffer(Guid.NewGuid(), existing, kind, files, bytes, Path.GetFileName(existing[0]), AppClock.UtcNow + OfferLifetime);
        offer.Recipients.Add(recipient);
        Offers[offer.Id] = offer;
        return new OfferSummary(offer.Id, offer.FileCount, offer.TotalBytes, offer.Title);
    }

    /// <summary>The mouse went on with the files to another computer: it may fetch them, too.</summary>
    public static void Allow(Guid offerId, Guid recipient)
    {
        if (Offers.TryGetValue(offerId, out var offer))
        {
            lock (offer.Recipients)
            {
                offer.Recipients.Add(recipient);
            }
        }
    }

    /// <summary>The files are no longer offered (they came home, the clipboard changed).</summary>
    public static void Withdraw(Guid offerId) => Offers.TryRemove(offerId, out _);

    /// <summary>Whether <paramref name="computerId"/> may fetch the offer now.</summary>
    internal static bool IsOffered(Guid offerId, Guid computerId)
    {
        if (!Offers.TryGetValue(offerId, out var offer) || offer.ExpiresAt < AppClock.UtcNow)
        {
            return false;
        }

        lock (offer.Recipients)
        {
            return offer.Recipients.Contains(computerId);
        }
    }

    /// <summary>The computer that wants an offer cannot call this one: this one calls it and delivers (<see cref="MessageKind.FilesWanted"/>).</summary>
    internal static void Deliver(PeerInfo peer, Guid offerId)
    {
        if (!IsOffered(offerId, peer.ComputerId) || !Offers.TryGetValue(offerId, out var offer))
        {
            Log.Info($"{peer.Name} asked for files that are not offered to it");
            return;
        }

        BackgroundWork.Run(async () =>
        {
            FrameStream? frames = null;
            TcpClient? client = null;
            try
            {
                (frames, client) = await GlideEngine.DialTransferAsync(peer, TransferPurpose.Deliver, CancellationToken.None);
                await frames.WriteJsonAsync(new TransferRequest(offerId), CancellationToken.None);
                await SendAsync(frames, offer, peer);
            }
            catch (Exception exception) when (IsTransferError(exception))
            {
                Log.Warning($"Delivering files to {peer.Name}: {exception.Message}");
            }
            finally
            {
                frames?.Dispose();
                client?.Dispose();
            }
        });
    }

    // ---- The computer the files go to --------------------------------------------------------------------------------------

    /// <summary>
    /// Fetches an offer of <paramref name="owner"/> into <paramref name="folder"/> (in the background; the queue shows it).
    /// <paramref name="onDone"/> gets what arrived at the top of the folder (a clipboard puts it there).
    /// </summary>
    public static Guid Fetch(PeerInfo owner, IncomingOffer offer, string folder, Action<TransferInfo>? onDone = null)
    {
        var transfer = new TransferInfo(Guid.NewGuid(), TransferDirection.Download, offer.Kind, owner.ComputerId, owner.Name, offer.Title, offer.FileCount,
            offer.TotalBytes, 0, TransferState.Waiting, folder, null, AppClock.UtcNow, null, []);
        Add(transfer);
        var stop = new CancellationTokenSource();
        Running[transfer.Id] = stop;
        BackgroundWork.Run(async () =>
        {
            FrameStream? frames = null;
            TcpClient? client = null;
            try
            {
                try
                {
                    (frames, client) = await GlideEngine.DialTransferAsync(owner, TransferPurpose.Fetch, stop.Token);
                    await frames.WriteJsonAsync(new TransferRequest(offer.OfferId), stop.Token);
                }
                catch (Exception exception) when (exception is SocketException or IOException or TimeoutException && !stop.IsCancellationRequested)
                {
                    // the link goes only one way: the owner calls and delivers
                    Log.Info($"{owner.Name} cannot be called for files ({exception.Message}): it delivers them");
                    (frames, client) = await AwaitDeliveryAsync(owner, offer.OfferId, stop.Token);
                }

                var arrived = await ReceiveAsync(frames, transfer.Id, folder, stop.Token);
                var done = Update(transfer.Id, current => current with
                {
                    State = TransferState.Done, DoneBytes = current.TotalBytes, Paths = arrived, EndedAt = AppClock.UtcNow,
                });
                Log.Info($"{arrived.Count} items from {owner.Name} arrived ({Describe(transfer)})");
                if (done is not null)
                {
                    onDone?.Invoke(done);
                }
            }
            catch (Exception exception) when (IsTransferError(exception))
            {
                var canceled = stop.IsCancellationRequested;
                Update(transfer.Id, current => current with
                {
                    State = canceled ? TransferState.Canceled : TransferState.Failed,
                    Message = canceled ? T("Abgebrochen.", "Canceled.") : Reason(exception, owner.Name),
                    EndedAt = AppClock.UtcNow,
                });
                Log.Warning($"Files from {owner.Name}: {(canceled ? "canceled" : exception.Message)}");
            }
            finally
            {
                Running.TryRemove(transfer.Id, out _);
                frames?.Dispose();
                client?.Dispose();
                stop.Dispose();
                if (Get(transfer.Id) is { } ended)
                {
                    Finished?.Invoke(null, ended);
                }
            }
        });
        return transfer.Id;
    }

    /// <summary>A new folder of the clipboard (the files of one offer); folders of the clipboard older than a day go.</summary>
    public static string NewClipboardFolder()
    {
        try
        {
            if (Directory.Exists(ClipboardFolder))
            {
                foreach (var old in new DirectoryInfo(ClipboardFolder).EnumerateDirectories().Where(folder => folder.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
                {
                    old.Delete(recursive: true);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Old clipboard files: {exception.Message}");
        }

        var folder = Path.Combine(ClipboardFolder, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        return folder;
    }

    // ---- Connections of their own ------------------------------------------------------------------------------------------

    /// <summary>A computer called for a transfer (its handshake is done): sends the offer it fetches, or takes the delivery it was asked for.</summary>
    internal static async Task ServeAsync(PeerInfo peer, FrameStream frames, TcpClient client)
    {
        var handedOver = false;
        try
        {
            using var timeout = new CancellationTokenSource(Silence);
            var request = await frames.ReadJsonAsync<TransferRequest>(timeout.Token);
            if (peer.Purpose == TransferPurpose.Deliver)
            {
                if (Awaited.TryRemove(request.OfferId, out var delivery) && delivery.ComputerId == peer.ComputerId)
                {
                    handedOver = delivery.Arrived.TrySetResult((frames, client));
                }
                else
                {
                    Log.Info($"{peer.Name} delivered files nobody asked for: refused");
                }

                return;
            }

            if (!IsOffered(request.OfferId, peer.ComputerId) || !Offers.TryGetValue(request.OfferId, out var offer))
            {
                await frames.WriteJsonAsync(new TransferSummary(false, "Die Dateien werden nicht mehr angeboten – bitte noch einmal ziehen.", 0, 0), CancellationToken.None);
                return;
            }

            await SendAsync(frames, offer, peer);
        }
        catch (Exception exception) when (IsTransferError(exception))
        {
            Log.Warning($"Transfer with {peer.Name}: {exception.Message}");
        }
        finally
        {
            if (!handedOver)
            {
                frames.Dispose();
                client.Dispose();
            }
        }
    }

    private static async Task<(FrameStream Frames, TcpClient Client)> AwaitDeliveryAsync(PeerInfo owner, Guid offerId, CancellationToken token)
    {
        var delivery = new Delivery(owner.ComputerId, new TaskCompletionSource<(FrameStream, TcpClient)>(TaskCreationOptions.RunContinuationsAsynchronously));
        Awaited[offerId] = delivery;
        try
        {
            if (!GlideEngine.SendMessage(owner.ComputerId, GlideMessage.Wanted(offerId)))
            {
                throw new GlideConnectionException(F("„{0}“ ist nicht mehr verbunden.", "“{0}” is no longer connected.", owner.Name));
            }

            return await delivery.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
        }
        finally
        {
            Awaited.TryRemove(offerId, out _);
        }
    }

    // ---- The stream ---------------------------------------------------------------------------------------------------------

    private static async Task SendAsync(FrameStream frames, FileOffer offer, PeerInfo peer)
    {
        var entries = Walk(offer.Paths).ToList();
        var total = entries.Where(entry => !entry.IsDirectory).Sum(entry => entry.Size);
        var count = entries.Count(entry => !entry.IsDirectory);
        var transfer = new TransferInfo(Guid.NewGuid(), TransferDirection.Upload, offer.Kind, peer.ComputerId, peer.Name, offer.Title, count, total, 0,
            TransferState.Running, null, null, AppClock.UtcNow, null, offer.Paths);
        Add(transfer);
        var stop = new CancellationTokenSource();
        Running[transfer.Id] = stop;
        try
        {
            await frames.WriteJsonAsync(new TransferSummary(true, "", count, total), stop.Token);
            long sent = 0;
            var buffer = new byte[ChunkSize];
            var reported = Environment.TickCount64;
            foreach (var entry in entries)
            {
                if (entry.IsDirectory)
                {
                    await frames.WriteJsonAsync(new TransferEntry(entry.RelativePath, 0, Directory: true), stop.Token);
                    continue;
                }

                await using var file = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ChunkSize, useAsync: true);
                var size = file.Length;
                await frames.WriteJsonAsync(new TransferEntry(entry.RelativePath, size), stop.Token);
                var left = size;
                while (left > 0)
                {
                    var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop.Token);
                    if (read == 0)
                    {
                        throw new IOException(F("„{0}“ wurde beim Lesen kürzer.", "“{0}” got shorter while it was read.", Path.GetFileName(entry.FullPath)));
                    }

                    await frames.WriteAsync(read == buffer.Length ? buffer : buffer[..read], stop.Token);
                    left -= read;
                    sent += read;
                    if (Environment.TickCount64 - reported > 200)
                    {
                        reported = Environment.TickCount64;
                        var progress = sent;
                        Update(transfer.Id, current => current with { DoneBytes = progress });
                    }
                }
            }

            await frames.WriteJsonAsync(new TransferEntry(null, 0, End: true), stop.Token);
            Update(transfer.Id, current => current with { State = TransferState.Done, DoneBytes = current.TotalBytes, EndedAt = AppClock.UtcNow });
            Log.Info($"{count} files went to {peer.Name} ({Describe(transfer)})");
        }
        catch (Exception exception) when (IsTransferError(exception))
        {
            var canceled = stop.IsCancellationRequested;
            Update(transfer.Id, current => current with
            {
                State = canceled ? TransferState.Canceled : TransferState.Failed,
                Message = canceled ? T("Abgebrochen.", "Canceled.") : Reason(exception, peer.Name),
                EndedAt = AppClock.UtcNow,
            });
            if (!canceled)
            {
                throw;
            }
        }
        finally
        {
            Running.TryRemove(transfer.Id, out _);
            stop.Dispose();
            if (Get(transfer.Id) is { } ended)
            {
                Finished?.Invoke(null, ended);
            }
        }
    }

    /// <summary>Reads the stream into <paramref name="folder"/>; returns what arrived at its top (files and folders).</summary>
    private static async Task<IReadOnlyList<string>> ReceiveAsync(FrameStream frames, Guid transferId, string folder, CancellationToken token)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var closeOnCancel = token.Register(frames.Dispose);
        silence.CancelAfter(Silence);
        var summary = await frames.ReadJsonAsync<TransferSummary>(silence.Token);
        if (!summary.Ok)
        {
            throw new GlideConnectionException(summary.Message.Length > 0 ? summary.Message : T("Die Gegenseite hat die Dateien nicht geschickt.", "The other computer did not send the files."));
        }

        Update(transferId, current => current with { State = TransferState.Running, FileCount = summary.Count, TotalBytes = summary.Size });
        Directory.CreateDirectory(folder);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var tops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var arrived = new List<string>();
        long received = 0;
        var reported = Environment.TickCount64;
        var entries = 0;
        while (true)
        {
            silence.CancelAfter(Silence);
            var entry = await frames.ReadJsonAsync<TransferEntry>(silence.Token);
            if (entry.End)
            {
                return arrived;
            }

            if (++entries > MaxEntries || entry.Size < 0)
            {
                throw new GlideConnectionException(T("Die Gegenseite schickt mehr als angekündigt.", "The other computer is sending more than it announced."));
            }

            var target = Target(root, entry.Path, tops, arrived);
            if (entry.Directory)
            {
                if (target is not null)
                {
                    Directory.CreateDirectory(target);
                }

                continue;
            }

            // a name that cannot be used here: its bytes are read and dropped
            var part = target is null ? null : target + PartExtension;
            if (target is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            }

            var file = part is null ? null : new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, ChunkSize, useAsync: true);
            try
            {
                var left = entry.Size;
                while (left > 0)
                {
                    silence.CancelAfter(Silence);
                    var chunk = await frames.ReadAsync(silence.Token);
                    if (chunk.Length == 0 || chunk.Length > left)
                    {
                        throw new GlideConnectionException(T("Die Gegenseite schickt mehr als angekündigt.", "The other computer is sending more than it announced."));
                    }

                    if (file is not null)
                    {
                        await file.WriteAsync(chunk, token);
                    }

                    left -= chunk.Length;
                    received += chunk.Length;
                    if (Environment.TickCount64 - reported > 200)
                    {
                        reported = Environment.TickCount64;
                        var progress = received;
                        Update(transferId, current => current with { DoneBytes = progress });
                    }
                }

                if (file is not null)
                {
                    await file.DisposeAsync();
                    file = null;
                    File.Move(part!, File.Exists(target!) ? Unique(target!) : target!);
                }
            }
            catch
            {
                if (file is not null)
                {
                    await file.DisposeAsync();
                }

                if (part is not null)
                {
                    TryDelete(part);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// Where an entry lands below <paramref name="root"/> (null: a name that cannot be used – its bytes are dropped). The first part of a path
    /// is a file or folder that was dragged: a name that is taken here gets " (2)", once per transfer.
    /// </summary>
    internal static string? Target(string root, string? path, Dictionary<string, string> tops, List<string> arrived)
    {
        var parts = (path ?? "").Split('/', '\\').Select(SafeName).ToList();
        if (parts.Count == 0 || parts.Any(part => part is null))
        {
            return null;
        }

        var first = parts[0]!;
        if (!tops.TryGetValue(first, out var top))
        {
            top = Path.GetFileName(Unique(Path.Combine(root, first)));
            tops[first] = top;
            arrived.Add(Path.Combine(root, top));
        }

        var target = Path.GetFullPath(Path.Combine([root, top, .. parts.Skip(1).Select(part => part!)]));
        return target.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? target : null;
    }

    /// <summary>A name of a file or folder that can be used here (null: none – empty, "." or "..").</summary>
    internal static string? SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '|', '?', '*', '\\', '/']).ToHashSet();
        var safe = new string([.. name.Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character)]).Trim();
        if (OperatingSystem.IsWindows())
        {
            safe = safe.TrimEnd('.', ' ');
            var stem = Path.GetFileNameWithoutExtension(safe).ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3])))
            {
                safe = "_" + safe;
            }
        }

        if (safe.Length == 0 || safe is "." or "..")
        {
            return null;
        }

        return safe.Length > 200 ? safe[..200] : safe;
    }

    /// <summary>"Bericht.pdf" when free, else "Bericht (2).pdf", "Bericht (3).pdf" …</summary>
    internal static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path) && !File.Exists(path + PartExtension))
        {
            return path;
        }

        var folder = Path.GetDirectoryName(path) ?? "";
        var isFolder = Directory.Exists(path);
        var stem = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var extension = isFolder ? "" : Path.GetExtension(path);
        for (var number = 2; ; number++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({number}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && !File.Exists(candidate + PartExtension))
            {
                return candidate;
            }
        }
    }

    /// <summary>Every file and folder of an offer: the dragged ones and – for a folder – everything in it (links to folders are not followed).</summary>
    private static IEnumerable<WalkEntry> Walk(IReadOnlyList<string> paths)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            if (File.Exists(path))
            {
                yield return new WalkEntry(path, name, false, new FileInfo(path).Length);
                continue;
            }

            if (!Directory.Exists(path))
            {
                continue;
            }

            yield return new WalkEntry(path, name, true, 0);
            var pending = new Stack<(string Full, string Relative)>();
            pending.Push((path, name));
            while (pending.Count > 0)
            {
                var (full, relative) = pending.Pop();
                IEnumerable<FileSystemInfo> children;
                try
                {
                    children = new DirectoryInfo(full).EnumerateFileSystemInfos("*", options).ToList();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var child in children)
                {
                    var childRelative = $"{relative}/{child.Name}";
                    if (child is DirectoryInfo directory)
                    {
                        yield return new WalkEntry(directory.FullName, childRelative, true, 0);
                        if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            pending.Push((directory.FullName, childRelative));
                        }
                    }
                    else if (child is FileInfo file)
                    {
                        yield return new WalkEntry(file.FullName, childRelative, false, file.Length);
                    }
                }
            }
        }
    }

    // ---- The queue -----------------------------------------------------------------------------------------------------------

    private static void Add(TransferInfo transfer)
    {
        lock (QueueGate)
        {
            Queue.Add(transfer);
            // the list keeps the last 200
            if (Queue.Count > 200 && Queue.FirstOrDefault(entry => entry.IsFinished) is { } oldest)
            {
                Queue.Remove(oldest);
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static TransferInfo? Update(Guid id, Func<TransferInfo, TransferInfo> change)
    {
        TransferInfo? changed = null;
        lock (QueueGate)
        {
            var index = Queue.FindIndex(transfer => transfer.Id == id);
            if (index >= 0)
            {
                changed = Queue[index] = change(Queue[index]);
            }
        }

        Changed?.Invoke(null, EventArgs.Empty);
        return changed;
    }

    /// <summary>Old offers go.</summary>
    private static void Forget()
    {
        var now = AppClock.UtcNow;
        foreach (var (id, offer) in Offers)
        {
            if (offer.ExpiresAt < now)
            {
                Offers.TryRemove(id, out _);
            }
        }
    }

    private static bool IsTransferError(Exception exception) => exception is IOException or SocketException or UnauthorizedAccessException or TimeoutException
        or OperationCanceledException or ObjectDisposedException or GlideConnectionException or EndOfStreamException or InvalidOperationException;

    private static string Reason(Exception exception, string computer) => exception switch
    {
        GlideConnectionException glide => glide.Message,
        UnauthorizedAccessException => T("Keine Berechtigung, die Dateien dort abzulegen oder zu lesen.", "No permission to put the files there or to read them."),
        TimeoutException or OperationCanceledException => F("„{0}“ antwortet nicht mehr.", "“{0}” is not answering anymore.", computer),
        SocketException or EndOfStreamException => F("Die Verbindung zu „{0}“ wurde unterbrochen.", "The connection to “{0}” was interrupted.", computer),
        IOException io => io.Message,
        _ => exception.Message,
    };

    private static string Describe(TransferInfo transfer) => $"{transfer.TotalBytes:N0} bytes, {transfer.Kind}";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record FileOffer(Guid Id, IReadOnlyList<string> Paths, TransferKind Kind, int FileCount, long TotalBytes, string Title, DateTimeOffset ExpiresAt)
    {
        public HashSet<Guid> Recipients { get; } = [];
    }

    private sealed record Delivery(Guid ComputerId, TaskCompletionSource<(FrameStream, TcpClient)> Arrived);

    private sealed record WalkEntry(string FullPath, string RelativePath, bool IsDirectory, long Size);
}

/// <summary>The first frame of a transfer connection, from the caller: which offer.</summary>
public sealed record TransferRequest(Guid OfferId);

/// <summary>The first frame the owner of an offer sends: whether it sends it, how many files, how many bytes.</summary>
public sealed record TransferSummary(bool Ok, string Message, int Count, long Size);

/// <summary>One file or folder of a transfer (its bytes follow), or the end.</summary>
public sealed record TransferEntry(string? Path, long Size, bool Directory = false, bool End = false);
