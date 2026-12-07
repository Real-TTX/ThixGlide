using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ThixGlide.Core.Business;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Tests;

/// <summary>
/// Files between computers: the messages of an offer, names made safe, and the engine against a second computer over TCP (the test is the "Mac"
/// with its own key and – for fetching from it – its own listener): files carried in and let go here land in the folder under the pointer, files
/// dragged to the edge here go along and are fetched there, the clipboard brings an image and copied files once, a stranger gets nothing.
/// </summary>
public sealed class TransferTests : IDisposable
{
    private static readonly Guid MacId = Guid.Parse("7b0c3e2a-1111-4222-8333-944455566677");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TestData _data = new();

    public void Dispose()
    {
        GlideEngine.Clipboard = null;
        _data.Dispose();
    }

    [Fact]
    public void An_offer_travels_as_it_was_sent_and_a_broken_one_is_skipped()
    {
        var id = Guid.NewGuid();
        var decoded = GlideMessage.Decode(GlideMessage.OfferOf(MessageKind.Files, id, 3, 12_345_678_901, "Bericht – März.pdf").Encode())!.Value;
        Assert.Equal((MessageKind.Files, id, 3, 12_345_678_901L, "Bericht – März.pdf"), (decoded.Kind, decoded.Offer, decoded.X, decoded.Size, decoded.Text));
        Assert.Equal(id, GlideMessage.Decode(GlideMessage.Wanted(id).Encode())!.Value.Offer);
        Assert.Null(GlideMessage.Decode(GlideMessage.OfferOf(MessageKind.ClipboardImage, id, 1, 10, "").Encode().AsSpan(0, 20)));
        Assert.Equal(260, GlideMessage.OfferOf(MessageKind.Files, id, 1, 1, new string('x', 1000)).Text!.Length);
    }

    [Fact]
    public void Names_that_arrive_are_made_safe_and_never_leave_their_folder()
    {
        var root = Path.Combine(_data.Folder, "Ziel") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Bericht.pdf"), "alt");
        var tops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var arrived = new List<string>();

        Assert.Equal(Path.Combine(root, "Bericht (2).pdf"), TransferService.Target(root, "Bericht.pdf", tops, arrived));
        Assert.Equal(Path.Combine(root, "Fotos", "Urlaub", "a.jpg"), TransferService.Target(root, "Fotos/Urlaub/a.jpg", tops, arrived));
        Assert.Equal(Path.Combine(root, "Fotos", "b.jpg"), TransferService.Target(root, "Fotos\\b.jpg", tops, arrived));
        Assert.Null(TransferService.Target(root, "../böse.txt", tops, arrived));
        Assert.Null(TransferService.Target(root, "Fotos/../../böse.txt", tops, arrived));
        Assert.Null(TransferService.Target(root, "", tops, arrived));
        Assert.Equal([Path.Combine(root, "Bericht (2).pdf"), Path.Combine(root, "Fotos")], arrived);

        Assert.Equal("a_b_c_.txt", TransferService.SafeName("a:b|c?.txt"));
        Assert.Null(TransferService.SafeName(".."));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("_CON.txt", TransferService.SafeName("CON.txt"));
            Assert.Equal("Notiz", TransferService.SafeName("Notiz. "));
        }
    }

    [Fact]
    public async Task Files_the_Mac_carries_over_are_fetched_when_let_go_here_into_the_folder_under_the_pointer()
    {
        var port = FreePort();
        var macPort = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        var drag = new RecordingDrag();
        var clipboard = new MemoryClipboard();
        GlideEngine.Drag = drag;
        GlideEngine.Clipboard = clipboard;
        var desktop = Path.Combine(_data.Folder, "Desktop");
        Directory.CreateDirectory(desktop);
        File.WriteAllText(Path.Combine(desktop, "Bericht.pdf"), "alt");

        using var mac = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dragged = Guid.NewGuid();
        var copied = Guid.NewGuid();
        var report = RandomNumberGenerator.GetBytes(TransferService.ChunkSize * 2 + 123);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var server = new MacServer(macPort, mac, new()
        {
            [dragged] = [("Bericht.pdf", report), ("Fotos", null), ("Fotos/a.jpg", [1, 2, 3]), ("../böse.txt", [6, 6, 6])],
            [copied] = [("Zwischenablage.png", png)],
        });
        try
        {
            GlideEngine.Start();
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, mac, code, macPort);
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // the Mac sends its mouse, carrying files: the badge goes along with the pointer here
            await SendAsync(frames, GlideMessage.Enter(ScreenEdge.Right, 0.5));
            await SendAsync(frames, GlideMessage.OfferOf(MessageKind.Files, dragged, 3, report.Length + 6, "Bericht.pdf"));
            await WaitForAsync(() => drag.CarriedTexts.Any(text => text?.Contains("von Mac") == true));
            await SendAsync(frames, GlideMessage.Move(-100, 0));
            await WaitForAsync(() => drag.CarriedTexts.Count >= 2);

            // let go here: fetched from the Mac into the folder under the pointer (the desktop), a taken name gets " (2)", "../" goes nowhere
            await SendAsync(frames, GlideMessage.Click(PointerButton.Left, false));
            await WaitForAsync(() => TransferService.List().Any(transfer => transfer.IsFinished));
            var transfer = TransferService.List().Single();
            Assert.Equal(TransferState.Done, transfer.State);
            Assert.Equal((TransferDirection.Download, TransferKind.Drop, desktop, "Mac"), (transfer.Direction, transfer.Kind, transfer.Folder, transfer.ComputerName));
            Assert.Equal([Path.Combine(desktop, "Bericht (2).pdf"), Path.Combine(desktop, "Fotos")], transfer.Paths);
            Assert.Equal(report, File.ReadAllBytes(Path.Combine(desktop, "Bericht (2).pdf")));
            Assert.Equal("alt", File.ReadAllText(Path.Combine(desktop, "Bericht.pdf")));
            Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(desktop, "Fotos", "a.jpg")));
            Assert.False(File.Exists(Path.Combine(_data.Folder, "böse.txt")));
            Assert.Empty(Directory.GetFiles(desktop, "*" + TransferService.PartExtension, SearchOption.AllDirectories));
            Assert.Null(drag.CarriedTexts.Last()); // the badge is gone
            Assert.Contains("button Left up", _data.Input.Typed);

            // an image on the Mac's clipboard: fetched at once and put on the clipboard here
            await SendAsync(frames, GlideMessage.OfferOf(MessageKind.ClipboardImage, copied, 1, png.Length, "Zwischenablage.png"));
            await WaitForAsync(() => clipboard.Image is not null);
            Assert.Equal(png, File.ReadAllBytes(clipboard.Image!));
            Assert.StartsWith(TransferService.ClipboardFolder, clipboard.Image);

            // the mouse goes home: what came from the Mac is not sent back – the next word is the Enter of the next glide
            await SendAsync(frames, GlideMessage.Simple(MessageKind.Release));
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local);
            _data.Input.Sink!.OnLocalMove(1700, 300, -100, 0);
            _data.Input.Sink.OnLocalMove(1919, 300, 219, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            Assert.Equal(2, server.Requests);
            frames.Dispose();
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task Files_dragged_to_the_edge_go_along_with_the_mouse_and_the_Mac_fetches_them_when_let_go_there()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        var source = Path.Combine(_data.Folder, "Quelle");
        Directory.CreateDirectory(Path.Combine(source, "Bilder", "Leer"));
        var plan = Path.Combine(source, "Plan.txt");
        File.WriteAllText(plan, "Grundriss");
        var picture = RandomNumberGenerator.GetBytes(300_000);
        File.WriteAllBytes(Path.Combine(source, "Bilder", "b.png"), picture);
        var drag = new RecordingDrag { Files = [plan, Path.Combine(source, "Bilder")] };
        GlideEngine.Drag = drag;

        using var mac = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            GlideEngine.Start();
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, mac, code, FreePort());
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // the left button down here, the pointer presses against the edge with the Mac: the catcher says which files, they go along
            _data.Input.MovePointer(1919, 540);
            _data.Input.Sink!.OnLocalButton(PointerButton.Left, true);
            _data.Input.Sink.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            var offer = await NextAsync(frames);
            Assert.Equal((MessageKind.Files, 2, "Grundriss".Length + (long)picture.Length, "Plan.txt"), (offer.Kind, offer.X, offer.Size, offer.Text));
            Assert.Equal(GlideMode.Sending, GlideEngine.Status.Mode);
            Assert.Contains("Mac", drag.Held);

            // let go on the Mac: the button goes there, the drag here lands on the catcher (a button up of this computer)
            _data.Input.Sink.OnCapturedButton(PointerButton.Left, false);
            Assert.Equal(GlideMessage.Click(PointerButton.Left, false), await NextAsync(frames));
            await WaitForAsync(() => drag.Finished && _data.Input.Typed.Contains("button Left up"));

            // the Mac fetches them over a connection of its own: the files, the folder, the empty folder
            var (summary, entries) = await FetchAsync(port, mac, offer.Offer);
            Assert.True(summary.Ok);
            Assert.Equal((2, "Grundriss".Length + (long)picture.Length), (summary.Count, summary.Size));
            Assert.Equal(["Bilder", "Bilder/Leer", "Bilder/b.png", "Plan.txt"], entries.Select(entry => entry.Path).Order(StringComparer.Ordinal).ToList());
            Assert.Equal(picture, entries.Single(entry => entry.Path == "Bilder/b.png").Bytes);
            Assert.Equal("Grundriss"u8.ToArray(), entries.Single(entry => entry.Path == "Plan.txt").Bytes);
            Assert.Null(entries.Single(entry => entry.Path == "Bilder/Leer").Bytes);
            await WaitForAsync(() => TransferService.List().Any(transfer => transfer is { Direction: TransferDirection.Upload, State: TransferState.Done }));

            // what was not offered to it: nothing
            var (refused, nothing) = await FetchAsync(port, mac, Guid.NewGuid());
            Assert.False(refused.Ok);
            Assert.Empty(nothing);

            // a computer nobody paired cannot even connect for files (and is never asked about)
            using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var exception = await Assert.ThrowsAsync<GlideConnectionException>(() => FetchAsync(port, stranger, offer.Offer, Guid.NewGuid()));
            Assert.True(exception.IsRefused);
            Assert.Empty(PairingService.PendingRequests);
            frames.Dispose();
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    [Fact]
    public async Task Copied_files_go_along_with_the_clipboard_once_per_copy()
    {
        var port = FreePort();
        SettingsService.Update(settings => settings with { Port = port, IsDiscoveryEnabled = false, CornerSize = 0 });
        var file = Path.Combine(_data.Folder, "Angebot.docx");
        File.WriteAllBytes(file, [1, 2, 3, 4]);
        var clipboard = new MemoryClipboard { Files = [file], Text = "Angebot.docx" };
        GlideEngine.Clipboard = clipboard;

        using var mac = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            GlideEngine.Start();
            var (code, _) = PairingService.StartCode();
            var frames = await CallEngineAsync(port, mac, code, FreePort());
            await WaitForAsync(() => GlideEngine.Status.Links.Count == 1);

            // copied files win over the name the system put next to them as text
            _data.Input.Sink!.OnLocalMove(1919, 540, 4, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            var offer = await NextAsync(frames);
            Assert.Equal((MessageKind.ClipboardFiles, 1, 4L, "Angebot.docx"), (offer.Kind, offer.X, offer.Size, offer.Text));
            var (_, entries) = await FetchAsync(port, mac, offer.Offer);
            Assert.Equal([1, 2, 3, 4], entries.Single().Bytes);

            // home and over again, the clipboard unchanged: not again
            await SendAsync(frames, GlideMessage.Leave(ScreenEdge.Left, 0.5));
            Assert.Equal(MessageKind.Release, (await NextAsync(frames)).Kind);
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local);
            _data.Input.Sink.OnLocalMove(1700, 300, -100, 0);
            _data.Input.Sink.OnLocalMove(1919, 300, 219, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            await SendAsync(frames, GlideMessage.Leave(ScreenEdge.Left, 0.5));
            Assert.Equal(MessageKind.Release, (await NextAsync(frames)).Kind);

            // copied again: they go again
            clipboard.Touch();
            await WaitForAsync(() => GlideEngine.Status.Mode == GlideMode.Local);
            _data.Input.Sink.OnLocalMove(1700, 300, -100, 0);
            _data.Input.Sink.OnLocalMove(1919, 300, 219, 0);
            Assert.Equal(MessageKind.Enter, (await NextAsync(frames)).Kind);
            Assert.Equal(MessageKind.ClipboardFiles, (await NextAsync(frames)).Kind);
            frames.Dispose();
        }
        finally
        {
            GlideEngine.Stop();
        }
    }

    // ---- The Mac ---------------------------------------------------------------------------------------------------------

    private static Hello MacHello(ECDsa key, int ownPort, Guid? computerId = null) => new()
    {
        ComputerId = computerId ?? MacId, Name = "Mac", Platform = ComputerPlatform.MacOS, PublicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Port = ownPort,
    };

    private static Func<byte[], byte[]> Sign(ECDsa key) => data => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>The test as the Mac calls the engine of this computer (the Mac listens on <paramref name="ownPort"/>).</summary>
    private static async Task<FrameStream> CallEngineAsync(int port, ECDsa key, string? code, int ownPort)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var frames = new FrameStream(client.GetStream());
        try
        {
            await GlideHandshake.CallAsync(frames, MacHello(key, ownPort), "127.0.0.1", code, null, CancellationToken.None, Sign(key));
            return frames;
        }
        catch
        {
            frames.Dispose();
            throw;
        }
    }

    /// <summary>The Mac fetches an offer of this computer over a connection of its own.</summary>
    private static async Task<(TransferSummary Summary, List<(string Path, byte[]? Bytes)> Entries)> FetchAsync(int port, ECDsa key, Guid offer, Guid? computerId = null)
    {
        using var timeout = new CancellationTokenSource(Patience);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var frames = new FrameStream(client.GetStream());
        await GlideHandshake.CallAsync(frames, MacHello(key, 0, computerId) with { Purpose = TransferPurpose.Fetch }, "127.0.0.1", null, null, timeout.Token, Sign(key));
        await frames.WriteJsonAsync(new TransferRequest(offer), timeout.Token);
        var summary = await frames.ReadJsonAsync<TransferSummary>(timeout.Token);
        var entries = new List<(string Path, byte[]? Bytes)>();
        while (summary.Ok)
        {
            var entry = await frames.ReadJsonAsync<TransferEntry>(timeout.Token);
            if (entry.End)
            {
                break;
            }

            if (entry.Directory)
            {
                entries.Add((entry.Path!, null));
                continue;
            }

            using var bytes = new MemoryStream();
            while (bytes.Length < entry.Size)
            {
                bytes.Write(await frames.ReadAsync(timeout.Token));
            }

            entries.Add((entry.Path!, bytes.ToArray()));
        }

        return (summary, entries);
    }

    /// <summary>The Mac's listener: it answers the engine's calls for files and sends what it offered.</summary>
    private sealed class MacServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private int _requests;

        public MacServer(int port, ECDsa key, Dictionary<Guid, List<(string Path, byte[]? Bytes)>> offers)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
                    {
                        return;
                    }

                    _ = Task.Run(() => ServeAsync(client, key, offers));
                }
            });
        }

        public int Requests => _requests;

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }

        private async Task ServeAsync(TcpClient client, ECDsa key, Dictionary<Guid, List<(string Path, byte[]? Bytes)>> offers)
        {
            using (client)
            using (var frames = new FrameStream(client.GetStream()))
            {
                var peer = await GlideHandshake.AnswerAsync(frames, MacHello(key, 0), "127.0.0.1", _ => new CallerDecision(new Verdict(VerdictOutcome.Accepted)), _stop.Token, Sign(key));
                Assert.Equal(TransferPurpose.Fetch, peer.Purpose);
                var request = await frames.ReadJsonAsync<TransferRequest>(_stop.Token);
                Interlocked.Increment(ref _requests);
                var entries = offers[request.OfferId];
                await frames.WriteJsonAsync(new TransferSummary(true, "", entries.Count(entry => entry.Bytes is not null), entries.Sum(entry => entry.Bytes?.Length ?? 0)), _stop.Token);
                foreach (var (path, bytes) in entries)
                {
                    await frames.WriteJsonAsync(new TransferEntry(path, bytes?.Length ?? 0, Directory: bytes is null), _stop.Token);
                    for (var at = 0; bytes is not null && at < bytes.Length; at += TransferService.ChunkSize)
                    {
                        await frames.WriteAsync(bytes[at..Math.Min(bytes.Length, at + TransferService.ChunkSize)], _stop.Token);
                    }
                }

                await frames.WriteJsonAsync(new TransferEntry(null, 0, End: true), _stop.Token);
                await Task.Delay(200);
            }
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------------

    private static async Task SendAsync(FrameStream frames, GlideMessage message) => await frames.WriteAsync(message.Encode(), CancellationToken.None);

    /// <summary>The next message of the engine (pings skipped), at most 5 s.</summary>
    private static async Task<GlideMessage> NextAsync(FrameStream frames)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var message = GlideMessage.Decode(await frames.ReadAsync(timeout.Token));
            if (message is { Kind: not (MessageKind.Ping or MessageKind.Pong) } real)
            {
                return real;
            }
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Patience, "the engine did not get there");
            await Task.Delay(20);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>The windows of dragging, recorded: the catcher answers with <see cref="Files"/>.</summary>
    private sealed class RecordingDrag : IDragBridge
    {
        private readonly List<string?> _carried = [];

        public IReadOnlyList<string>? Files { get; init; }

        public string? Held { get; private set; }

        public bool Finished { get; private set; }

        public IReadOnlyList<string?> CarriedTexts
        {
            get
            {
                lock (_carried)
                {
                    return _carried.ToList();
                }
            }
        }

        public Task<IReadOnlyList<string>?> CatchAsync(int x, int y, string text, TimeSpan timeout) => Task.FromResult(Files);

        public void Hold(int x, int y, string text) => Held = text;

        public void Finish() => Finished = true;

        public void Hide()
        {
        }

        public void ShowCarried(string? text, int x, int y)
        {
            lock (_carried)
            {
                _carried.Add(text);
            }
        }
    }

    /// <summary>A clipboard in memory with a change count (every change counts up).</summary>
    private sealed class MemoryClipboard : IClipboardBridge
    {
        private long _changes = 1;

        public string? Text { get; set; }

        public IReadOnlyList<string>? Files { get; set; }

        public string? Image { get; private set; }

        public long ChangeCount => Interlocked.Read(ref _changes);

        public void Touch() => Interlocked.Increment(ref _changes);

        public Task<string?> GetTextAsync() => Task.FromResult(Text);

        public Task SetTextAsync(string text)
        {
            Text = text;
            Touch();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>?> GetFilesAsync() => Task.FromResult(Files);

        public Task SetFilesAsync(IReadOnlyList<string> paths)
        {
            Files = paths;
            Touch();
            return Task.CompletedTask;
        }

        public Task SetImageAsync(string pngFile)
        {
            Image = pngFile;
            Touch();
            return Task.CompletedTask;
        }
    }
}
