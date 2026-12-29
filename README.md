<p align="center"><img src="branding/png/thixglide-full.png" alt="ThixGlide" width="420"></p>

# ThixGlide

**Eine Maus und eine Tastatur für alle deine Computer** – Windows und Mac (C#, Avalonia mit MatDesktop). Der Desktop-PC mit Maus und Tastatur,
daneben das Notebook: Fahr mit dem Zeiger über den Rand des Bildschirms, und er ist auf dem Notebook – mit Tastatur, Mausrad, Tasten und der
Zwischenablage. Zurück geht es genauso, oder jederzeit mit **Strg+Alt+Esc**.

- **Nahtlos über den Rand:** die Anordnung der Computer wie auf deinem Tisch (ziehen und ablegen) – rechts, links, oben, unten, auch mehrere in
  einer Reihe. Der Zeiger kommt auf der gleichen Höhe an, auf der er gegangen ist, auch bei Bildschirmen verschiedener Größe. Die Ecken bleiben
  auf Wunsch frei (heiße Ecken), eine Verzögerung am Rand verhindert versehentliches Wechseln. Bewegst du am Notebook dessen eigenes
  Touchpad, während die Maus des PCs dort ist, geht die Maus des PCs nach Hause – du arbeitest jetzt am Notebook.
- **Windows ↔ Mac:** die Tasten gehen nach ihrem Platz auf der Tastatur hinüber (das Tastaturlayout des Ziel-Computers gilt); **Strg und Cmd
  tauschen** pro Computer, damit Kopieren Strg+C bleibt. Doppelklicks, Ziehen mit gedrückter Taste, Zurück/Vor-Tasten und das seitliche Mausrad
  kommen mit.
- **Dateien ziehen:** Dateien und Ordner mit gedrückter Maustaste über den Rand ziehen und drüben loslassen – erst beim Loslassen werden
  sie übertragen, und zwar **dorthin, wo du loslässt**: auf den Desktop, in den offenen Explorer- bzw. Finder-Ordner unter dem Zeiger, sonst
  in „Downloads“. Am Zeiger drüben steht, was du trägst. Das geht in beide Richtungen (auch mit der Maus des anderen Computers) und über
  eine eigene verschlüsselte Verbindung, damit der Zeiger nie hinter einer großen Datei wartet.
- **Übertragungen:** eine Warteschlange aller Uploads und Downloads mit Fortschritt, Ziel, Abbrechen und „Im Ordner zeigen“.
- **Flüssig auch im WLAN:** die Bewegungen der Maus gehen als verschlüsselte UDP-Pakete mit der Gesamtposition – ein verlorenes Paket ersetzt das
  nächste, keines wartet auf ein anderes. Klicks, Tasten und das Mausrad gehen weiter über die sichere Verbindung (sie dürfen nie verloren gehen),
  und solange die Maus drüben ist, hält ThixGlide das WLAN des anderen Computers wach.
- **Pausieren:** in der Titelleiste, im Infobereich / in der Menüleiste oder in der Übersicht – dann gleitet nichts mehr zu diesem Computer
  hin oder von ihm weg (die Maus kommt heim, eine fremde geht zurück, die anderen Computer halten ihre Maus am Rand an); die Verbindungen
  bleiben. **Wechseln nur mit gedrückter Taste** (Strg, Alt oder Umschalt; Einstellungen › Teilen): die Maus gleitet nur über den Rand,
  solange die Taste gehalten wird – nie aus Versehen.
- **Zwischenablage:** kopierter Text, ein kopiertes **Bild** und kopierte **Dateien** (bis 200 MB) gehen mit der Maus hinüber und kommen mit
  ihr zurück – drüben einfach einfügen (pro Computer ausschaltbar, Dateien ziehen ebenso).
- **Einmal koppeln:** mit der **IP-Adresse** (oder dem Namen im Netzwerk) – der andere Computer **fragt einmal nach**, beide zeigen denselben
  sechsstelligen Vergleichscode – oder mit dem **Kopplungscode**, den der andere Computer anzeigt (sechs Ziffern, fünf Minuten, einmal gültig):
  dann ohne Rückfrage. Computer im selben Netzwerk **finden sich von selbst** (UDP): **„Kopplung anfordern“** (auch per Rechtsklick auf den
  Computer in der Übersicht) fragt ihn sofort – ohne Adresse oder Namen einzutippen.
- **Eine Anordnung für alle:** verbundene Computer gleichen die Anordnung direkt miteinander ab – einmal auf einem Computer zurechtgezogen,
  stimmt sie auf allen (auch ohne Cloud).
- **Über die MatCloud geteilt:** mit MatCloud kennen alle Computer deines Kontos dieselbe Anordnung und dieselben Kopplungen – ein
  Computer, den du einmal erlaubt hast, wird auf keinem deiner Computer noch einmal gefragt. Die privaten Schlüssel verlassen die Computer nie.
- **Sicher:** jede Installation hat ihren eigenen Schlüssel (ECDSA P-256); jede Verbindung ist mit einem frischen Schlüssel (ECDH) und
  **AES-256-GCM** verschlüsselt, beide Seiten beweisen mit einer Signatur, dass sie der gekoppelte Computer sind. Administratoren können per
  Richtlinie sperren (Einstellungen, Cloud, Updates, Netzwerk).
- **Läuft im Hintergrund:** startet bei der Anmeldung, lebt im Infobereich / in der Menüleiste, aktualisiert sich selbst (auf Wunsch
  vollautomatisch). **Anwendung ins Tray minimieren** (Einstellungen › Allgemein, auch beim Installieren gefragt, an als Standard): an –
  Schließen legt das Fenster weg, die Maus gleitet weiter; auf dem Mac steht ThixGlide nur bei offenem Fenster im Dock, sonst nur in der
  Menüleiste. Aus – kein Symbol im Infobereich, Schließen beendet ThixGlide, auf dem Mac ein normales Programm im Dock.

![Die Anordnung: der Mauszeiger ist gerade auf dem MacBook](docs/images/main-overview-light.png)

## Screenshots

| Computer | Ein Computer |
|---|---|
| ![Alle Computer mit Platz und Zustand](docs/images/main-computers-dark.png) | ![Name, Platz, Verbindung, Optionen, Sicherheit](docs/images/main-computer-dark.png) |

| Kopplungen | Eine Kopplung |
|---|---|
| ![Wer wem vertraut – per Anfrage oder Code](docs/images/main-pairings-light.png) | ![Fingerabdrücke, Art, erlaubt auf, seit](docs/images/main-pairing-light.png) |

| Computer koppeln | Warten auf die Erlaubnis |
|---|---|
| ![Adresse, Port, Kopplungscode](docs/images/dialog-pair-light.png) | ![Derselbe Vergleichscode auf beiden Bildschirmen](docs/images/dialog-pair-waiting-light.png) |

| Kopplungscode | Eine Anfrage |
|---|---|
| ![Sechs Ziffern, fünf Minuten](docs/images/dialog-code-dark.png) | ![Erlauben oder ablehnen](docs/images/dialog-request-dark.png) |

| Übertragungen | Dateien ziehen |
|---|---|
| ![Uploads und Downloads mit Fortschritt und Ziel](docs/images/main-transfers-light.png) | ![Am Rand: was mitgeht – drüben am Zeiger: was du trägst](docs/images/drag-catcher-light.png)<br>![](docs/images/drag-badge-light.png) |

$1

## Installieren

- **Windows:** `ThixGlideSetup.exe` aus den [Releases](https://github.com/Real-TTX/ThixGlide/releases) – oder über den **MatLauncher**.
- **macOS:** `ThixGlide-macOS-arm64.dmg` (Apple Silicon) bzw. `-x64.dmg` (Intel), ThixGlide nach „Programme“ ziehen. Ohne Developer-ID-Signatur
  fragt Gatekeeper einmal (Rechtsklick › Öffnen). ThixGlide braucht die Erlaubnis **„Bedienungshilfen“** (Systemeinstellungen › Datenschutz &
  Sicherheit), um Maus und Tastatur zu lesen und zu steuern – Einstellungen › Teilen › „Erlauben …“ führt hin.
- **Linux** (x64): `ThixGlide-linux-x64.tar.gz` entpacken und `./install.sh` starten – ohne Root-Rechte; `./install.sh --remove` entfernt es wieder. Volle Funktion in einer X11-Sitzung, unter Wayland eingeschränkt.

ThixGlide muss auf **jedem** Computer laufen. Die Firewall muss **TCP 24860** (Verbindungen), **UDP 24860** (die Bewegungen der Maus) und
**UDP 24861** (Suche im Netzwerk) durchlassen; der Port ist einstellbar. Ohne UDP 24860 gleitet die Maus auch, aber über die Verbindung – im
WLAN spürbar zäher.

## So geht's

1. ThixGlide auf beiden Computern installieren.
2. Auf dem Notebook: **Übersicht › Kopplungscode anzeigen** (nur für die Kopplung mit Code nötig).
3. Auf dem Desktop-PC: unter „Im Netzwerk gefunden“ beim Notebook auf **„Kopplung anfordern“** (oder Rechtsklick) – das Notebook fragt einmal
   nach, beide zeigen denselben Vergleichscode. Oder **Mit Code …** / **Computer koppeln …** mit der Adresse und dem Kopplungscode.
4. In der **Anordnung** das Notebook dorthin ziehen, wo es auf dem Tisch steht – das Notebook übernimmt die Anordnung von selbst.
5. Mit dem Zeiger über den Rand fahren. Dateien nimmst du mit, indem du sie mit gedrückter Maustaste über den Rand ziehst und drüben
   loslässt. Den Status jedes Computers zeigt sein Symbol in der Anordnung, die Einzelheiten stehen im Tooltip (Maus
   darüber halten).

Ohne Code fragt der andere Computer einmal nach („Erlauben“) – vergleiche dabei den sechsstelligen Code auf beiden Bildschirmen.

## Grenzen

- Windows lässt keine Eingaben in Fenster, die als Administrator laufen (UIPI), und nicht auf den sicheren Desktop (Anmeldung, UAC-Abfrage,
  Strg+Alt+Entf) – dort bleibt die Maus des Computers selbst zuständig.
- Nicht in einer Remotedesktop-Sitzung (RDP): Deren Zeiger zeichnet das Remotedesktop-Programm an seiner eigenen Maus – die Maus eines anderen
  Computers ist dort nicht zu sehen und geht sofort zurück. ThixGlide läuft in der Sitzung am Bildschirm des Computers und sagt es, wenn nicht.
- macOS: ohne „Bedienungshilfen“ gleitet nichts; nach einem Update ohne Developer-ID-Signatur fragt macOS die Erlaubnis womöglich neu ab.

## Entwickeln

Siehe [CLAUDE.md](CLAUDE.md): Aufbau, Build, Tests, Snapshots, Versionen und CI.

```
dotnet build ThixGlide.slnx
dotnet test tests/ThixGlide.Tests
dotnet run --project src/ThixGlide
```
