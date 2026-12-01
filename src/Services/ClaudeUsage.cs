using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskDock.Services;

/// <summary>Ein Limit-Fenster von Claude (5 Stunden oder 7 Tage).</summary>
public sealed record UsageWindow(double UsedPercent, DateTimeOffset ResetsAt);

/// <summary>
/// Nutzungs-Limits deines Claude-Abos (Pro/Max). Claude Code gibt sie offiziell an ein Statuszeilen-Skript weiter
/// ("rate_limits" – nur für claude.ai-Abos, erst nach der ersten Antwort einer Sitzung). TaskDock legt dafür ein
/// kleines Skript an, das die Werte in eine Datei schreibt und eine kurze Statuszeile ausgibt; das Widget liest
/// nur diese Datei. Es wird nichts verschickt, und Anmeldedaten werden nie gelesen.
/// Verbunden wird nur auf Knopfdruck in den Einstellungen (ändert ~/.claude/settings.json, mit Sicherung).
/// </summary>
internal static class ClaudeUsage
{
    // Bewusst nicht unter %APPDATA%: Claude Code läuft oft in der Claude-App, und die bekommt von Windows
    // einen umgeleiteten %APPDATA%-Ordner – TaskDock fände die Werte dort nie.
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "taskdock");
    public static string DataFile => Path.Combine(Dir, "claude-usage.json");
    public static string ScriptFile => Path.Combine(Dir, "claude-statusline.ps1");
    private static string ClaudeSettings =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");

    /// <summary>Beim Start: eine ältere Verbindung (Skript unter %APPDATA%) auf den neuen Ort umstellen.</summary>
    public static void MigrateIfNeeded()
    {
        try
        {
            if (!IsConnected()) return;
            var cmd = JsonNode.Parse(File.ReadAllText(ClaudeSettings))?["statusLine"]?["command"]?.GetValue<string>();
            if (cmd != null && !cmd.Contains(ScriptFile, StringComparison.OrdinalIgnoreCase)) Connect();
        }
        catch (Exception ex) { Log.Error("Claude-Limits umstellen", ex); }
    }

    public static (UsageWindow? FiveHour, UsageWindow? Week, DateTimeOffset At)? Read()
    {
        try
        {
            if (!File.Exists(DataFile)) return null;
            var node = JsonNode.Parse(File.ReadAllText(DataFile));
            var limits = node?["rate_limits"];
            if (limits == null) return null;
            var at = DateTimeOffset.FromUnixTimeSeconds(node!["at"]?.GetValue<long>() ?? 0);
            var now = DateTimeOffset.Now;
            UsageWindow? Window(string name)
            {
                var w = limits[name];
                if (w?["used_percentage"] is not JsonNode used || w["resets_at"] is not JsonNode reset) return null;
                var resetsAt = DateTimeOffset.FromUnixTimeSeconds(reset.GetValue<long>());
                return resetsAt <= now ? null : new UsageWindow(used.GetValue<double>(), resetsAt); // abgelaufen = neues Fenster
            }
            return (Window("five_hour"), Window("seven_day"), at);
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- Verbinden

    private const string Script = """
        # TaskDock: gibt die Claude-Limits an TaskDock weiter und zeigt eine kurze Statuszeile.
        $raw = [Console]::In.ReadToEnd()
        try { $j = $raw | ConvertFrom-Json } catch { exit 0 }
        $file = '@@FILE@@'
        if ($j.rate_limits) {
            $out = @{ at = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds(); rate_limits = $j.rate_limits } | ConvertTo-Json -Depth 6 -Compress
            try { [IO.File]::WriteAllText($file, $out) } catch { }
        }
        $parts = @()
        if ($j.model.display_name) { $parts += $j.model.display_name }
        if ($j.rate_limits.five_hour) { $parts += ('5h ' + [math]::Round($j.rate_limits.five_hour.used_percentage) + '%') }
        if ($j.rate_limits.seven_day) { $parts += ('7T ' + [math]::Round($j.rate_limits.seven_day.used_percentage) + '%') }
        [Console]::Out.Write(($parts -join ' | '))
        """;

    private static string Command => $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{ScriptFile}\"";

    /// <summary>Ist die Statuszeile von Claude Code mit TaskDock verbunden?</summary>
    public static bool IsConnected()
    {
        try
        {
            if (!File.Exists(ClaudeSettings)) return false;
            var cmd = JsonNode.Parse(File.ReadAllText(ClaudeSettings))?["statusLine"]?["command"]?.GetValue<string>();
            return cmd != null && cmd.Contains("claude-statusline.ps1", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Hat Claude Code schon eine eigene (fremde) Statuszeile?</summary>
    public static string? OtherStatusLine()
    {
        try
        {
            if (!File.Exists(ClaudeSettings)) return null;
            var cmd = JsonNode.Parse(File.ReadAllText(ClaudeSettings))?["statusLine"]?["command"]?.GetValue<string>();
            return cmd != null && !cmd.Contains("claude-statusline.ps1", StringComparison.OrdinalIgnoreCase) ? cmd : null;
        }
        catch { return null; }
    }

    /// <summary>Skript anlegen und als Statuszeile eintragen (vorher Sicherung von settings.json).</summary>
    public static void Connect()
    {
        Directory.CreateDirectory(Dir);
        // mit BOM, damit Windows PowerShell Umlaute im Pfad richtig liest
        File.WriteAllText(ScriptFile, Script.Replace("@@FILE@@", DataFile.Replace("'", "''")), new UTF8Encoding(true));
        var root = ReadClaudeSettings();
        root["statusLine"] = new JsonObject { ["type"] = "command", ["command"] = Command, ["padding"] = 0 };
        WriteClaudeSettings(root);
        Log.Write("Claude-Limits: Statuszeile verbunden");
    }

    /// <summary>Eintrag wieder entfernen (nur wenn er von TaskDock ist).</summary>
    public static void Disconnect()
    {
        var root = ReadClaudeSettings();
        if (root["statusLine"]?["command"]?.GetValue<string>() is string cmd && cmd.Contains("claude-statusline.ps1", StringComparison.OrdinalIgnoreCase))
        {
            root.Remove("statusLine");
            WriteClaudeSettings(root);
        }
        try { File.Delete(DataFile); } catch { }
        Log.Write("Claude-Limits: Statuszeile getrennt");
    }

    private static JsonObject ReadClaudeSettings()
    {
        if (!File.Exists(ClaudeSettings)) return new JsonObject();
        var text = File.ReadAllText(ClaudeSettings);
        // Lässt sich die Datei nicht lesen, lieber abbrechen als sie zu überschreiben
        return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
               ?? throw new InvalidDataException("settings.json von Claude Code ist kein JSON-Objekt");
    }

    private static void WriteClaudeSettings(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ClaudeSettings)!);
        if (File.Exists(ClaudeSettings)) File.Copy(ClaudeSettings, ClaudeSettings + ".taskdock-backup", overwrite: true);
        File.WriteAllText(ClaudeSettings, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
