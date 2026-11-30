using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Media;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Search;

public enum ResultKind { App, Window, File, Setting, Calc, Web, Command }

/// <summary>Ein Treffer in der Schnellsuche.</summary>
public sealed class SearchResult : INotifyPropertyChanged
{
    private bool _selected;
    private ImageSource? _icon;

    public required string Key { get; init; }
    public required string Title { get; init; }
    public string Subtitle { get; init; } = "";
    public ResultKind Kind { get; init; }
    public required Action Run { get; init; }
    /// <summary>Wird beim ersten Anzeigen geladen (Symbol aus der Shell).</summary>
    public Func<ImageSource?>? LoadIcon { get; init; }
    public string Glyph { get; init; } = "";
    public int Score { get; set; }

    public string KindText => Kind switch
    {
        ResultKind.App => "App",
        ResultKind.Window => "Fenster",
        ResultKind.File => "Zuletzt",
        ResultKind.Setting => "Einstellung",
        ResultKind.Calc => "Ergebnis",
        ResultKind.Web => "Web",
        _ => "TaskDock",
    };

    public ImageSource? Icon
    {
        get
        {
            if (_icon == null && LoadIcon != null)
            {
                try { _icon = LoadIcon(); } catch { }
            }
            return _icon;
        }
    }

    public bool HasIcon => Icon != null;

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Sammelt, was die Schnellsuche findet: installierte Apps (wie im Startmenü, inkl. Store-Apps),
/// offene Fenster, zuletzt benutzte Dateien, Windows-Einstellungen, Rechnen und Websuche.
/// </summary>
internal sealed class SearchIndex
{
    private sealed record AppEntry(string Name, string ParsingName);
    private sealed record FileEntry(string Name, string Path);

    private List<AppEntry> _apps = new();
    private List<FileEntry> _files = new();
    private DateTime _builtAt = DateTime.MinValue;
    private bool _building;
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Updated;

    private static readonly (string Name, string Uri, string Words)[] WindowsSettings =
    {
        ("Bluetooth & Geräte", "ms-settings:bluetooth", "bluetooth geräte kopfhörer maus"),
        ("Sound", "ms-settings:sound", "ton audio lautstärke lautsprecher mikrofon"),
        ("Bildschirm", "ms-settings:display", "anzeige monitor auflösung skalierung hdr"),
        ("WLAN", "ms-settings:network-wifi", "wifi wlan internet"),
        ("Netzwerk & Internet", "ms-settings:network", "netzwerk ethernet vpn"),
        ("Installierte Apps", "ms-settings:appsfeatures", "apps programme deinstallieren"),
        ("Autostart-Apps", "ms-settings:startupapps", "autostart start"),
        ("Windows Update", "ms-settings:windowsupdate", "update aktualisierung"),
        ("Hintergrund", "ms-settings:personalization-background", "personalisierung wallpaper hintergrundbild"),
        ("Farben & Design", "ms-settings:colors", "dunkel hell modus farbe"),
        ("Maus", "ms-settings:mousetouchpad", "maus zeiger touchpad"),
        ("Energie & Akku", "ms-settings:powersleep", "energie akku strom ruhezustand"),
        ("Benachrichtigungen", "ms-settings:notifications", "benachrichtigungen nicht stören"),
        ("Speicher", "ms-settings:storagesense", "speicher festplatte platz"),
        ("Datum & Uhrzeit", "ms-settings:dateandtime", "datum uhrzeit zeitzone"),
        ("Standard-Apps", "ms-settings:defaultapps", "standard browser"),
        ("Drucker & Scanner", "ms-settings:printers", "drucker scanner"),
        ("Gaming", "ms-settings:gaming-gamebar", "spiele game bar xbox"),
        ("Datenschutz", "ms-settings:privacy", "datenschutz kamera mikrofon berechtigungen"),
    };

    /// <summary>Index im Hintergrund (neu) aufbauen, wenn er älter als 10 Minuten ist.</summary>
    public void EnsureFresh()
    {
        if (_building || (DateTime.Now - _builtAt).TotalMinutes < 10) return;
        _building = true;
        // Die Shell-Ordner (shell:AppsFolder) brauchen einen STA-Thread
        var thread = new Thread(() =>
        {
            var apps = LoadApps();
            var files = LoadRecentFiles();
            System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (apps.Count > 0) _apps = apps;
                _files = files;
                _builtAt = DateTime.Now;
                _building = false;
                Log.Write($"Schnellsuche: {_apps.Count} Apps, {_files.Count} Dateien");
                Updated?.Invoke();
            });
        }) { IsBackground = true, Name = "Suchindex" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static List<AppEntry> LoadApps()
    {
        var list = new List<AppEntry>();
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return list;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in folder.Items())
            {
                string name = item.Name;
                string path = item.Path;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;
                if (path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue; // Web-Links im Startmenü
                list.Add(new AppEntry(name, path));
            }
        }
        catch (Exception ex) { Log.Error("Schnellsuche Apps", ex); }
        return list.GroupBy(a => a.Name + "|" + a.ParsingName, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    private static List<FileEntry> LoadRecentFiles()
    {
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            return new DirectoryInfo(dir).EnumerateFiles("*.lnk")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(250)
                .Select(f => new FileEntry(Path.GetFileNameWithoutExtension(f.Name), f.FullName))
                .ToList();
        }
        catch { return new(); }
    }

    // ------------------------------------------------------------------ Suchen

    public List<SearchResult> Search(string query, Settings settings, Action openSettings)
    {
        query = query.Trim();
        var results = new List<SearchResult>();
        if (query.Length == 0) return RecentlyUsed(settings, openSettings);

        // Rechnen
        if (TryCalculate(query, out var value))
        {
            results.Add(new SearchResult
            {
                Key = "calc",
                Title = "= " + value,
                Subtitle = "Enter kopiert das Ergebnis",
                Kind = ResultKind.Calc,
                Glyph = "",
                Score = 10_000,
                Run = () => System.Windows.Clipboard.SetText(value),
            });
        }

        foreach (var app in _apps)
        {
            int s = Score(app.Name, query);
            if (s <= 0) continue;
            results.Add(AppResult(app, s + 60 + Boost(settings, "app:" + app.ParsingName)));
        }

        foreach (var w in WindowEnumerator.GetTaskbarWindows())
        {
            int s = Score(w.Title, query);
            if (s <= 0) continue;
            var hwnd = w.Hwnd;
            var exe = w.ExePath;
            results.Add(new SearchResult
            {
                Key = "win:" + hwnd,
                Title = w.Title,
                Subtitle = "Offenes Fenster – wechseln",
                Kind = ResultKind.Window,
                Glyph = "",
                Score = s + 40,
                LoadIcon = () => ShellInterop.GetWindowIcon(hwnd) ?? (exe != null ? Icon("exe:" + exe, exe) : null),
                Run = () => AppLauncher.Activate(hwnd),
            });
        }

        foreach (var (name, uri, words) in WindowsSettings)
        {
            int s = Math.Max(Score(name, query), Score(words, query) - 80);
            if (s <= 0) continue;
            results.Add(new SearchResult
            {
                Key = "set:" + uri,
                Title = name,
                Subtitle = "Windows-Einstellungen",
                Kind = ResultKind.Setting,
                Glyph = "",
                Score = s + Boost(settings, "set:" + uri),
                Run = () => Start(uri),
            });
        }

        int taskDock = Math.Max(Score("TaskDock-Einstellungen", query), Score("einstellungen dock taskleiste", query) - 60);
        if (taskDock > 0)
        {
            results.Add(new SearchResult
            {
                Key = "cmd:settings",
                Title = "TaskDock-Einstellungen",
                Subtitle = "Dock, Widgets, Desktop und Suche einstellen",
                Kind = ResultKind.Command,
                Glyph = "",
                Score = taskDock + 30 + Boost(settings, "cmd:settings"),
                Run = openSettings,
            });
        }

        foreach (var file in _files)
        {
            int s = Score(file.Name, query);
            if (s <= 0) continue;
            var path = file.Path;
            results.Add(new SearchResult
            {
                Key = "file:" + path,
                Title = file.Name,
                Subtitle = "Zuletzt verwendet",
                Kind = ResultKind.File,
                Glyph = "",
                Score = s - 60 + Boost(settings, "file:" + path),
                LoadIcon = () => Icon("lnk:" + path, path),
                Run = () => Start(path),
            });
        }

        var top = results.OrderByDescending(r => r.Score).ThenBy(r => r.Title.Length).Take(8).ToList();
        top.Add(new SearchResult
        {
            Key = "web",
            Title = $"„{query}“ im Web suchen",
            Subtitle = "Öffnet den Browser",
            Kind = ResultKind.Web,
            Glyph = "",
            Run = () => Start("https://www.google.com/search?q=" + Uri.EscapeDataString(query)),
        });
        return top;
    }

    /// <summary>Leere Suche: zuletzt über die Suche gestartete Einträge.</summary>
    private List<SearchResult> RecentlyUsed(Settings settings, Action openSettings)
    {
        var list = new List<SearchResult>();
        foreach (var (key, _) in settings.SearchUsage.OrderByDescending(kv => kv.Value).Take(6))
        {
            if (key.StartsWith("app:"))
            {
                var app = _apps.FirstOrDefault(a => "app:" + a.ParsingName == key);
                if (app != null) list.Add(AppResult(app, 0));
            }
        }
        return list;
    }

    private SearchResult AppResult(AppEntry app, int score) => new()
    {
        Key = "app:" + app.ParsingName,
        Title = app.Name,
        Subtitle = "App",
        Kind = ResultKind.App,
        Glyph = "",
        Score = score,
        LoadIcon = () => Icon("app:" + app.ParsingName, @"shell:AppsFolder\" + app.ParsingName),
        Run = () => AppLauncher.Launch(@"shell:AppsFolder\" + app.ParsingName, null, null),
    };

    private ImageSource? Icon(string key, string parsingName)
    {
        if (_icons.TryGetValue(key, out var icon)) return icon;
        icon = ShellInterop.GetShellIcon(parsingName, 64);
        _icons[key] = icon;
        return icon;
    }

    private static int Boost(Settings settings, string key) =>
        settings.SearchUsage.TryGetValue(key, out int n) ? Math.Min(250, n * 30) : 0;

    private static void Start(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Suche starten " + target, ex); }
    }

    // ------------------------------------------------------------------ Bewertung

    private static readonly char[] Separators = { ' ', '-', '_', '.', '(', ')', '–', '|', ':' };

    /// <summary>Wie gut passt der Name zur Eingabe? 0 = gar nicht.</summary>
    internal static int Score(string name, string query)
    {
        var n = name.ToLowerInvariant();
        var q = query.ToLowerInvariant();
        if (n == q) return 1000;
        if (n.StartsWith(q)) return 900 - Math.Min(200, n.Length);
        var words = n.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w.StartsWith(q))) return 700 - Math.Min(200, n.Length);
        if (q.Length >= 2 && n.Contains(q)) return 500 - Math.Min(200, n.Length);
        if (q.Length >= 2 && new string(words.Select(w => w[0]).ToArray()).StartsWith(q)) return 450;
        if (q.Length >= 2)
        {
            // Wortanfänge plus direkt folgende Buchstaben (z. B. "vsco" → "Visual Studio Code", "obs" → "OBS Studio")
            int qi = 0, prev = -2;
            for (int i = 0; i < n.Length && qi < q.Length; i++)
            {
                bool wordStart = i == 0 || Separators.Contains(n[i - 1]) || (char.IsUpper(name[i]) && char.IsLower(name[i - 1]));
                if (n[i] == q[qi] && (wordStart || prev == i - 1))
                {
                    qi++;
                    prev = i;
                }
            }
            if (qi == q.Length) return 300;
        }
        return 0;
    }

    private static readonly Regex PercentOf = new(@"^\s*(.+?)\s*%\s*(von|of)\s+(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Rechner der Schnellsuche: + − * / ^, Klammern, x/× als Mal, ÷, "20 %" (= 0,2), "20 % von 85",
    /// wurzel(…)/sqrt(…), pi. Nur wenn wirklich gerechnet wird (Operator oder Funktion), sonst keine Rechnung.
    /// </summary>
    internal static bool TryCalculate(string query, out string result)
    {
        result = "";
        var q = query.Trim().TrimStart('=').Trim();
        if (q.Length == 0 || !q.Any(char.IsDigit)) return false;
        try
        {
            double value;
            var m = PercentOf.Match(q);
            if (m.Success)
            {
                if (!CalcParser.TryEval(m.Groups[1].Value, out var pct) || !CalcParser.TryEval(m.Groups[3].Value, out var of)) return false;
                value = pct / 100 * of;
            }
            else
            {
                bool hasOp = q.Any(c => "+-*/%^×÷()".Contains(c)) || Regex.IsMatch(q, @"\d\s*[xX]\s*\d|sqrt|wurzel|\bpi\b", RegexOptions.IgnoreCase);
                if (!hasOp || q.StartsWith('-') && !q[1..].Any(c => "+-*/%^×÷x(".Contains(c))) return false; // "-5" allein ist keine Rechnung
                if (!CalcParser.TryEval(q, out value)) return false;
            }
            if (double.IsNaN(value) || double.IsInfinity(value)) return false;
            result = Math.Round(value, 10).ToString("#,0.##########", CultureInfo.CurrentCulture);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Kleiner Ausdrucks-Parser (rekursiver Abstieg) – rechnet sicher, ohne fremden Code auszuführen.</summary>
    private sealed class CalcParser
    {
        private readonly string _s;
        private int _i;

        private CalcParser(string s) => _s = s;

        public static bool TryEval(string text, out double value)
        {
            value = 0;
            var s = text.ToLowerInvariant().Replace("×", "*").Replace("÷", "/").Replace(":", "/").Replace("wurzel", "sqrt")
                .Replace("π", "pi").Replace(" ", "");
            s = Regex.Replace(s, @"(?<=[\d)])x(?=[\d(.,])", "*");
            // Zahlen: Komma und Punkt sind Dezimalzeichen
            s = s.Replace(',', '.');
            var p = new CalcParser(s);
            try
            {
                value = p.Expr();
                return p._i == s.Length;
            }
            catch { return false; }
        }

        private char Peek => _i < _s.Length ? _s[_i] : '\0';

        private double Expr()
        {
            double v = Term();
            while (Peek is '+' or '-')
            {
                char op = _s[_i++];
                double r = Term();
                v = op == '+' ? v + r : v - r;
            }
            return v;
        }

        private double Term()
        {
            double v = Power();
            while (Peek is '*' or '/')
            {
                char op = _s[_i++];
                double r = Power();
                v = op == '*' ? v * r : v / r;
            }
            return v;
        }

        private double Power()
        {
            double b = Unary();
            if (Peek == '^')
            {
                _i++;
                return Math.Pow(b, Power()); // rechtsassoziativ
            }
            return b;
        }

        private double Unary()
        {
            if (Peek == '-') { _i++; return -Unary(); }
            if (Peek == '+') { _i++; return Unary(); }
            return Postfix();
        }

        private double Postfix()
        {
            double v = Atom();
            while (Peek == '%') { _i++; v /= 100; }
            return v;
        }

        private double Atom()
        {
            if (Peek == '(')
            {
                _i++;
                double v = Expr();
                if (Peek != ')') throw new FormatException();
                _i++;
                return v;
            }
            if (_s.AsSpan(_i).StartsWith("sqrt"))
            {
                _i += 4;
                return Math.Sqrt(Atom());
            }
            if (_s.AsSpan(_i).StartsWith("pi"))
            {
                _i += 2;
                return Math.PI;
            }
            int start = _i;
            while (char.IsDigit(Peek) || Peek == '.') _i++;
            if (start == _i) throw new FormatException();
            return double.Parse(_s.AsSpan(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
