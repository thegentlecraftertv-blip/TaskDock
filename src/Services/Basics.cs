using System.Text.Json;
using Microsoft.Win32;

namespace TaskDock.Services;

internal static class AppPaths
{
    public static string DataDir
    {
        get
        {
            // TASKDOCK_DATA: eigener Datenordner für Tests (die echten Einstellungen bleiben unberührt)
            var dir = Environment.GetEnvironmentVariable("TASKDOCK_DATA") is { Length: > 0 } custom
                ? custom
                : Path.Combine(RoamingFolder(), "TaskDock");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// %APPDATA% – mit Rückfall auf die Umgebungsvariable bzw. das Benutzerprofil, falls Windows den Ordner
    /// direkt nach dem Anmelden (Autostart) noch nicht liefert.
    /// </summary>
    private static string RoamingFolder()
    {
        var path = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) path = Environment.GetEnvironmentVariable("APPDATA") ?? "";
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
            path = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? @"C:\Users\Default", "AppData", "Roaming");
        return path;
    }
}

/// <summary>Einfaches Protokoll unter %APPDATA%\TaskDock\log.txt.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    private static readonly List<string> Pending = new();

    /// <summary>
    /// Schreibt eine Zeile. Hat ein anderes Programm die Datei gerade offen (z. B. ein Editor),
    /// bleiben die Zeilen im Speicher und werden beim nächsten Mal nachgetragen – statt verloren zu gehen.
    /// </summary>
    public static void Write(string message)
    {
        lock (Gate)
        {
            Pending.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            if (Pending.Count > 500) Pending.RemoveRange(0, Pending.Count - 500);
            try
            {
                var file = Path.Combine(AppPaths.DataDir, "log.txt");
                if (File.Exists(file) && new FileInfo(file).Length > 512_000)
                {
                    var old = Path.Combine(AppPaths.DataDir, "log.old.txt");
                    File.Copy(file, old, overwrite: true);
                    File.Delete(file);
                }
                using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var w = new StreamWriter(fs);
                foreach (var line in Pending) w.Write(line);
                Pending.Clear();
            }
            catch (Exception ex)
            {
                Fallback(ex, message);
                // später erneut versuchen, auch wenn keine neue Zeile kommt
                _retry ??= new System.Threading.Timer(_ => RetryPending(), null, 10_000, 10_000);
            }
        }
    }

    private static System.Threading.Timer? _retry;

    private static void RetryPending()
    {
        lock (Gate)
        {
            if (Pending.Count == 0) { _retry?.Dispose(); _retry = null; return; }
        }
        Write("(Protokoll war zeitweise nicht schreibbar – Zeilen nachgetragen)");
        lock (Gate)
        {
            if (Pending.Count == 0) { _retry?.Dispose(); _retry = null; }
        }
    }

    private static int _fallbacks;

    /// <summary>
    /// Kann das Protokoll nicht geschrieben werden, landet der Grund in %TEMP%\TaskDock-Notfall.txt –
    /// damit sich auch Probleme beim Start direkt nach dem Hochfahren nachvollziehen lassen.
    /// </summary>
    private static void Fallback(Exception ex, string message)
    {
        if (++_fallbacks > 40) return;
        try
        {
            string dir;
            try { dir = AppPaths.DataDir; } catch (Exception dirEx) { dir = "(Ordner nicht ermittelbar: " + dirEx.Message + ")"; }
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "TaskDock-Notfall.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Protokoll nicht schreibbar ({ex.GetType().Name}: {ex.Message.Trim()}) | Ordner: {dir} | Zeile: {message}{Environment.NewLine}");
        }
        catch { }
    }

    public static void Error(string context, Exception ex) => Write($"FEHLER {context}: {ex}");
}

public sealed class DeskPlacement
{
    public double? X { get; set; }
    public double? Y { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>Größe des Widgets (1 = normal).</summary>
    public double Scale { get; set; } = 1;
}

public sealed class TodoItem : System.ComponentModel.INotifyPropertyChanged
{
    private bool _done;
    public string Text { get; set; } = "";
    public bool Done
    {
        get => _done;
        set
        {
            _done = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Done)));
        }
    }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed class PinnedApp
{
    public string LaunchPath { get; set; } = "";
    public string? ExePath { get; set; }
    public string? Aumid { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>Einstellungen unter %APPDATA%\TaskDock\settings.json.</summary>
public sealed class Settings
{
    public string Edge { get; set; } = "bottom";
    /// <summary>Größe des Docks: s, m, l, xl.</summary>
    public string DockSize { get; set; } = "m";
    /// <summary>Aussehen des Docks (standard, glass, oled, light, neon, cover).</summary>
    public string DockStyle { get; set; } = "standard";
    /// <summary>true = schwebende Leiste mit runden Ecken, false = randlos am Bildschirmrand wie Windows.</summary>
    public bool DockFloating { get; set; } = true;
    /// <summary>Dock nur zeigen, wenn die Maus an den Bildschirmrand stößt.</summary>
    public bool DockAutoHide { get; set; }
    /// <summary>Animation beim Drüberfahren der App-Symbole (lupe, huepfen, leuchten, schweben, zoom, aus).</summary>
    public string DockHoverEffect { get; set; } = "lupe";
    /// <summary>Desktop-Symbole ausblenden, solange TaskDock läuft.</summary>
    public bool HideDesktopIcons { get; set; }
    /// <summary>Equalizer-Balken auf dem Live-Hintergrund.</summary>
    public bool ShowEqualizer { get; set; } = true;
    /// <summary>Nach welcher Musik-App sich Dock, Songtexte und Equalizer richten (auto, spotify, applemusic).</summary>
    public string MusicApp { get; set; } = "auto";
    /// <summary>GitHub-Repository für Updates ("besitzer/name"); leer = keine Updates.</summary>
    public string UpdateRepo
    {
        get => string.IsNullOrWhiteSpace(_updateRepo) ? Updater.DefaultRepo : _updateRepo;
        set => _updateRepo = value;
    }
    private string? _updateRepo;
    /// <summary>Beim Start und alle 6 Stunden nach Updates suchen.</summary>
    public bool AutoUpdateCheck { get; set; } = true;
    public bool HideWindowsTaskbar { get; set; } = true;
    public bool ShowClaude { get; set; } = true;
    public bool ShowMedia { get; set; } = true;
    public bool ShowWeather { get; set; } = true;
    public bool ShowStats { get; set; } = true;
    public bool ShowSystem { get; set; } = true;
    public bool ShowBluetooth { get; set; } = true;
    public bool ShowSound { get; set; } = true;
    public bool ShowFocus { get; set; } = true;
    public bool ShowPreviews { get; set; } = true;
    /// <summary>Einheitliche, abgerundete Kachel hinter jedem App-Symbol.</summary>
    public bool IconTiles { get; set; } = true;
    /// <summary>Akzentfarbe (Leuchtpunkte, Schalter …) weich aus dem aktuellen Album-Cover – in jedem Dock-Stil.</summary>
    public bool CoverAccent { get; set; } = true;
    /// <summary>Symbole gleiten beim Öffnen/Schließen von Apps, gestartete Apps hüpfen bis zum ersten Fenster.</summary>
    public bool AppAnimations { get; set; } = true;
    /// <summary>Dynamic Island: kurze Ereignis-Pille über dem Dock.</summary>
    public bool ShowIsland { get; set; } = true;
    /// <summary>Neuer Song erscheint kurz in der Dynamic Island.</summary>
    public bool IslandSongs { get; set; } = true;
    /// <summary>Download-Stapel im Dock.</summary>
    public bool ShowDownloads { get; set; } = true;
    /// <summary>Netzwerk-Tempo (Down/Up) im Systemmonitor.</summary>
    public bool ShowNetSpeed { get; set; } = true;
    /// <summary>Eigenes Dock auch auf weiteren Bildschirmen.</summary>
    public bool SecondaryDocks { get; set; } = true;
    /// <summary>Live-Hintergrund auch auf weiteren Bildschirmen.</summary>
    public bool WallpaperAllMonitors { get; set; } = true;
    /// <summary>Symbole des Infobereichs (Hintergrund-Apps) im Dock.</summary>
    public bool ShowTray { get; set; }
    /// <summary>Stand der Einstellungs-Umstellungen (einmalige Anpassungen bei Updates).</summary>
    public int SettingsVersion { get; set; }
    /// <summary>Tastenkürzel der Schnellsuche, z. B. "Alt+Space"; "Aus" = keins.</summary>
    public string SearchHotkey { get; set; } = "Alt+Space";
    /// <summary>Wie oft ein Treffer über die Schnellsuche geöffnet wurde (für die Reihenfolge).</summary>
    public Dictionary<string, int> SearchUsage { get; set; } = new();
    public int FocusMinutes { get; set; } = 25;
    public int BreakMinutes { get; set; } = 5;
    public string? WeatherCity { get; set; }
    public double? WeatherLat { get; set; }
    public double? WeatherLon { get; set; }
    public bool PinsInitialized { get; set; }
    public int PinImportVersion { get; set; }
    public bool DesktopWallpaper { get; set; } = true;
    public bool DesktopLyrics { get; set; } = true;
    /// <summary>Stil der Desktop-Widgets (glass, light, neon, minimal, aurora, terminal, pastel, cyber).</summary>
    public string DeskStyle { get; set; } = "glass";
    /// <summary>Design der großen Desktop-Uhr (standard, analog, flip, wort, ringe, stapel, segment, binaer).</summary>
    public string DeskClockDesign { get; set; } = "standard";
    public string LyricsStyle { get; set; } = "words";
    public string LyricsSize { get; set; } = "m";
    /// <summary>Schrift der Songtexte ("auto" = passend zum Stil).</summary>
    public string LyricsFont { get; set; } = "auto";
    /// <summary>Weitere Songtext-Quellen neben LRCLIB mitfragen.</summary>
    public bool LyricsExtraSources { get; set; } = true;
    /// <summary>Songtext-Verschiebung in Sekunden pro Song ("interpret|titel"), positiv = später.</summary>
    public Dictionary<string, double> LyricsOffsets { get; set; } = new();
    public Dictionary<string, DeskPlacement> DeskWidgets { get; set; } = new();
    public List<TodoItem> Todos { get; set; } = new();
    public List<PinnedApp> Pins { get; set; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");
    private static string BackupPath => Path.Combine(AppPaths.DataDir, "settings.bak.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static readonly object SaveGate = new();
    private static System.Threading.Timer? _retry;
    private static string? _unsaved;

    /// <summary>
    /// Lädt die Einstellungen. Ist die Datei kaputt oder leer (z. B. nach einem harten Neustart mitten im
    /// Speichern), kommt die Sicherung dran; die kaputte Datei wird zur Untersuchung aufgehoben statt überschrieben.
    /// </summary>
    /// <summary>
    /// true, wenn eine Einstellungsdatei da ist, aber nicht gelesen werden konnte (z. B. direkt nach dem
    /// Hochfahren). Dann wird nie gespeichert – sonst würden Standardwerte die echten Einstellungen überschreiben.
    /// </summary>
    public static bool LoadFailed { get; private set; }

    /// <summary>Lässt sich die Einstellungsdatei (oder Sicherung) jetzt lesen? Ohne Datei: true (erster Start).</summary>
    public static bool IsReadable()
    {
        bool any = false;
        foreach (var path in new[] { FilePath, BackupPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                any = true;
                var text = ReadShared(path);
                if (!string.IsNullOrWhiteSpace(text) && JsonSerializer.Deserialize<Settings>(text, Options) != null) return true;
            }
            catch { }
        }
        return !any;
    }

    /// <summary>Beim Start: bis zu <paramref name="max"/> warten, bis die Einstellungen lesbar sind.</summary>
    public static void WaitUntilReadable(TimeSpan max)
    {
        var until = DateTime.Now + max;
        int attempts = 0;
        while (true)
        {
            try { if (IsReadable()) break; }
            catch { }
            if (DateTime.Now >= until) break;
            attempts++;
            Thread.Sleep(500);
        }
        if (attempts > 0) Log.Write($"Einstellungen erst nach {attempts * 0.5:0.#} s lesbar (Start nach dem Hochfahren)");
    }

    public static Settings Load()
    {
        bool anyFile = false;
        foreach (var path in new[] { FilePath, BackupPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                anyFile = true;
                var text = ReadShared(path);
                if (string.IsNullOrWhiteSpace(text))
                {
                    Log.Write($"Einstellungen: {Path.GetFileName(path)} ist leer");
                    KeepBroken(path);
                    continue;
                }
                var settings = JsonSerializer.Deserialize<Settings>(text, Options);
                if (settings == null) continue;
                if (path == BackupPath) Log.Write("Einstellungen aus der Sicherung wiederhergestellt");
                return settings;
            }
            catch (Exception ex)
            {
                Log.Error("Einstellungen laden " + Path.GetFileName(path), ex);
                KeepBroken(path);
            }
        }
        if (anyFile)
        {
            LoadFailed = true;
            Log.Write("Einstellungen nicht lesbar – vorläufig Standardwerte, die Datei bleibt geschützt (kein Speichern)");
        }
        return new Settings();
    }

    private static string ReadShared(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(fs);
                return r.ReadToEnd();
            }
            catch (IOException) when (attempt < 8) { Thread.Sleep(100); }
        }
    }

    private static void KeepBroken(string path)
    {
        try { File.Copy(path, Path.Combine(AppPaths.DataDir, $"settings.kaputt-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true); }
        catch { }
    }

    /// <summary>
    /// Speichert ausfallsicher: erst in eine temporäre Datei (auf die Platte geschrieben), dann ausgetauscht –
    /// die vorige Fassung bleibt als settings.bak.json. Ist die Datei gerade gesperrt, wird es kurz darauf wiederholt.
    /// </summary>
    /// <summary>Testmodus: nie auf die echten Einstellungen schreiben (sonst überschreibt ein Test die des laufenden Docks).</summary>
    public static bool ReadOnly { get; set; }

    public void Save()
    {
        if (ReadOnly || LoadFailed) return; // nie Standardwerte über nicht lesbare echte Einstellungen schreiben
        string json;
        try { json = JsonSerializer.Serialize(this, Options); }
        catch (Exception ex)
        {
            Log.Error("Einstellungen umwandeln", ex);
            return;
        }
        lock (SaveGate)
        {
            _unsaved = json;
            if (TryWrite(json)) _unsaved = null;
            else _retry ??= new System.Threading.Timer(_ => RetryPending(), null, 2000, 3000);
        }
    }

    /// <summary>Beim Beenden/Abmelden: noch nicht geschriebene Einstellungen sicher ablegen.</summary>
    public static void Flush()
    {
        lock (SaveGate)
        {
            if (_unsaved != null && TryWrite(_unsaved)) _unsaved = null;
        }
    }

    private static void RetryPending()
    {
        lock (SaveGate)
        {
            if (_unsaved == null || TryWrite(_unsaved))
            {
                _unsaved = null;
                _retry?.Dispose();
                _retry = null;
            }
        }
    }

    private static bool TryWrite(string json)
    {
        var tmp = FilePath + ".tmp";
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, BackupPath, ignoreMetadataErrors: true);
                else File.Move(tmp, FilePath);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3)
                {
                    Log.Write($"Einstellungen gerade gesperrt ({ex.Message.Trim()}) – wird gleich nochmal versucht");
                    return false;
                }
                Thread.Sleep(60);
            }
            catch (Exception ex)
            {
                Log.Error("Einstellungen speichern", ex);
                return false;
            }
        }
        return false;
    }
}

/// <summary>
/// Autostart mit Windows: Eintrag unter HKCU\…\Run plus Freigabe unter …\Explorer\StartupApproved\Run
/// (dieselbe Liste wie in Einstellungen → Apps → Autostart). Ohne Freigabe startet Windows den Eintrag nicht.
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "TaskDock";
    private static readonly byte[] Enabled = { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    private static string ExePath => Environment.ProcessPath ?? "";
    public const string AutostartArg = "--autostart";
    private static string RunValue => $"\"{ExePath}\" {AutostartArg}";

    /// <summary>
    /// Start mit Windows: warten, bis der Datenordner wirklich les- und schreibbar ist und die Windows-Taskleiste
    /// steht. Direkt nach dem Anmelden klappt beides manchmal noch nicht – dann liefe das Dock mit
    /// Standardwerten, ohne Protokoll und ohne zu speichern.
    /// </summary>
    public static void WaitForSession(TimeSpan max)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? problem = null;
        while (sw.Elapsed < max)
        {
            problem = SessionProblem();
            if (problem == null) break;
            Thread.Sleep(1000);
        }
        if (problem != null) Log.Write($"Autostart: nach {sw.Elapsed.TotalSeconds:0} s noch nicht bereit ({problem}) – starte trotzdem");
        else if (sw.Elapsed.TotalSeconds >= 1) Log.Write($"Autostart: Sitzung nach {sw.Elapsed.TotalSeconds:0} s bereit");
    }

    private static string? SessionProblem()
    {
        try
        {
            var probe = Path.Combine(AppPaths.DataDir, "start-probe.tmp");
            File.WriteAllText(probe, DateTime.Now.ToString("O"));
            File.Delete(probe);
        }
        catch (Exception ex) { return "Datenordner: " + ex.GetType().Name; }
        if (!Settings.IsReadable()) return "Einstellungen nicht lesbar";
        if (Native.Win32.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero) return "Explorer-Taskleiste fehlt";
        return null;
    }

    public static bool IsEnabled()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is not string s || !s.Contains(ExePath, StringComparison.OrdinalIgnoreCase)) return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            // Gerade Zahl im ersten Byte = aktiviert, ungerade (z. B. 03) = in den Einstellungen ausgeschaltet
            return approved?.GetValue(ValueName) is not byte[] b || b.Length == 0 || b[0] % 2 == 0;
        }
        catch { return false; }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            using var approved = Registry.CurrentUser.CreateSubKey(ApprovedKey);
            if (enabled)
            {
                run.SetValue(ValueName, RunValue);
                approved.SetValue(ValueName, Enabled, RegistryValueKind.Binary);
            }
            else
            {
                run.DeleteValue(ValueName, false);
                approved.DeleteValue(ValueName, false);
            }
            Log.Write($"Autostart {(enabled ? "an" : "aus")}");
        }
        catch (Exception ex) { Log.Error("Autostart", ex); }
    }

    /// <summary>Beim Start: ist der Autostart an, die Windows-Freigabe ergänzen, falls sie fehlt.</summary>
    public static void RepairApproval()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is not string s || !s.Contains(ExePath, StringComparison.OrdinalIgnoreCase)) return;
            if (!s.Contains(AutostartArg, StringComparison.OrdinalIgnoreCase))
            {
                // ältere Fassung ohne --autostart: ergänzen, damit der Start nach dem Hochfahren abgesichert ist
                using var writable = Registry.CurrentUser.CreateSubKey(RunKey);
                writable.SetValue(ValueName, RunValue);
                Log.Write("Autostart-Eintrag aktualisiert (--autostart)");
            }
            using var approved = Registry.CurrentUser.CreateSubKey(ApprovedKey);
            if (approved.GetValue(ValueName) == null)
            {
                approved.SetValue(ValueName, Enabled, RegistryValueKind.Binary);
                Log.Write("Autostart-Freigabe ergänzt");
            }
        }
        catch (Exception ex) { Log.Error("Autostart-Freigabe", ex); }
    }
}
