using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace TaskDock.Services;

/// <summary>
/// Auto-Updater über GitHub-Releases. Fragt die neueste Release-Version ab (öffentliche GitHub-API, ohne Konto),
/// lädt bei einer neueren Version die TaskDock.exe herunter, prüft die SHA-256-Prüfsumme (Datei
/// "TaskDock.exe.sha256" im selben Release) und tauscht die Datei aus, sobald TaskDock beendet ist.
/// </summary>
internal sealed class Updater
{
    public sealed record Release(Version Version, string Tag, string ExeUrl, string? HashUrl, string Notes, long Size);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("TaskDock-Updater/" + Current.ToString(3));
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>Repository der Releases ("besitzer/name"). Leer = Updater aus.</summary>
    public const string DefaultRepo = "thegentlecraftertv-blip/TaskDock";

    public static Version Current => typeof(Updater).Assembly.GetName().Version ?? new Version(1, 0, 0);

    public Release? Available { get; private set; }
    public event Action? AvailableChanged;

    /// <summary>Neueste Release-Version abfragen. Gibt sie zurück, wenn sie neuer ist als die laufende.</summary>
    public async Task<Release?> CheckAsync(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo)) return null;
        try
        {
            using var resp = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest");
            if (!resp.IsSuccessStatusCode)
            {
                Log.Write($"Update-Prüfung: GitHub antwortet {(int)resp.StatusCode}");
                return null;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
            string? exe = null, hash = null;
            long size = 0;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                var url = a.GetProperty("browser_download_url").GetString();
                if (name.Equals("TaskDock.exe", StringComparison.OrdinalIgnoreCase))
                {
                    exe = url;
                    size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                }
                else if (name.Equals("TaskDock.exe.sha256", StringComparison.OrdinalIgnoreCase)) hash = url;
            }
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            Log.Write($"Update-Prüfung: neueste Version {version}, laufend {Current.ToString(3)}");
            if (exe == null || version <= Current) return null;
            Available = new Release(version, tag, exe, hash, notes, size);
            AvailableChanged?.Invoke();
            return Available;
        }
        catch (Exception ex)
        {
            Log.Write($"Update-Prüfung fehlgeschlagen: {ex.Message.Trim()}");
            return null;
        }
    }

    /// <summary>TaskDock beenden und gleich danach neu starten (wartet, bis dieser Prozess wirklich weg ist).</summary>
    public static void RestartApp(Action exitApp)
    {
        try
        {
            var current = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt");
            var dir = Path.Combine(Path.GetTempPath(), "TaskDock-Update");
            Directory.CreateDirectory(dir);
            var script = Path.Combine(dir, "restart.cmd");
            int pid = Environment.ProcessId;
            File.WriteAllText(script,
                "@echo off\r\n" +
                ":wait\r\n" +
                $"tasklist /FI \"PID eq {pid}\" | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
                $"start \"\" \"{current}\"\r\n" +
                "del \"%~f0\"\r\n");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            exitApp();
        }
        catch (Exception ex) { Log.Error("Neustart", ex); }
    }

    /// <summary>Testmodus: neueste Release laden und die Prüfsumme kontrollieren – ohne etwas zu installieren.</summary>
    public static async Task VerifyLatestAsync(string repo)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest"));
            var root = doc.RootElement;
            string? exe = null, hash = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (name.Equals("TaskDock.exe", StringComparison.OrdinalIgnoreCase)) exe = a.GetProperty("browser_download_url").GetString();
                if (name.Equals("TaskDock.exe.sha256", StringComparison.OrdinalIgnoreCase)) hash = a.GetProperty("browser_download_url").GetString();
            }
            Log.Write($"UPDATE-TEST: Release {root.GetProperty("tag_name").GetString()}, EXE {(exe != null ? "da" : "fehlt")}, Prüfsumme {(hash != null ? "da" : "fehlt")}");
            if (exe == null || hash == null) return;
            var bytes = await Http.GetByteArrayAsync(exe);
            var expected = (await Http.GetStringAsync(hash)).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            Log.Write($"UPDATE-TEST: {bytes.Length / 1048576} MB geladen, Prüfsumme {(expected == actual ? "stimmt" : "FALSCH")}");
        }
        catch (Exception ex) { Log.Error("UPDATE-TEST", ex); }
    }

    /// <summary>
    /// Lädt das Update, prüft es und bereitet den Austausch vor. Danach beendet sich TaskDock; ein kleines
    /// Skript wartet, ersetzt die EXE und startet die neue Version.
    /// </summary>
    public async Task<bool> InstallAsync(Release release, Action exitApp)
    {
        try
        {
            var current = Environment.ProcessPath ?? throw new InvalidOperationException("Programmpfad unbekannt");
            var dir = Path.Combine(Path.GetTempPath(), "TaskDock-Update");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "TaskDock.exe");
            Log.Write($"Update {release.Version}: wird geladen");
            var bytes = await Http.GetByteArrayAsync(release.ExeUrl);
            if (release.Size > 0 && bytes.Length != release.Size) throw new InvalidDataException("Download unvollständig");

            if (release.HashUrl != null)
            {
                var expected = (await Http.GetStringAsync(release.HashUrl)).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
                var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (expected != actual) throw new InvalidDataException("Prüfsumme stimmt nicht – Update verworfen");
            }
            await File.WriteAllBytesAsync(file, bytes);

            // Austausch-Skript: warten bis TaskDock beendet ist, ersetzen, neu starten
            var script = Path.Combine(dir, "update.cmd");
            int pid = Environment.ProcessId;
            File.WriteAllText(script,
                "@echo off\r\n" +
                ":wait\r\n" +
                $"tasklist /FI \"PID eq {pid}\" | find \"{pid}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
                $"copy /y \"{file}\" \"{current}\" >nul\r\n" +
                $"start \"\" \"{current}\"\r\n" +
                "del \"%~f0\"\r\n");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            Log.Write($"Update {release.Version}: wird nach dem Beenden installiert");
            exitApp();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Update installieren", ex);
            return false;
        }
    }
}
