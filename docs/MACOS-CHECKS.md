# ThixGlide auf dem Mac prüfen

ThixGlide wurde auf Windows entwickelt; der Mac-Teil (`MacInput`, Event-Tap, CGEventPost) läuft in der CI nur durch Build und Tests, nie
mit echter Maus. Bitte auf einem Mac prüfen:

1. **Installieren:** dmg öffnen, nach „Programme“ ziehen, per Rechtsklick › Öffnen starten.
2. **Bedienungshilfen:** Einstellungen › Teilen › „Erlauben …“ – der Dialog des Systems führt zu Datenschutz & Sicherheit › Bedienungshilfen.
   ThixGlide einschalten, ThixGlide neu starten. Ohne Erlaubnis muss Einstellungen › Teilen den Hinweis zeigen.
3. **Mac → Windows:** Mac und PC koppeln (Kopplungscode des PCs am Mac eingeben), PC in der Anordnung neben den Mac ziehen. Zeiger über den
   Rand: der Mac-Zeiger bleibt stehen (und verschwindet), am PC bewegt sich der Zeiger; Tippen, Klicken, Doppelklick, Ziehen, Scrollen
   (Trackpad und Mausrad), Cmd+C/Cmd+V mit „Strg und Cmd tauschen“.
4. **Windows → Mac:** vom PC aus hinübergleiten: Zeiger, Tippen (deutsches Layout: Umlaute, @ mit Alt Gr ↔ Option), Doppelklick im Finder,
   Ziehen eines Fensters, Rechtsklick, Scrollen, Strg+C mit Tausch als Cmd+C.
5. **Zurück:** über den Rand zurück und mit Strg+Alt+Esc (am Mac: Ctrl+Option+Esc).
6. **Zwischenablage:** Text am PC kopieren, hinübergleiten, am Mac einfügen – und umgekehrt. Ebenso ein Bild (Bildschirmfoto in die
   Zwischenablage) und Dateien (im Finder Cmd+C, drüben einfügen; im Explorer Strg+C, im Finder Cmd+V).
6a. **Dateien ziehen Mac → PC:** im Finder Dateien greifen und mit gedrückter Taste über den Rand zum PC ziehen. Am Rand muss kurz das
   ThixGlide-Kästchen „Zu „PC“ ziehen“ unter dem Zeiger erscheinen (es fängt das Ziehen; liegt es nicht unter dem Zeiger, stimmt die
   Umrechnung Punkte → Pixel nicht – bitte mit Bildschirmfoto melden). Am PC über dem Desktop bzw. einem Explorer-Ordner loslassen: die
   Dateien landen dort, „Übertragungen“ zeigt den Fortschritt; am Mac darf im Finder nichts verschoben oder kopiert werden.
6b. **Dateien ziehen PC → Mac:** vom PC aus Dateien über den Rand ziehen, am Mac über dem Schreibtisch loslassen (→ Schreibtisch), über
   einem Finder-Fenster (→ dessen Ordner; macOS fragt einmal, ob ThixGlide den Finder steuern darf), sonst → Downloads.
6c. **Mit der Maus des PCs am Mac** eine Datei im Finder greifen und über den Rand zum PC ziehen, dort loslassen.
6d. **Flüssig (UDP):** beim ersten Start fragt die macOS-Firewall evtl., ob ThixGlide eingehende Verbindungen annehmen darf – erlauben. Die Maus
   gleitet in beide Richtungen ohne Ruckeln (auch im WLAN); im Protokoll steht beim Hinübergleiten „moves as datagrams“ samt „round trip“.
   Steht dort „its datagrams do not arrive“, blockiert eine Firewall UDP 24860 (die Maus geht dann über die Verbindung, zäher).
6e. **Pausieren und Taste:** Menüleiste › „Pausieren“ – die Maus des PCs hält am Rand zum Mac an; „Fortsetzen“. Einstellungen › Teilen ›
   „Wechseln nur mit gedrückter Taste“ = Control: ohne Taste bleibt die Maus am Rand, mit gehaltener Control-Taste gleitet sie. Danach am Mac
   prüfen, ob Control „hängt“ (ein Klick wirkt wie Rechtsklick) – dann bitte melden. Seit 12.12. lässt der Mac eine beim Wechsel gehaltene und
   drüben losgelassene Taste los, sobald die Maus zurückkommt (auch Shift/Option/Command): besonders prüfen – am Mac Control halten, zum PC
   gleiten, Control drüben loslassen, mit der PC-Maus zurückgeben oder über „Maus zurückholen“ heimholen, dann klicken (normaler Klick?).
7. **Menüleiste:** das Symbol (Vorlage, hell/dunkel), das Menü (verbundene Computer, Maus zurückholen, Koppeln, Teilen aus/ein).
   **Anwendung ins Tray minimieren** an: im Dock nur, solange das Fenster offen ist; Cmd+W / der rote Knopf legt es weg, ThixGlide bleibt
   in der Menüleiste. Aus (Einstellungen › Allgemein): kein Symbol in der Menüleiste, Schließen beendet ThixGlide, ein normales Programm
   im Dock (auch beim nächsten Start).
8. **Nach einem Update:** fragt macOS die Bedienungshilfen neu ab (Ad-hoc-Signatur), bitte notieren.

Auffälligkeiten mit den Protokollen (Einstellungen › Erweitert › Protokolle) melden.
