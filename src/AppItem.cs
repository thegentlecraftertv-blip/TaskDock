using System.ComponentModel;
using System.Windows.Media;
using TaskDock.Services;

namespace TaskDock;

/// <summary>Ein App-Symbol im Dock: angeheftet und/oder mit offenen Fenstern.</summary>
public sealed class AppItem : INotifyPropertyChanged
{
    private static readonly Brush ActiveBrush = Frozen(Color.FromRgb(0x60, 0xCD, 0xFF));
    private static readonly Brush RunningBrush = Frozen(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));

    private string _signature = "";

    public AppItem(string key) => Key = key;

    public string Key { get; }
    public string Name { get; set; } = "";
    public string? ExePath { get; set; }
    public string? Aumid { get; set; }
    public string? LaunchPath { get; set; }
    public PinnedApp? Pin { get; set; }
    public bool IsPinned => Pin != null;
    public ImageSource? Icon { get; set; }
    public List<WindowInfo> Windows { get; } = new();
    public bool IsActive { get; private set; }

    public bool IsRunning => Windows.Count > 0;
    public double IndicatorWidth => IsActive ? 16 : IsRunning ? 6 : 0;
    public Brush IndicatorBrush =>
        System.Windows.Application.Current?.TryFindResource(IsActive ? "IndicatorActive" : "IndicatorRunning") as Brush
        ?? (IsActive ? ActiveBrush : RunningBrush);
    public string Initial => string.IsNullOrEmpty(Name) ? "?" : Name[..1].ToUpperInvariant();

    /// <summary>Einheitliche Kachel hinter dem Symbol (Einstellung "Symbol-Kacheln").</summary>
    public static bool TilesEnabled { get; set; } = true;

    private Brush? _tile;
    private ImageSource? _tileFor;

    /// <summary>Abgerundete Kachel in der Farbe des Symbols (weicher Verlauf) – null, wenn ausgeschaltet.</summary>
    public Brush? TileBrush
    {
        get
        {
            if (!TilesEnabled || Icon == null) return null;
            if (_tile != null && ReferenceEquals(_tileFor, Icon)) return _tile;
            _tileFor = Icon;
            _tile = MakeTile(Icon as System.Windows.Media.Imaging.BitmapSource);
            return _tile;
        }
    }

    private static Brush MakeTile(System.Windows.Media.Imaging.BitmapSource? icon)
    {
        Color c = Color.FromRgb(0x8A, 0x90, 0xA0);
        try
        {
            var palette = Palette.FromImage(icon, 4);
            if (palette.Length > 0)
                c = palette.OrderByDescending(p => Math.Max(p.R, Math.Max(p.G, p.B)) - Math.Min(p.R, Math.Min(p.G, p.B))).First();
        }
        catch { }
        var g = new LinearGradientBrush(Color.FromArgb(0x5C, c.R, c.G, c.B), Color.FromArgb(0x24, c.R, c.G, c.B), 90);
        g.Freeze();
        return g;
    }

    /// <summary>Bei eingeschalteter Fenstervorschau ersetzt die Vorschau den Tooltip.</summary>
    public static bool PreviewsEnabled { get; set; }

    public string? ToolTipText => Windows.Count switch
    {
        0 => Name,
        _ when PreviewsEnabled => null,
        1 => Windows[0].Title,
        _ => $"{Name} – {Windows.Count} Fenster",
    };

    public bool MatchesAumid(WindowInfo w) =>
        Aumid != null && w.Aumid != null && string.Equals(Aumid, w.Aumid, StringComparison.OrdinalIgnoreCase);

    public bool MatchesExe(WindowInfo w) =>
        ExePath != null && w.ExePath != null && string.Equals(ExePath, w.ExePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Verknüpfungen auf Starter-Programme (z. B. Discord\Update.exe) passen auch zu Fenstern,
    /// deren EXE im selben Programmordner liegt (Discord\app-1.0.9270\Discord.exe).
    /// </summary>
    public bool MatchesLauncherFolder(WindowInfo w)
    {
        if (ExePath == null || w.ExePath == null) return false;
        var dir = Path.GetDirectoryName(ExePath);
        if (string.IsNullOrEmpty(dir)) return false;
        dir = dir.TrimEnd('\\') + "\\";
        if (dir.Count(c => c == '\\') < 3) return false; // zu allgemein, z. B. "C:\Program Files\"
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        if (dir.StartsWith(windir, StringComparison.OrdinalIgnoreCase)) return false;
        return w.ExePath.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    public void BeginUpdate() => Windows.Clear();

    public void EndUpdate(IntPtr foreground)
    {
        IsActive = Windows.Any(w => w.Hwnd == foreground);
        var sig = IsActive + "|" + string.Join("|", Windows.Select(w => w.Hwnd + ":" + w.Title)) + "|" + (Icon != null);
        if (sig == _signature) return;
        _signature = sig;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    /// <summary>Alle Anzeigen neu binden (z. B. nach neuem Icon).</summary>
    public void NotifyChanged() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

    public event PropertyChangedEventHandler? PropertyChanged;

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
