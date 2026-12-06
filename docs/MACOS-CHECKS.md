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
6. **Zwischenablage:** Text am PC kopieren, hinübergleiten, am Mac einfügen – und umgekehrt.
7. **Menüleiste:** das Symbol (Vorlage, hell/dunkel), das Menü (verbundene Computer, Maus zurückholen, Koppeln, Teilen aus/ein).
   **Anwendung ins Tray minimieren** an: im Dock nur, solange das Fenster offen ist; Cmd+W / der rote Knopf legt es weg, ThixGlide bleibt
   in der Menüleiste. Aus (Einstellungen › Allgemein): kein Symbol in der Menüleiste, Schließen beendet ThixGlide, ein normales Programm
   im Dock (auch beim nächsten Start).
8. **Nach einem Update:** fragt macOS die Bedienungshilfen neu ab (Ad-hoc-Signatur), bitte notieren.

Auffälligkeiten mit den Protokollen (Einstellungen › Erweitert › Protokolle) melden.
