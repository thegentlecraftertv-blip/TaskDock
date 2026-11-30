namespace TaskDock.Services;

/// <summary>
/// Selbsttests ohne Oberfläche. Laufen nur mit eigenem Datenordner (Umgebungsvariable TASKDOCK_DATA),
/// damit die echten Einstellungen nie angefasst werden. Ergebnisse stehen im log.txt dieses Ordners.
/// </summary>
internal static class SelfTest
{
    public static void RunSettings()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TASKDOCK_DATA")))
        {
            Log.Write("TEST abgebrochen: TASKDOCK_DATA ist nicht gesetzt");
            return;
        }
        var dir = AppPaths.DataDir;
        var main = Path.Combine(dir, "settings.json");
        var bak = Path.Combine(dir, "settings.bak.json");
        int ok = 0, failed = 0;
        void Check(string name, bool pass)
        {
            if (pass) ok++; else failed++;
            Log.Write($"TEST {(pass ? "ok  " : "FEHL")} {name}");
        }

        foreach (var f in Directory.GetFiles(dir, "settings*")) File.Delete(f);

        // 1) Speichern und Laden
        var s = new Settings { WeatherCity = "Teststadt", WeatherLat = 48.1, WeatherLon = 11.5, DockStyle = "neon" };
        s.Save();
        var l = Settings.Load();
        Check("Speichern/Laden: Ort bleibt", l.WeatherCity == "Teststadt" && l.WeatherLat == 48.1 && l.DockStyle == "neon");

        // 2) Zweites Speichern legt eine Sicherung der vorigen Fassung an
        l.DockStyle = "light";
        l.Save();
        Check("Sicherung angelegt", File.Exists(bak) && File.ReadAllText(bak).Contains("neon"));

        // 3) Kaputte Hauptdatei (abgebrochenes Schreiben) → Sicherung wird geladen, Ort bleibt
        File.WriteAllText(main, "{ \"WeatherCity\": \"Teststa");
        var r = Settings.Load();
        Check("Kaputte Datei → Sicherung", r.WeatherCity == "Teststadt");
        Check("Kaputte Datei aufgehoben", Directory.GetFiles(dir, "settings.kaputt-*.json").Length > 0);

        // 4) Leere Hauptdatei → Sicherung
        File.WriteAllText(main, "");
        var e = Settings.Load();
        Check("Leere Datei → Sicherung", e.WeatherCity == "Teststadt");

        // 5) Datei gesperrt (z. B. Editor/Virenscanner) → Speichern wird nachgeholt
        e.Save();
        e.DockStyle = "oled";
        using (var lockStream = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            e.Save(); // schlägt jetzt fehl und wird vorgemerkt
        }
        Settings.Flush();
        var after = Settings.Load();
        Check("Gesperrte Datei → nachgeholt", after.DockStyle == "oled" && after.WeatherCity == "Teststadt");

        // 6) Keine halbe temporäre Datei bleibt liegen
        Check("Keine .tmp-Reste", !File.Exists(main + ".tmp"));

        // 7) Testmodus schreibt nie
        Settings.ReadOnly = true;
        after.DockStyle = "cyber";
        after.Save();
        Settings.ReadOnly = false;
        Check("Testmodus schreibt nicht", Settings.Load().DockStyle == "oled");

        // 8) Beide Dateien nicht lesbar (wie direkt nach dem Hochfahren) → Standardwerte, aber nichts überschreiben
        var before = File.ReadAllText(main);
        Settings? fallback;
        using (new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None))
        using (new FileStream(bak, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check("Unlesbar → als nicht lesbar erkannt", !Settings.IsReadable());
            fallback = Settings.Load();
        }
        Check("Unlesbar → Schutz aktiv", Settings.LoadFailed && fallback.WeatherCity == null);
        fallback.DockStyle = "standard";
        fallback.Save();
        Check("Unlesbar → echte Datei nicht überschrieben", File.ReadAllText(main) == before);
        Check("Danach wieder lesbar", Settings.IsReadable());

        Log.Write($"TEST Einstellungen: {ok} ok, {failed} fehlgeschlagen");
    }
}
