using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using MatCloud.Contract;
using ThixGlide.Core.Business;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Input;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide;

/// <summary>
/// "ThixGlide.exe --self-test &lt;report file&gt;": the published program checks itself – everything trimming or single-file packaging could
/// break silently: JSON of settings, sync and update manifest, SQLite and the store of computers and pairings, the key of the installation
/// (ECDSA, ECDH, HKDF, AES-GCM), a whole handshake and messages over a TCP connection to itself, the key map and the edges, the input layer of
/// the system (the screens, the hooks installed and removed – nothing typed), the protected token store, Windows shortcuts (COM), and the windows
/// of the app. It runs in a fresh temporary data folder (Program sets it), writes a report and ends with exit code 0 (all passed) or 1. CI runs
/// it on every Windows build.
/// </summary>
internal static class SelfTest
{
    public const string Argument = "--self-test";

    public static async Task<int> RunAsync(string reportPath)
    {
        // the self test checks the German texts, whatever the language of the machine
        App.ApplyLanguage(MatDesktop.MatLanguage.German);
        var report = new StringBuilder($"ThixGlide {AppInfo.Version} self test, data folder {AppPaths.DataDirectory}{Environment.NewLine}");
        var failures = 0;
        TokenStore.UseMemoryForTests(true);

        async Task Check(string name, Func<Task<string>> check)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var note = await check();
                report.AppendLine($"ok    {name} ({watch.ElapsedMilliseconds} ms){(note.Length > 0 ? " – " + note : "")}");
            }
            catch (Exception exception)
            {
                failures++;
                report.AppendLine($"FAIL  {name}: {exception}");
            }
        }

        await Check("settings (JSON)", () =>
        {
            SettingsService.Update(settings => settings with { Theme = ThemeChoice.Dark, Port = 25000, CornerSize = 12 });
            SettingsStore.Reset();
            var read = SettingsService.Get();
            Ensure(read is { Theme: ThemeChoice.Dark, Port: 25000, CornerSize: 12 }, "settings did not survive a save");
            SettingsService.Update(settings => settings with { Port = GlideProtocol.DefaultPort, CornerSize = 8 });
            return Task.FromResult("");
        });

        await Check("update manifest (JSON)", () =>
        {
            const string json = """{"version":"0.1.9-20261115","channel":"release","buildNumber":9,"setup":"ThixGlideSetup.exe","sha256":"AB","packages":{"win-x64":{"file":"ThixGlideSetup.exe","sha256":"AB"}}}""";
            var manifest = new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") }.Content
                .ReadFromJsonAsync<UpdateManifest>().GetAwaiter().GetResult();
            Ensure(manifest is { BuildNumber: 9 } && UpdateService.PackageFor(manifest, "win-x64")?.File == "ThixGlideSetup.exe", "manifest not read");
            return Task.FromResult("");
        });

        await Check("MatCloud contract (JSON)", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var item = new SyncItemDto { Collection = "computers", Key = Guid.NewGuid().ToString("D"), Data = "{\"name\":\"x\"}", UpdatedAt = now, Revision = 3 };
            var json = JsonSerializer.Serialize(new SyncChangeSet([item], 3, false), CloudContract.Json);
            var back = JsonSerializer.Deserialize<SyncChangeSet>(json, CloudContract.Json);
            Ensure(back is { Latest: 3 } && back.Items[0].Key == item.Key, "change set not read back");
            Ensure(CloudApps.Find(CloudApps.Glide)?.Name == "ThixGlide", "app id missing in the contract");
            return Task.FromResult("");
        });

        await Check("key of this computer (ECDSA, protected store)", () =>
        {
            var signature = DeviceIdentity.Sign("ThixGlide"u8);
            Ensure(DeviceIdentity.Verify(DeviceIdentity.PublicKey, "ThixGlide"u8, signature), "signature not verified");
            Ensure(!DeviceIdentity.Verify(DeviceIdentity.PublicKey, "Andere"u8, signature), "a wrong text verified");
            return Task.FromResult(DeviceIdentity.ShortFingerprint(DeviceIdentity.Fingerprint));
        });

        await Check("store (SQLite: computers, pairings) and sample data", () =>
        {
            SampleData.Create();
            Ensure(ComputerService.List().Count == 4 && PairingService.List().Count == 2, "samples missing");
            Ensure(PairingService.IsTrusted(ComputerService.Get(SampleData.MacBookId)!.Fingerprint), "the pairing of the MacBook is not trusted");
            var stored = GlideStore.ReadData(EntityKind.Computer, SampleData.MacBookId) ?? "";
            Ensure(stored.Contains("\"fingerprint\"", StringComparison.Ordinal), "computer JSON not written");
            return Task.FromResult($"{ComputerService.List().Count} computers, {PairingService.List().Count} pairings");
        });

        await Check("handshake and messages over TCP (ECDH, HKDF, AES-GCM)", async () =>
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var mine = new Hello { ComputerId = Guid.NewGuid(), Name = "Selbsttest A", PublicKey = DeviceIdentity.PublicKey, Port = port };
            var theirs = mine with { ComputerId = Guid.NewGuid(), Name = "Selbsttest B" };
            var answer = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                var frames = new FrameStream(accepted.GetStream());
                var peer = await GlideHandshake.AnswerAsync(frames, theirs, "127.0.0.1", _ => new CallerDecision(new Verdict(VerdictOutcome.Accepted)), CancellationToken.None);
                var message = GlideMessage.Decode(await frames.ReadAsync(CancellationToken.None));
                await frames.WriteAsync(GlideMessage.Press(0x04, true).Encode(), CancellationToken.None);
                return (peer, message);
            });
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var callerFrames = new FrameStream(client.GetStream());
            var (calledPeer, first, _) = await GlideHandshake.CallAsync(callerFrames, mine, "127.0.0.1", null, null, CancellationToken.None);
            await callerFrames.WriteAsync(GlideMessage.Move(12, -7).Encode(), CancellationToken.None);
            var reply = GlideMessage.Decode(await callerFrames.ReadAsync(CancellationToken.None));
            var (callerPeer, received) = await answer;
            listener.Stop();
            Ensure(first == VerdictOutcome.Accepted && calledPeer.Name == "Selbsttest B" && callerPeer.Name == "Selbsttest A", "handshake");
            Ensure(received is { Kind: MessageKind.Move, X: 12, Y: -7 } && reply is { Kind: MessageKind.Key, Key: 0x04, Down: true }, "messages");
            return GlideProtocol.ComparisonCode(new byte[32]);
        });

        await Check("moves as UDP datagrams (sealed, received, the wrong key refused)", async () =>
        {
            var sender = Guid.NewGuid();
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            using var aes = new System.Security.Cryptography.AesGcm(MoveDatagram.KeyOf(key), 16);
            using var socket = new DatagramSocket(0, Guid.NewGuid());
            var arrived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            socket.Received += (datagram, _) => arrived.TrySetResult(datagram);
            socket.Start();
            Ensure(socket.Send(MoveDatagram.Seal(aes, sender, new MoveTotal(7, 120, -45)), new IPEndPoint(IPAddress.Loopback, socket.Port)), "not sent");
            var datagram = await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(MoveDatagram.SenderOf(datagram) == sender && MoveDatagram.Open(aes, datagram) == new MoveTotal(7, 120, -45), "datagram");
            using var other = new System.Security.Cryptography.AesGcm(MoveDatagram.KeyOf(new byte[32]), 16);
            Ensure(MoveDatagram.Open(other, datagram) is null, "opened with another key");
            return $"UDP {socket.Port}";
        });

        await Check("key map and edges", () =>
        {
            Ensure(KeyMap.FromWindows(0x1E, false, 0x41) == 0x04 && KeyMap.ToMac(0x04) == 0x00 && KeyMap.FromMac(0x37) == KeyMap.LeftGui, "key map");
            var layout = new ScreenLayout([new ScreenRect(0, 0, 1920, 1080), new ScreenRect(1920, 0, 1280, 1024)]);
            Ensure(layout.EdgeAt(3199, 500) is { Edge: ScreenEdge.Right } && layout.EdgeAt(1919, 500) is null, "edges");
            return Task.FromResult("");
        });

        await Check("input of this system (screens, hooks installed and removed)", () =>
        {
            using var input = InputPlatforms.Create();
            var screens = input.Screens;
            var pointer = input.PointerPosition;
            var started = input.Start(new QuietSink());
            input.Stop();
            return Task.FromResult($"{screens.Screens.Count} screen(s) {screens.Bounds.Width}×{screens.Bounds.Height}, pointer {pointer.X},{pointer.Y}, hooks {(started ? "ok" : input.Problem)}");
        });

        if (OperatingSystem.IsWindows())
        {
            await Check("sign-in service (pipe frames, SCM, input desktop, session lock)", () =>
            {
                var frame = new byte[SecureInputProtocol.FrameLength];
                var key = new SecureInputEvent(SecureInputKind.Key, 0x1E, 0, 0, 0x0008);
                SecureInputProtocol.Write(key, frame);
                Ensure(SecureInputProtocol.TryRead(frame, out var read) && read == key, "pipe frame");
                var (state, _) = Core.Platform.Windows.SecureDesktopNative.QueryService(SecureInputService.ServiceName);
                Ensure(state >= 0, "service control manager not asked");
                var desktop = Core.Platform.Windows.SecureDesktopNative.InputDesktopName() ?? "(not this program's)";
                var locked = Core.Platform.Windows.SecureDesktopNative.IsSessionLocked(System.Diagnostics.Process.GetCurrentProcess().SessionId);
                return Task.FromResult($"service {SecureInputService.Describe(state, null).State}, input desktop {desktop}, session locked {locked?.ToString() ?? "unknown"}");
            });
        }

        await Check("install options (installer.json, arguments)", () =>
        {
            Ensure(InstallerOptions.Config is { Autostart: not null, DesktopShortcut: not null, AutomaticUpdates: not null }, "installer.json not read");
            var request = InstallerOptions.Parse([InstallerOptions.QuietArgument, "--autostart=no", "--desktop-shortcut=yes"]);
            Ensure(request is { Action: SetupAction.Install, Choices: { Autostart: false, DesktopShortcut: true } }, "arguments not read");
            return Task.FromResult("");
        });

        await Check("token store", () =>
        {
            TokenStore.UseMemoryForTests(false);
            try
            {
                var stored = TokenStore.Save("self-test", "geheim");
                Ensure(TokenStore.Read("self-test", stored) == "geheim", "token not read back");
                TokenStore.Delete("self-test");
            }
            finally
            {
                TokenStore.UseMemoryForTests(true);
            }

            return Task.FromResult("");
        });

        if (OperatingSystem.IsWindows())
        {
            await Check("shortcut (COM)", () =>
            {
                var link = Path.Combine(AppPaths.DataDirectory, "ThixGlide.lnk");
                Core.Platform.Windows.ShellLink.Write(link, App.ExecutablePath, AppPaths.DataDirectory, "Selbsttest", App.ExecutablePath);
                Ensure(File.Exists(link) && new FileInfo(link).Length > 0, "no .lnk written");
                return Task.FromResult("");
            });
        }

        await Check("files: names and the folder under the pointer", () =>
        {
            Ensure(TransferService.SafeName("a:b.txt") == "a_b.txt" && TransferService.SafeName("..") is null, "names not made safe");
            // the desktop or whatever lies at 1, 1 – the shell's window list without built-in COM must not throw in the trimmed program
            _ = Core.Platform.DropFolder.At(1, 1);
            return Task.FromResult("");
        });

        await Check("windows and bindings", async () =>
        {
            var window = new MainWindow();
            window.Show();
            await Settle();
            window.OverviewPage.StatusOverride = SampleData.Status();
            window.OverviewPage.Refresh();
            Ensure(window.OverviewPage.Arrangement.Tiles.Count == 4, "the arrangement shows no computers");
            window.ShowComputers();
            await Settle();
            Ensure(window.ComputersPage.Table.Items.Count == 4, "computers not listed");
            window.ComputersPage.ShowEdit(ComputerService.Get(SampleData.MacBookId)!);
            await Settle();
            window.ShowPairings();
            await Settle();
            Ensure(window.PairingsPage.Table.Items.Count == 2, "pairings not listed");
            window.ShowTransfers();
            await Settle();
            Ensure(window.TransfersPage.Table.Items.Count == 5, "transfers not listed");
            var catcher = new Drag.CatcherWindow { Text = "Selbsttest" };
            catcher.ShowAt(10, 10);
            await Settle();
            catcher.Close();
            window.ShowSettings(Pages.SettingsPage.SharingTab);
            await Settle();
            var dialog = new Dialogs.PairingRequestDialog(SampleData.Request());
            dialog.Show();
            await Settle();
            dialog.Close();
            window.IsExiting = true;
            window.Close();
            return "";
        });

        await File.WriteAllTextAsync(reportPath, report.AppendLine(failures == 0 ? "PASSED" : $"FAILED ({failures})").ToString());

        // The temporary data folder goes again (unless the report was written into it).
        GlideStore.Close();
        if (!Path.GetFullPath(reportPath).StartsWith(Path.GetFullPath(AppPaths.DataDirectory), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Directory.Delete(AppPaths.DataDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task Settle()
    {
        for (var round = 0; round < 10; round++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(30);
        }
    }

    /// <summary>An input sink that only listens (the hooks are installed and removed, nothing is captured).</summary>
    private sealed class QuietSink : IInputSink
    {
        public void OnLocalMove(int x, int y, int dx, int dy)
        {
        }

        public void OnLocalButton(PointerButton button, bool down)
        {
        }

        public void OnCapturedMove(int dx, int dy)
        {
        }

        public void OnCapturedButton(PointerButton button, bool down)
        {
        }

        public void OnCapturedWheel(int dx, int dy)
        {
        }

        public bool OnCapturedKey(ushort usage, bool down) => false;
    }
}
