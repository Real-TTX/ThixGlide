# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What ThixGlide is

**One mouse and keyboard for several computers** (a software KVM like Synergy / Mouse without Borders) for Windows, macOS and Linux: a desktop app
with a window and a tray / menu bar icon that runs on every computer. Move the pointer past an edge of the screen and mouse, keyboard, wheel and
the clipboard (text, an image, copied files) work on the computer next to it in the **arrangement** (a grid of computers: `Column` / `Row`; the neighbour of an
edge is the computer in the next column / row). Ctrl+Alt+Esc brings them back. Computers **pair once** – by a **request** (typed IP address;
the other computer asks its person, both show the same six-digit comparison code) or by the **pairing code** the other computer shows (six
digits, five minutes, used once, five wrong tries end it). **MatCloud** (sibling repository `../MatCloud`, app id `glide`, contract
1.20.0, the **general sync**) keeps the computers (name, addresses, port, public key + fingerprint, place, options) and the pairings the same on
every computer of the account: a computer allowed once is never asked again by any of them. Private keys never leave a computer. UI in
**German and English** (MatDesign docs/LANGUAGES.md): the system decides, the setting Sprache/Language (Allgemein) overrides it at the next start;
code, comments and identifiers English.
The sign-in at MatCloud starts with `https://matcloud.info` (`SyncService.DefaultServerUrl`) while no cloud was used yet; the address used before stays, also after signing out.

Tray-Standard (entschieden 13.12.2026): "Anwendung ins Tray minimieren" on and the autostart on (the glide runs in the
background on every computer); a settings.json without the value keeps the default (no migration).

Stack: **.NET 10**, C#. Desktop: **Avalonia 11.3** with **MatDesktop** (the desktop toolkit of MatDesign: Fluent in the colours of the tokens,
title bar, menu, tray, setup window), SQLite (Microsoft.Data.Sqlite). The app follows MatDesign's rules DESK, TRAY and SETUP. The scaffolding
(setup, updates, autostart, tray, self test, snapshots, CI) comes from ThixBar / ThixFlash.

## How it works

- **Protocol** (`Network/GlideProtocol`, `GlideConnection`): TCP 24860 (UDP 24860 the moves, UDP 24861 announces computers, `DiscoveryService`). Both send a `Hello`
  in the clear (id, name, system, the public key of the installation, a fresh ECDH P-256 key, nonce), derive two AES-256-GCM keys (HKDF salted
  with the transcript = SHA-256 of both hellos), then every frame is encrypted with a counter nonce (`FrameStream`). Both send a `Proof`: an
  ECDSA signature of the transcript (no man in the middle can swap the ECDH keys) and – with a typed pairing code – an HMAC of the transcript with
  the code; the called computer sends its code proof only after the caller proved the code. The called computer answers a `Verdict` (Accepted,
  Waiting → the person's answer, Refused). Then `GlideMessage`s (binary, a move is 9 bytes): Enter / Leave (edge + fraction), Move (dx, dy),
  Button, Wheel (120 = a notch), Key (HID usage), Clipboard (UTF-8), Release, Ping / Pong (3 s; 10 s silence ends a link), Bye, Arrangement
  (when it was changed by hand + id/column/row of every computer). `GlideLink` queues outgoing messages (the input hooks never wait for the
  network). An unknown kind is skipped (an older version ignores Arrangement). Offers of files: Files (dragged), ClipboardFiles,
  ClipboardImage (id, count, bytes, first name), FilesWanted (id). Ping / Pong carry a stamp: the round trip (`GlideLink.RoundTrip`, in the log).
  Paused (Down: paused or on again).
- **Moves as datagrams** (`Network/MoveDatagrams`: `MoveDatagram`, `DatagramSocket`; `GlideLink.SendMove`): with a computer whose Hello says
  `MoveDatagrams` (older versions get Move messages as before) a link sends the **total** of all its moves (`MoveTotal`: number, x, y – the
  number counts up) at most every 2 ms as a UDP datagram on the port of the same number (AES-256-GCM, a key derived from the key of the frames
  of that direction, the number is the nonce, id + number authenticated in the clear). Measured on the Wi-Fi of a notebook: round trips of
  2–130 ms, 0.7 % lost – on TCP every move waited behind a lost packet (the pointer stuck and jumped); a lost datagram is made up by the next
  one, a late one is ignored. Datagrams are tried (probes) until the other side says DatagramsArrive; until then, and when UDP is blocked,
  totals go on the link. The total also goes on the link before Enter (where the moves start from), before a button and the wheel (they land
  where the pointer is) and 25 ms after the mouse rests (a lost last datagram). While the mouse is over there a datagram goes at least every
  50 ms: Wi-Fi dozes off between packets and the first move came up to 100 ms late. The receiver applies a total newer than the last one while
  `ReceivesMoves` (it moves from the one before); a datagram ahead of its Enter waits (`ReplayPendingMoves` after Enter); a total on the link
  while not receiving is where the next moves start from. Bursts on the link go out in one write; moves waiting one after the other are summed.
- **Files** (`Business/TransferService`, `Models/Transfer`): the computer the files are on **offers** them to one computer (an id, count,
  bytes – only that travels on the link); they stay where they are until fetched, for that computer (`Allow` adds the next one of a row) and
  10 minutes. The computer that wants them **fetches** over a connection of its own (the same handshake, `Hello.Purpose` = `fetch`; never
  the link – a pointer must not wait behind a big file); when it cannot call the owner (a firewall lets the link only one way) it sends
  FilesWanted and the owner calls (`deliver`). `GlideEngine.DecideTransfer`: only connected, paired computers, never a request; only what was
  offered goes out, only what was asked for comes in. The stream: `TransferSummary`, per entry `TransferEntry` (path below the folder, size;
  folders without bytes) + chunks of 256 KB, end. A file arrives as `name.thixglide-part`, a taken name gets " (2)", names are made safe
  (`SafeName`, `Target`: no "..", no drive, never outside the folder). The queue (`List`, `Changed`, `Finished`, `Cancel`, `ClearFinished`,
  `Reveal`) is the page Übertragungen; a finished drop is a notification.
- **Dragging files over the edge** (`IDragBridge` – the app's `Drag/DragWindows`: `CatcherWindow`, `CarriedBadge`): the input layers report
  the left button here (`IInputSink.OnLocalButton`). At a glide edge with it down the engine shows the **catcher** under the pointer (Windows:
  the pointer is nudged in and back – OLE asks a drop target only when it moves); a drag of files over it says which files → offered, the
  mouse goes with them (Files after Enter), the catcher waits where this pointer waits (Windows: the parking point; macOS: where it stands), so
  the drag goes on over it. The captured left button up there = the drop there: this computer types a button up locally (it lands on the
  catcher: Copy, never Move) and `Finish` hides it. The computer that got the offer shows the **badge** next to its pointer and fetches on the
  left button up into `DropFolder.At(pointer)` (Windows: the desktop – Progman/WorkerW –, the Explorer tab under the point via ShellWindows
  vtable calls on an STA thread; macOS: no window → ~/Desktop, Finder → its front window by AppleScript) or Downloads. **The other way**
  (a drag on the receiver, done with the sender's mouse): past an edge with that mouse's button down the receiver catches first, offers to the
  mouse's computer, then says Leave; that computer goes home with the offer and fetches on its own left button up there. Home before letting
  go → the catcher hides, the drag goes on here. Let go at the edge already → nothing is carried. **The clipboard** (`SendClipboardAsync`):
  copied files (≤ 200 MB) or an image (PNG) are offered and fetched at once into `temp/clipboard`, then put on the clipboard there; text as
  before. What another computer put there is not sent back, files/images go once per content (`ClipboardChange`: Windows sequence number,
  macOS change count, Linux `LinuxDesk.ChangesNow`). Files go on the clipboard of Linux with `LinuxDesk.WriteFiles`: Avalonia offers an empty list there.
- **Who may connect** (`PairingService.Decide`, the permission check in the business layer): sharing off → Refused; a code proof → right code
  pairs (`PairingMethod.Code`), wrong counts; paired (a synced `Pairing` of the two fingerprints, or `AppSettings.TrustedComputers` kept without
  the cloud) → Accepted; requests off or configuration locked → Refused; else a `PairingRequest` (event → `PairingRequestDialog`, also with the
  window closed) → Approve pairs (`PairingMethod.Request`), Refuse / 3 minutes → Refused. A caller trusts the called computer after a proven code,
  an allowed request, or when it already trusted it; the call loop only calls computers this computer trusts and drops a link whose computer was
  removed, switched off or unpaired.
- **The engine** (`Business/GlideEngine`, static): listener, call loop (every 3 s the enabled, trusted computers without a link: the address seen
  in the network first, then those of the record; back-off up to 60 s), duplicates (both called at once: the link made by the smaller id stays),
  the state `GlideMode` Local / Sending / Receiving. **Here → there:** the input layer reports local moves; at an edge of the whole desktop
  (`ScreenLayout.EdgeAt`, corners and delay from the settings) with a connected neighbour → capture on, Enter(opposite edge, fraction) and the
  clipboard to it, then every captured event (Ctrl ↔ Cmd swapped when that computer wants it). **There:** Enter places the pointer
  (`ScreenLayout.EntryPoint`), moves go through `ScreenLayout.Move` from the position the engine keeps itself (`_pointer`: where it put the
  pointer, or where the local touchpad moved it – never read back from the system after each move: that answer may lag or fail, and a failed
  GetCursorPos = 0, 0 pinned the pointer to the top left). Past **any** edge it sends Leave once per push (the receiver's own arrangement does
  not matter); the computer with the mouse decides with **its** arrangement: home (Release, capture off, pointer at the entry point), on to the
  neighbour of that computer (Release to the old one, Enter to the new one) or nowhere (the pointer stays at that edge). Release lets go of
  every key and sends the clipboard back. A link that ends while active brings the mouse home / lets go. **Local moves carry their movement**
  (`IInputSink.OnLocalMove(x, y, dx, dy)`; Windows: hook point minus GetCursorPos – measured: inside the hook the pointer has not moved yet and
  the point is not held at the edge, -4 past the left edge; macOS: the delta fields): 0, 0 (a driver repeating the position, a resting finger)
  does nothing. **After the mouse went home** the receiver's pointer still stands at the edge it left through: that edge is disarmed
  (`_disarmedEdge`) until the pointer was away from it once – before, the slightest touch of the notebook's touchpad sent the notebook's mouse
  over, hid its pointer and left the PC receiving (neither mouse glided). **Give back:** the receiver's own mouse / touchpad moves
  `GiveBackDistance` (40 px) → Release to the sender (receiver → sender: the sender goes home without a word back); a smaller touch only moves
  the pointer. **Two Enters crossing** (both sent their mouse to each other): the mouse of the computer with the smaller id goes over (same rule
  on both sides); an Enter while sending to a third computer sends that one Release. Every glide is in the log (start line with version,
  system and screens; Enter with edge, point, screens and a missing permission; the first three moves with the pointer state – shown, hidden,
  suppressed after touch –; Leave, home, given back) – the protocol to look at when a pointer goes somewhere odd.
- **Pausing** (`GlideEngine.SetPaused`, `IsPaused`; title bar, tray, overview): nothing glides to or from this computer – its mouse comes home
  (Release), a mouse that is here goes back (`GiveBack`), every link hears Paused (a new link hears it first – added to the links and told in one step under `PauseGate`, so a pause at that
  moment reaches it exactly once), and an Enter that comes anyway
  (an older version) is answered with Release at once. A computer that heard Paused from a neighbour (`PausedPeers`, `LinkInfo.IsPaused`)
  keeps its mouse at the edge to it (OnLocalMove, OnLeave). Kept while the app runs, not in the settings. **The key of a glide**
  (`AppSettings.SwitchKey`: Control, Alt, Shift; `IInputPlatform.IsKeyDown` – GetAsyncKeyState, CGEventSourceFlagsState): this computer's
  mouse glides over an edge only while it is held – here (the system says) and over there (the captured modifiers; a key held here when the
  capture began counts until its key up comes captured – Windows lets go of it locally at once, else its swallowed key up left it stuck).
  **Modifiers held here when the capture began** and let go of over there (their key up swallowed by the hook / tap) are let go of here when
  the capture ends (`EndCapture`: home, given back, crossing Enters) – unless pressed again over there and still held; macOS: a stuck Control
  turned every click into a right click.
  The receiver says Leave once per push and again every 300 ms while the pointer keeps pressing (the key may be pressed only then) – never
  again while the left button is down (a window dragged against the edge); "is next, but …" is logged once per 10 s.
- **The arrangement between connected computers** (no cloud needed): `AppSettings.ArrangementChangedOn` is set when a person arranges
  (`ComputerService.Move`, a place in the form); `ArrangementChanged` → the engine sends Arrangement to every link, and every new link
  hears it first. `ComputerService.ApplyArrangement`: newer than the own → every computer both know goes to its place there, one only this
  computer knows keeps its place unless it is taken (then `FreePlace`); never arranged by hand → nothing travels. Forwarded to the other links.
- **Input** (`Input/`): `IInputPlatform` – `WindowsInput` (WH_MOUSE_LL / WH_KEYBOARD_LL on a thread with a message loop; while capturing every
  event is swallowed – **also the move that began the capture**: passed on, Windows put the pointer back at the edge over the parking point, and
  every move was the distance from there, ~970 px –, the pointer waits at the parking point in the middle of the first screen and a move is the
  hook point minus GetCursorPos (a pointer not at the parking point is parked again, logged once); a hook callback over 100 ms is logged; the
  pointer hidden by empty system cursors, restored with SPI_SETCURSORS; SendInput with a mark in dwExtraInfo, absolute moves on the virtual
  desktop, scan codes; in a remote desktop session (SM_REMOTESESSION) `Problem` = `RemoteSessionProblem` although the hooks run: the RDP client
  draws that session's pointer at its own mouse and reports that mouse back – a glide there is invisible and given back at once), `MacInput`
  (a CGEventTap of the session on a CFRunLoop thread, CGAssociateMouseAndMouseCursorPosition while capturing, CGEventPost with drag events, click
  counts, modifier flags, scroll lines; needs "Bedienungshilfen", `RequestPermission` asks; never run here), `NullInput` (tests: records what it
  would type). `KeyMap`: one table of HID usages ↔ Windows scan codes (E0) ↔ macOS key codes; the place on the keyboard travels.
- **The sign-in service** (Windows, optional; `Business/SecureInputService`, `Input/SecureInputClient`, `SecureInputHost`, `SecureInputProtocol`,
  `Platform/Windows/SecureDesktopNative`): Windows refuses SendInput of a user's program on the **secure desktop** – the lock screen once it
  asks for the password (moving worked on the curtain, the first click ended everything), sign-in, UAC, Ctrl+Alt+Del. `WindowsInput.Send`
  checks (every 100 ms) whether this program may open the input desktop; when not, the event goes over the pipe `ThixGlide.SecureInput` to the
  service "ThixGlide Anmeldedienst" (`ThixGlide.exe --secure-input-service`, LocalSystem, `%ProgramFiles%\ThixGlide\Anmeldedienst`, its log in
  `data\` there). The client trusts the pipe only when its server process is the one the SCM names for the service (nobody can read a
  password in its place). The service (pipe: network denied, SYSTEM, INTERACTIVE read/write; FirstPipeInstance) learns the client's session
  from Windows and passes events **only while that session is locked** (WTSSessionInfoEx) to a helper it starts in that session as SYSTEM on
  `winsta0\winlogon` (`--secure-input-helper`, stdin = an anonymous pipe; it types only when the input desktop is Winlogon). Frames: 17 bytes
  (kind, x, y, data, flags), greeting "TGSI" + version; the service drops unknown kinds and flags (no KEYEVENTF_UNICODE). Installed / removed
  from Einstellungen › Teilen with one UAC prompt (`ElevationService`: `--elevated <job.json> <sha256>`, ThixSense's pattern: the hash of the
  job, only its kind used, admin-only folders checked, its own program copied); the uninstall removes it too. Missing while needed → one
  notification per run (`SecureInputService.Needed`). Not possible: Ctrl+Alt+Del (the sender's own Windows takes it), the sign-in screen
  after a restart (no ThixGlide runs before someone signs in).
- **The arrangement** (`Arrangement`, pure): `NeighborOf`, `EdgeBetween`, `FreePlace` (right, left, below, above, ring by ring).
  `ComputerService.EnsureOwnRecord` keeps this computer's record (name, system, IPv4 addresses + machine name, port, key); `RecordPeer` adopts a
  computer met in a handshake (a computer added by its address takes the id of its installation; a new key ends the old pairing); `Move` swaps
  with a computer on the target place; `ResolveOwnPlace` (after everything the cloud had was taken, never between two items): two on one place → the younger record moves.
  Another device's copy of this computer's record only brings place and options (`MergeOwnRecord`).

## Build / run / test

- `dotnet build ThixGlide.slnx` – expected: 0 warnings, 0 errors. On Windows the projects target `net10.0-windows10.0.19041.0`, elsewhere
  `net10.0` (`DesktopTargetFramework` in `Directory.Build.props`).
- `dotnet test tests/ThixGlide.Tests` – never the real mouse, keyboard, network of others, settings or Keychain: `TestData` gives every test its
  own data folder (its own computer and key), a token store in memory, `NullInput` as input layer, fixed local addresses. `CoreTests` (key map,
  edges, arrangement, computers and their rules, messages, handshakes over real TCP on loopback – encrypted, refused, code (five tries), request
  (comparison code, allowed, refused, requests off, sharing off) –, pairings, **the engine against a second computer over TCP** (the test is the
  "Mac" with its own key: glide over the edge, swap Ctrl/Cmd, Leave home, receive, clipboard both ways, Leave past an edge, the edge left
  through disarmed, give back, crossing Enters, Ctrl+Alt+Esc, a switched-off computer dropped), settings, policies, discovery), `MoveTests`
  (datagrams sealed and opened, a burst made one, the engine against a "Mac" with its own UDP socket: datagrams ahead of their Enter, lost,
  late, the total before a click, this mouse over there as datagrams, the total at rest, kept awake, an older version gets Move messages),
  `PauseTests` (paused: the edge does nothing, the other computer hears it, an Enter is given back, home when paused over there, given back
  when paused while receiving; a paused neighbour keeps the mouse here, a new link hears the pause first; the switch key here and over there (let go of here exactly once);
  modifiers held here and let go of over there let go of here at home; Leave said again while pressing, not while dragging; `TestMac` is the other computer of these and the move tests),
  `TransferTests` (offer messages, safe names, the engine against the "Mac" with its own listener: files carried in and let go → the folder under the pointer with
  " (2)" and "../" dropped, an image of its clipboard; files dragged to the edge → offered, held, fetched by it; a stranger refused; copied
  files once per copy), `SyncTests` (two computers against `FakeCloud`: the arrangement, a pairing
  trusted everywhere, removed everywhere with its local trust, two computers swapped on a third one, records as JSON, never a private key), `UiTests` (overview and dragging, a
  computer added / edited with errors at fields, pairings, the dialogs, the settings of sharing, every page light/dark with the keys, snapshot,
  word mark, version, tray, colours, the copies) `PlatformTests` (setup, autostart, updates) and `SecureInputTests` (the sign-in service: frames, what it drops, every key fits, greeting, the elevated job checks, UAC asked, sc.exe lines, the words per state, the pipe rights – the real service, helper and a locked session only on real computers). `THIXGLIDE_SCREENSHOTS=<folder>` keeps screenshots.
- **UI tests** (`[AvaloniaFact]`) run on the UI thread, so the app goes on only when the test lets it: through `Settle`, `WaitUntil` and `RunFor` of `UiLoop`
  (`using static ThixGlide.Tests.UiLoop;`), never through a pump of their own. `Dispatcher.RunJobs` looks at the timers only after a job it ran: in a window
  at rest no `DispatcherTimer` fired. Every step that runs tests has `timeout-minutes` and `--blame-hang-timeout` (`WorkflowTests`): a test that hangs is
  named and ends the job.
- **The end of a test** (`TestData.Dispose`): its windows close (`UiTestApp.CloseWindows`), the engine stops and `BackgroundWork.WaitUntilIdle` waits for the work the
  engine, the links, the transfers and the discovery started (always `BackgroundWork.Run`, never `_ = Task.Run` there) – a late step wrote a computer of
  the last test into the data of the next one. An error on the dispatcher is collected (`UiTestApp`) and fails its own test: thrown while Avalonia took the app
  of a test down, it left the disposed fonts of that test to every UI test after it (`fonts:SystemFonts` not present). Avalonia reports a UI test as done before
  its app is down; the next test waits for that (`UiTestApp.BeginTest`), else both work on the same pages.
- **Snapshots:** `dotnet run --project src/ThixGlide -- --snapshot docs/images [--language en]` draws every window headless (light, dark, 1x) with `SampleData`
  (ANNA-PC in the middle, MacBook Air right – paired by request, connected, the mouse there –, Surface left – paired by code –, Wohnzimmer-PC
  above – switched off, not paired –, Büro-Laptop in the network and as a request) and the engine status pinned (`GlideEngine.StatusForSnapshots`):
  `setup-*`, `main-{overview,computers,computer,computer-security,pairings,pairing,transfers,settings,sharing,cloud,cloud-code,about,folded}`,
  `dialog-{pair,pair-waiting,code,request}`, `toast`, `drag-{catcher,badge}`, `tray-icon-{windows,macos}`. A new page: add it to `Snapshot.cs` – and look at the pictures.
- **Texts: German and English.** Every text a person reads is a pair, German first: `T("Speichern", "Save")` / `F("{0} Computer", "{0} computers", n)` in `src/ThixGlide`
  (global static using of `MatDesktop.MatLanguage`; `MatLanguage.T` in a generic class with a type parameter `T`), the same in `src/ThixGlide.Core` (`CoreLanguage`),
  `{mat:T Speichern, Save}` in AXAML. `App.ApplyLanguage` (in `App.Initialize`, from `AppSettings.Language`; `App.LanguageForTests` first) sets the cultures of the
  process; `Program.Main` starts with `MatRestart.WaitForPrevious`, the elevated job applies the setting too. Dates and numbers follow the culture (`Ui.Format*`; the
  German output is the same as before). **Protocol stays German:** what goes to the other computer – the messages of a `Verdict` (`PairingService.Decide`/`Refuse`/
  `DecideCode`, `GlideEngine.DecideTransfer`, the timeout in `AnswerAsync`), the message of a `TransferSummary`, the file name `Zwischenablage.png` of a clipboard image –
  and is shown over there as it arrives. Data stays as it is: computer names (also the sample's Wohnzimmer-PC, Büro-Laptop) and descriptions, file and folder names,
  the problem reports, the service name and the shortcut text written to the system. Never change the German text of a pair without the tests (they read German:
  `GermanTexts` pins the words and de-DE formats; `THIXGLIDE_TEST_SYSTEM_CULTURE=en-US` plays an English CI runner – run the tests once with it before a push);
  `LanguageTests` opens every page, tab, form and pairing dialog in English and fails for a German word. Snapshots: `--language en` draws them in English (German
  without it); the self test runs in German.
- `ThixGlide.exe --self-test <report>` checks the published (trimmed) program: JSON, SQLite, the key and its signature, a whole handshake and
  messages over TCP to itself, key map and edges, the input layer (screens, hooks installed and removed), install options, token store, COM
  shortcut, every window. CI runs it.
- **The MatCloud contract** (`src/ThixGlide.Core/MatCloud/`) is a COPY: never edit it here. Change it in MatCloud and copy it again with
  `node ../MatCloud/tools/contract-copy.js src/ThixGlide.Core`; `UiTests.The_copy_of_the_MatCloud_contract_is_unchanged` holds it. ThixGlide was
  registered with contract 1.20.0 (app id `glide`).
- **MatDesktop** (`src/ThixGlide/MatDesktop/`) is a COPY from MatDesign (0.6.8): never edit it here; `UiTests.The_copy_of_MatDesktop_is_unchanged`.
  The macOS menu of the program is MatDesktop's (`DisableDefaultApplicationMenuItems = true` in the MacOSPlatformOptions of `Program.BuildAvaloniaApp` – not `UseMatAppMenu()`: Avalonia keeps only the last options of a type –, `MatAppMenu.Install` in `App.Initialize`):
  "Über ThixGlide" opens the About page, "Einstellungen …" (⌘,) the settings page – both bring the main window to the front first –, "ThixGlide beenden" (⌘Q) the end of the tray's "Beenden".
- Icons: `cd tools && npm install && node render-icons.js` renders `branding/*.svg` into `branding/png` and `src/ThixGlide/Assets`
  (see branding/README.md). The logo is also in MatCloud (`src/MatCloud/wwwroot/img/apps/thixglide*`).
- `THIXGLIDE_DATA_DIR=<folder>` runs an own instance with its own data (its own key: another computer). Two instances on one machine need two ports.
- `scripts/package-macos.sh` builds `ThixGlide.app` (Dock icon, usage descriptions, ad-hoc signature), the update zip and the dmg. Whether the
  app shows in the Dock is not in Info.plist: "Anwendung ins Tray minimieren" decides at run time (`TrayBehavior`).
- **Linux** (x86-64): `scripts/package-linux.sh` builds `ThixGlide-linux-x64.tar.gz` with its `install.sh` (no root, `~/.local/opt/ThixGlide`;
  the app's own values in `scripts/linux-app.conf`), `scripts/smoke-linux.sh` installs and starts it on an empty desktop in the CI job
  `linux`. `Input/LinuxInput` (XInput 2, XTest) works only in an X11 session: Wayland lets no program read or send the input of others,
  `Problem` says so. The three scripts and `LinuxApp.cs`, `LinuxDesk.cs` are COPIES from MatLauncher (`tools/linux`; package, places and
  limits: its docs/LINUX.md): never edit them here, change them there and run `node tools/linux/copy.mjs ../ThixGlide`.
- macOS cannot be run here: `docs/MACOS-CHECKS.md` lists what the owner checks on a Mac.

## Map

```
src/ThixGlide.Core       (no UI) models, business layer (static classes), network, input, infrastructure
  MatCloud/              COPY of MatCloud's contract 1.20.0 (CloudApps.Glide, the general sync SyncContract, MatCloudClient, sign-in DTOs, CloudHandoff)
  Models/                GlideEntity (+ Computer, ComputerInput, Pairing, PairingMethod, ComputerPlatform, ScreenEdge, SyncState), Transfer (TransferInfo, IncomingOffer), AppSettings (+ CloudSettings:
                         ComputerId, ComputerName, sharing, port, discovery, delay, corners, hide pointer, requests, TrustedComputers, secrets), BusinessException
  Business/              GlideEngine (connections, state, input), ComputerService (+ Arrangement), PairingService (decide, code, requests, trust, unpair),
                         SecureInputService (the sign-in service: status, install/remove, RunElevated), ElevationService (UAC job),
                         TransferService (offers, fetch/deliver, the stream, safe names, the queue),
                         DeviceIdentity (ECDSA P-256 of the installation, fingerprint, sign / verify; the private key in SecretService), GlideSyncItems,
                         SyncService, SettingsService, SecretService, AccessPolicy (LockConfiguration, DisableCloud, DisableUpdates, DisableNetwork),
                         SampleData, DataEvents, AutostartService, InstallService, InstallerOptions, UpdateService, MacAppBundle
  Network/               GlideProtocol (Hello, Proof, Verdict, GlideMessage, transcript, keys, codes), GlideConnection (FrameStream, GlideHandshake, GlideLink,
                         PeerInfo, IncomingCaller, CallerDecision), MoveDatagrams (MoveDatagram, DatagramSocket), DiscoveryService (UDP announcements)
  Input/                 IInputPlatform + IInputSink + NullInput + InputPlatforms, WindowsInput, MacInput, KeyMap, ScreenLayout (+ ScreenRect, EdgeCrossing),
                         SecureInputProtocol, SecureInputClient, SecureInputHost (+ SecureInputHelper, SecureInputWindowsService)
  Infrastructure/        GlideStore (SQLite glide.db: Computer, Pairing), SettingsStore, TokenStore (DPAPI / Keychain), CloudClient, HttpClients, ProcessRunner,
                         AppPaths, AppInfo, AppClock, Log, ProblemReports
  Platform/              FileSystemActions (+ Reveal), DropFolder (the folder under a point), ClipboardChange, WindowActivation, Windows/ShellLink,
                         Windows/SecureDesktopNative, Mac/ObjC
src/ThixGlide            (Avalonia app)
  App / Program          start-up, setup mode, single instance, tray, sync, the engine (restart when sharing / port / discovery / pointer / name change),
                         requests as dialogs, notifications when a computer comes or goes or files arrived, AvaloniaClipboard (IClipboardBridge: text, files, image)
  Drag/                  DragWindows (AvaloniaDragBridge = IDragBridge, CatcherWindow, CarriedBadge)
  TrayBehavior           "Anwendung ins Tray minimieren" (AppSettings.MinimizeToTray, installer.json `minimizeToTray` – on by default –,
                         `--minimize-to-tray=yes|no`, Einstellungen › Allgemein): on – the tray icon, the X hides the window, a start in the
                         background stays hidden, macOS: in the Dock only while the window is open (NSApplication activation policy, objc) –; off –
                         no tray icon, closing ends ThixGlide (MainWindow.ExitRequested → App.ExitApplication), every start shows the window, an
                         ordinary Dock app; ApplyTrayIcon on SettingsService.Changed. The same option in every Thix app (MatLauncher asks it).
  MainWindow             MatTitleBar (in the middle where the mouse is: "Maus bei … – zurückholen" / "Teilen aus – einschalten"), MatNav: Übersicht, Computer,
                         Kopplungen, Übertragungen; foot: cloud state, version = About; IGlidePage.Refresh (F5); Ctrl/Cmd+1…4, +N pair, +, settings, +B fold;
                         closing goes through CloseToTrayOrExit (hide into the tray, or ExitRequested with "Anwendung ins Tray minimieren" off)
  Pages/                 OverviewPage (tiles, ArrangementView, found in the network, actions), ComputersPage (+ ComputerForm: Allgemein | Verbindung |
                         Optionen | Sicherheit), PairingsPage (+ PairingDetails), TransfersPage (the queue), SettingsPage (Allgemein | Teilen | Cloud | Updates | Erweitert), AboutPage
  Controls/              ArrangementView (ONE code base: tiles – the state as a symbol in the corner, the words and details (system, address,
                         paired, round trip, what goes along) in the tooltip –, free places, bridges, drag and drop), ListToolbar, DataTable (+ Pager), PageLayout + FormFields,
                         ActionBar, IconLabel, InfoBar, FormErrors, StatTile, TilePanel, ChartPaint, DataColors
  Dialogs/               PairingDialogs (GlideDialog, PairDialog, PairingCodeDialog, PairingRequestDialog), ConfirmDialog, ProblemReportDialog
  Tray/ Setup/           TrayIcon (connected computers, Maus zurückholen, Pausieren / Fortsetzen, Computer koppeln …, Kopplungscode anzeigen …, Teilen aus/ein), ThixGlideSetup
  Texts                  the words of the model values in German and English
tests/ThixGlide.Tests    CoreTests, TransferTests, SyncTests, UiTests, PlatformTests, LanguageTests; GermanTexts, TestData, FakeCloud = MatCloud's general sync in memory
```

## Conventions

- **Microsoft C# coding conventions**, file-scoped namespaces, `_camelCase` fields, human-readable names, early returns, little nesting.
- **Business layer = static classes.** UI never touches GlideStore, a socket, a hook, files or the registry; validation **and permission checks**
  (AccessPolicy, PairingService.Decide) live in the business layer. Errors are `BusinessException(message, field)`; forms show them at the
  `MatFormField` whose `FormErrors.Field` is that field (`PageLayout.ShowError` also switches to its tab). Network errors are
  `GlideConnectionException` (a message in the program's language – a refusal the other computer sent stays as it came; `IsRefused` = the other side said no).
- **Never log or sync a private key, a pairing code, the clipboard or what transferred files contain** (the log counts files and bytes). The private key lives in SecretService (DPAPI / Keychain).
- **Input hooks are fast:** a hook callback never waits for the network or the UI (links queue; the engine reads cached computers/settings).
- **Relational rules** (SQLite): PascalCase tables/columns, key `Id` (64 bit), `CreateDate`, `CreateUserId`, `UpdateDate`, `UpdateUserId`,
  `UpdateState` (0 deleted, 1 created, 2 updated); `SyncId` is the GUID in the cloud; tombstones until the cloud has them.
- **Sync rules:** general sync of MatCloud, app `glide`; collections `computers` (first) and `pairings`; last writer wins by UpdatedAt; deletes
  leave a tombstone. What a computer trusts without the cloud (`TrustedComputers`) stays on it; a pairing removed in the cloud ends it too.
- **UI rules:** toolbar above lists (search, filter, sort) – `ListToolbar`; tables with `DataTable`; actions below, left-aligned, positive to
  negative, delete with a gap (`PageLayout.Delete()`); a list page and one create/update page with delete (a pairing: its details page); tabs for
  areas of one item; hide what does not apply (this computer has no addresses to type and no pairing; a new computer no security tab; the
  permission row only on macOS; hiding the pointer only on Windows); cards keep their distance; About from the version bottom left; no command
  palette. **Colours only from MatDesktop's theme** (`Mat.*` resources, `Themed(...)`); the one value ThixGlide gives is its accent `#1418F0`.
  `UiTests.No_window_writes_a_colour_of_its_own` holds it. Several instances of a page must work.
- **Platforms:** one code base; differences behind `OperatingSystem.IsWindows()/IsMacOS()`. macOS cannot be checked from Windows: CI builds and
  tests it, the owner tries it on a Mac (docs/MACOS-CHECKS.md).
- Edit text files with the editor tools (UTF-8): Windows PowerShell 5.1 `Get-Content`/`Set-Content` double-encode umlauts.

## Versioning, branches, CI

- `Directory.Build.props` holds major/minor. CI sets `Channel`, `BuildNumber` (GitHub run number), `BuildDate`: release
  `0.1.42-20261205` (main), nightly `nightly-43-20261205` (dev), local `local-20261205` (everything else).
- Branches: `main` = release, `dev` = nightly. **Commits are authored by Matthias Schmoldt only – no co-author trailers, no other
  names, no "generated with" lines.**
- `.github/workflows/desktop.yml`: Windows (test, publish win-x64 single file = `ThixGlideSetup.exe`, self test), macOS (test, publish
  osx-arm64 + osx-x64, `package-macos.sh` → dmg/zip), Linux (test, publish linux-x64, `package-linux.sh` → tar.gz, `smoke-linux.sh`), publish (manifest `thixglide-update.json` with `installer`, rolling releases
  `release-channel` / `nightly-channel`, versioned release `v<version>` on main). GitHub Actions must be enabled for the repository
  (Settings › Actions › General) before the first push builds anything; `gh workflow run desktop.yml --ref dev` works before that.
- MatCloud knows the app id `glide` since contract 1.20.0.
