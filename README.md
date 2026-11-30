# TaskDock

Ein schwebendes Dock für Windows 11, das die Taskleiste ersetzt. Es zeigt deine Apps und dazu Live-Widgets:
Claude-Status, Musik, Fokus-Timer, Wetter, CPU/RAM/GPU, Bluetooth, Lautstärkemixer, Infobereich, Netzwerk/Akku und die Uhr.
Dazu ein Live-Desktop mit musikreaktivem Hintergrund, Songtexten und Widgets.

## Herunterladen

Die fertige `TaskDock.exe` gibt es unter [Releases](https://github.com/thegentlecraftertv-blip/TaskDock/releases/latest)
(Windows 11, 64 Bit, keine Installation nötig). Neue Versionen installiert TaskDock danach selbst (Knopf „Update“ im Dock).

## Starten

`TaskDock.exe` (bzw. `App\TaskDock.exe`) doppelklicken. Das Dock legt sich an den unteren Rand und blendet die Windows-Taskleiste aus.
Wenn du TaskDock beendest, ist die normale Taskleiste sofort wieder da. An Windows-Dateien wird nichts verändert.

**Alle Einstellungen:** Rechtsklick auf eine leere Stelle im Dock → **Einstellungen …** (oder in der Suche „Einstellungen“ tippen).

## Bedienung

| Wo | Was |
|---|---|
| Start-Knopf | Klick: Startmenü · Rechtsklick: Schnellmenü (wie Win+X) |
| Lupe / **Alt + Leertaste** | Schnellsuche: Apps starten, zu offenen Fenstern wechseln, Windows-Einstellungen, zuletzt benutzte Dateien, Rechnen (`12*7+3`), Websuche. Pfeiltasten + Enter, Esc schließt |
| App-Icon | Klick: öffnen / nach vorne holen / minimieren · Mittelklick: neues Fenster · Rechtsklick: Fenster, Anheften, Schließen |
| Drüberfahren | Live-Vorschau aller Fenster der App – Klick holt das Fenster nach vorne, X oder Mittelklick schließt es |
| Ziehen | Symbol verschieben = sortieren · laufende App zu den angehefteten ziehen = anheften (goldene Markierung) · angeheftete App nach oben aus dem Dock ziehen = lösen · Programm/Verknüpfung aus dem Explorer aufs Dock ziehen = anheften |
| Leere Stelle im Dock | Rechtsklick: Menü (Einstellungen, Widgets, Desktop, Stil, Größe …) · Ziehen nach oben/unten: Dock verschieben |
| Claude | Zeigt, was Claude Code gerade tut. Liest nur den lokalen Verlauf unter `%USERPROFILE%\.claude\projects` |
| Musik | Zurück / Play-Pause / Weiter, Fortschrittsbalken (Klick springt im Song) |
| Fokus-Timer | Klick: Pomodoro-Timer (25/5, 50/10, 15/3), Ring zeigt den Fortschritt, Ton + Hinweis am Ende jeder Phase |
| Wetter | Klick: Vorhersage für die nächsten Stunden und 7 Tage (Daten von Open-Meteo, kein Konto nötig) |
| CPU / RAM / GPU | Auslastung; GPU und Grafikspeicher über den NVIDIA-Treiber; AMD/Intel über die Windows-Leistungsindikatoren (nur die stärkste Grafikkarte, mit Grafikspeicher, ohne Temperatur) |
| Bluetooth | Klick: Geräte verbinden/trennen, Bluetooth an/aus |
| Lautstärke | Klick: Mixer pro App, Ausgabegerät wählen |
| Infobereich (optional) | Symbole von Hintergrund-Apps (Discord, Steam …) – standardmäßig aus, einschalten unter Einstellungen → Dock |
| Uhr | Klick: Kalender & Benachrichtigungen (Win+N) |

Bei Spielen und Videos im Vollbild versteckt sich das Dock von selbst. Wird es eng, rücken die Widgets automatisch
zusammen (GPU nur noch im Tooltip, Infobereich hinter den Pfeil), damit alle Apps Platz haben.

### Aussehen

- **Dock-Stile:** Standard, Glas, Schwarz (OLED), Hell, Neon, Cover-Farben (färbt sich nach dem Album-Cover).
  Ausklapp-Fenster, Menüs, Suche und Einstellungen ziehen mit.
- **Form:** schwebend mit runden Ecken oder randlos am Bildschirmrand wie die Windows-Taskleiste.
- **Animation beim Drüberfahren:** Lupe (wie macOS – Symbole wachsen wellenförmig über das Dock hinaus), Hüpfen, Leuchten (in der Farbe des Symbols), Schweben, Dezent oder aus.
- **Größe:** Klein, Mittel, Groß, Sehr groß.

### Mehrere Bildschirme

Auf jedem weiteren Bildschirm erscheint ein eigenes Dock (Start, angeheftete Apps, die Apps mit Fenstern auf diesem
Bildschirm, Uhr) und der Live-Hintergrund (ohne Songtexte). Beides lässt sich in den Einstellungen abschalten.

## Desktop

- **Live-Hintergrund** hinter den Desktop-Icons: Farben aus dem aktuellen Album-Cover, Equalizer im Takt der Musik.
  Der Ton wird nur lokal ausgewertet (WASAPI-Loopback), nichts wird aufgenommen oder gespeichert.
- **Wallpaper Engine:** Läuft Wallpaper Engine, erkennt TaskDock das von selbst und zeichnet keinen eigenen Hintergrund mehr.
  Songtexte und Equalizer erscheinen dann auf einem durchsichtigen, klickdurchlässigen Overlay über den Desktop-Icons;
  hinter den Glas-Widgets wird ein kleines, weichgezeichnetes Abbild des Wallpaper-Engine-Bildes verwendet (nur solange
  ein Widget Glas zeigt und der Bildschirm nicht von einem Spiel verdeckt ist). Beim Beenden von Wallpaper Engine kommt
  der TaskDock-Hintergrund zurück.
- **Songtexte** poppen passend zur Stelle im Song auf (7 Stile, 3 Größen, Timing pro Song einstellbar). Quelle:
  lrclib.net – dafür werden Titel, Interpret, Album und Länge des Songs dorthin geschickt.
- **Widgets:** große Uhr, Now Playing, Systemmonitor (CPU/RAM/GPU-Verlauf), To-do-Liste. Frei verschiebbar,
  8 Stile (Glas mit Milchglas-Effekt, Hell, Neon, Minimal, Cover-Farben, Terminal, Pastell, Cyberpunk).
- Ist ein Bildschirm verdeckt (Spiel, maximiertes Fenster), pausiert sein Hintergrund samt Audio-Auswertung.

### Neu in 1.0

- **Einstellungen gehen nicht mehr verloren:** Speichern ist ausfallsicher (erst temporäre Datei, dann Austausch,
  Sicherung `settings.bak.json`). Ist die Datei kaputt oder gesperrt, wird die Sicherung geladen bzw. später nachgespeichert.
- **Wetter:** Ort und letzte Vorhersage bleiben auch ohne Netz sichtbar; ohne Verbindung wird nach 30 s erneut versucht.
- **Spotify:** Songwechsel kommen zuverlässig bei Hintergrund, Songtexten und Widgets an; Spotify hat Vorrang vor
  Browser-Videos; Klick auf Cover/Titel im Dock öffnet Spotify.
- **Equalizer** hört nur Spotify (sonst alles außer Discord) – Sprachchat bewegt die Balken nicht mehr.
- **Songtexte:** 13 Schriften; weitere Quellen (LyricsPlus, NetEase, Kugou, SyncLRC, Better Lyrics) wenn LRCLIB keine
  eindeutige Fassung hat – gewählt wird das Timing, das die meisten Quellen bestätigen.
- **Desktop-Widgets** rasten beim Verschieben an Rändern und aneinander ein (Alt = frei) und lassen sich in der Größe
  ändern (Rechtsklick → Größe oder Strg + Mausrad).
- **Schnellsuche** findet über [Everything](https://www.voidtools.com/) auch Dateien und Ordner (wenn Everything läuft).
- **Aufgeräumter:** Dock automatisch ausblenden, Desktop-Symbole ausblenden, Equalizer ausblenden, sanfter Hover-Zoom.
- **Auto-Updater** über GitHub-Releases (Prüfsumme wird geprüft, TaskDock startet danach neu).

Die zusätzlichen Songtext-Quellen folgen dem Vorbild von
[Lyrics in the Sky](https://github.com/Henner4746/lyrics-in-the-sky) (MIT-Lizenz, Henner4746) – ohne dessen
Spracherkennung „Hörgenau“. Dorthin gehen nur Titel, Interpret, Album und Länge des Songs; abschaltbar in den Einstellungen.

## Wie der Infobereich funktioniert

Unter Windows 11 lassen sich die Symbole nicht aus der Explorer-Taskleiste auslesen. TaskDock meldet sich deshalb
(wie RetroBar) mit einem eigenen unsichtbaren Taskleisten-Fenster an, bittet alle Programme, ihre Symbole neu zu melden,
und reicht jede Nachricht unverändert an den Explorer weiter. Beim Beenden geht alles an den Explorer zurück.
Abschalten: Einstellungen → Dock → „Infobereich-Symbole im Dock“.

## Falls etwas schiefgeht

`App\Taskleiste-wiederherstellen.cmd` doppelklicken. Das beendet TaskDock und holt die Windows-Taskleiste zurück.
Wurde TaskDock hart beendet (z. B. über den Task-Manager), stellt auch der nächste Start alles richtig ein.

Einstellungen und Protokoll liegen unter `%APPDATA%\TaskDock` (`settings.json`, `log.txt`).

## Neu bauen

Der Code liegt in `src` (C# / WPF, .NET 10). Das .NET SDK ist unter `%LOCALAPPDATA%\Microsoft\dotnet` installiert.

```powershell
& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" publish src\TaskDock.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:DebugType=none -o App
```

(Ohne Kompression ist die EXE größer, braucht beim Laufen aber rund 150 MB weniger Arbeitsspeicher.)

Selbsttests: `--settings-test` (Speichern/Laden, kaputte und gesperrte Datei – nur mit eigenem Ordner in `TASKDOCK_DATA`),
`--audio-test` (welche Quelle der Equalizer hört), `--lyrics-sources-test "Interpret" "Titel" "Album" Sekunden`.

Testmodus ohne Eingriff ins System: `TaskDock.exe --snapshot bild.png` zeichnet Dock, Ausklapp-Fenster, Stile, Suche und
Einstellungen unsichtbar und speichert sie als Bilder. `--preview-test` zeigt die Fenstervorschau mit einem Testfenster.

## Lizenz

MIT – siehe [LICENSE](LICENSE). Du darfst TaskDock frei nutzen, verändern und weitergeben, solange der
Lizenzhinweis erhalten bleibt.
