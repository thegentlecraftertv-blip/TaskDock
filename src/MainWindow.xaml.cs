using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock;

public partial class MainWindow : Window
{
    public const string WindowTitle = "TaskDock-Dock-Window";
    private const int WM_SETTINGCHANGE = 0x001A;
    private const long SPI_SETWORKAREA = 0x002F;

    private const double DockHeight = 56, OuterGap = 8, InnerGap = 4, SideMargin = 12, IconDip = 28;

    private static readonly HashSet<string> NotFullscreenClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "MultitaskingViewFrame", "ForegroundStaging", "TopLevelWindowForOverflowXamlIsland",
    };

    private readonly Settings _settings;
    private readonly bool _forceNoHide;
    private readonly string? _snapshotPath;
    private readonly TaskbarHider _hider = new();
    private readonly ObservableCollection<AppItem> _apps = new();
    private readonly Dictionary<string, string> _nameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _positionDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _previewDelay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private PreviewWindow? _preview;
    private AppItem? _hoverApp;
    private FrameworkElement? _hoverButton;

    private IntPtr _hwnd;
    private AppBar? _appBar;
    private Desktop.DesktopHost? _desktop;
    private WindowTracker? _tracker;
    private uint _taskbarCreatedMsg;
    private double _scale = 1;
    private bool _fullscreenHidden, _dragging, _cleanedUp;

    public MainWindow(bool forceNoHide, string? snapshotPath = null)
    {
        _forceNoHide = forceNoHide || snapshotPath != null;
        _snapshotPath = snapshotPath;
        _settings = Settings.Load();
        MediaService.Instance.SetPreferred(_settings.MusicApp);
        if (_settings.SettingsVersion < 1)
        {
            // 1.0.5: Infobereich-Symbole sind standardmäßig aus dem Dock entfernt
            _settings.ShowTray = false;
            _settings.SettingsVersion = 1;
            _settings.Save();
        }
        if (_settings.PinImportVersion < PinImporter.ImportVersion)
        {
            // Pins aus der Windows-Taskleiste übernehmen; selbst angeheftete Apps bleiben hinten erhalten
            var imported = PinImporter.ImportFromWindows();
            foreach (var own in _settings.Pins)
                if (!imported.Any(p => string.Equals(p.LaunchPath, own.LaunchPath, StringComparison.OrdinalIgnoreCase)))
                    imported.Add(own);
            _settings.Pins = imported;
            _settings.PinsInitialized = true;
            _settings.PinImportVersion = PinImporter.ImportVersion;
            _settings.Save();
        }

        if (snapshotPath != null)
        {
            // Testmodus: Größe nur für diesen Lauf überschreiben (--size s|m|l|xl), nichts speichern
            var cmd = Environment.GetCommandLineArgs();
            int si = Array.IndexOf(cmd, "--size");
            if (si >= 0 && si + 1 < cmd.Length) _settings.DockSize = cmd[si + 1];
        }

        InitializeComponent();
        AppsList.ItemsSource = _apps;
        WeatherW.Init(_settings);
        ClaudeW.Init(_settings);
        FocusW.Init(_settings);
        ApplyWidgetVisibility();
        ApplyDockSize();
        ApplyDockStyle();
        MediaService.Instance.TrackChanged += () => Dispatcher.InvokeAsync(UpdateCoverColors);

        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) =>
        {
            if (_snapshotPath != null) return;
            UpdatePosition();
            CheckFullscreen(); // vor dem ersten Zeichnen: nicht über einem laufenden Vollbild-Spiel aufblitzen
        };
        Closing += (_, _) => Cleanup();

        int watchTicks = 0;
        _watchTimer.Tick += (_, _) =>
        {
            // Alle 15 Minuten ein Leistungs-Eintrag ins Protokoll (zum Erkennen schleichender Speicherlecks)
            if (++watchTicks % 900 == 0)
            {
                using var me = Process.GetCurrentProcess();
                Log.Write($"Leistung: Arbeitsspeicher {me.WorkingSet64 / 1048576} MB, privat {me.PrivateMemorySize64 / 1048576} MB, " +
                          $".NET {GC.GetTotalMemory(false) / 1048576} MB, Handles {me.HandleCount}, Threads {me.Threads.Count}");
            }
            if (ShouldHideTaskbar) _hider.Reapply();
            _tray?.KeepFirst(); // vor der Explorer-Taskleiste bleiben, sonst kommen neue Symbole nicht an
            CheckFullscreen();
        };
        _positionDebounce.Tick += (_, _) =>
        {
            _positionDebounce.Stop();
            UpdatePosition();
            ApplySecondaryDocks();       // Bildschirme an-/abgesteckt?
            _desktop?.OnDisplayChanged();
        };
        _previewDelay.Tick += (_, _) =>
        {
            _previewDelay.Stop();
            ShowPreviewNow();
        };
        AppItem.PreviewsEnabled = _settings.ShowPreviews;
        _autoHideTimer.Tick += (_, _) => AutoHideTick();
        _edgeTimer.Tick += (_, _) => EdgeTick();
        SetupAppsArea();
        SetupIsland();
        ApplyExtras();
        // Stil "Automatisch": Windows wechselt zwischen hell und dunkel
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != Microsoft.Win32.UserPreferenceCategory.General || _settings.DockStyle != "auto") return;
            Dispatcher.InvokeAsync(() =>
            {
                if (DockStyles.Resolve("auto") == _resolvedStyle) return;
                ApplyDockStyle();
                _settingsWindow?.ApplyTitleBar();
            });
        };
        AppsScroller.SizeChanged += (_, _) => ScheduleCompactCheck();
        AppsList.SizeChanged += (_, _) => ScheduleCompactCheck();
    }

    // ------------------------------------------------------------------ Platz für die Apps

    private int _compact;
    private bool _compactPending;

    private void ScheduleCompactCheck()
    {
        if (_compactPending) return;
        _compactPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _compactPending = false;
            UpdateCompact();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Passen die App-Symbole nicht mehr ins Dock, werden Widgets schrittweise schmaler
    /// (1: GPU nur im Tooltip, 3 Tray-Symbole; 2: Tray nur hinter dem Pfeil, Wetter ohne Ort).
    /// Ist wieder reichlich Platz, kommen sie zurück.
    /// </summary>
    private void UpdateCompact()
    {
        double need = AppsList.ActualWidth, have = AppsScroller.ActualWidth;
        if (have <= 0) return;
        if (need > have + 1 && _compact < 2) SetCompact(_compact + 1);
        else if (_compact > 0 && have - need > 320) SetCompact(_compact - 1);
    }

    private void SetCompact(int level)
    {
        _compact = level;
        StatsW.Compact = level >= 1;
        TrayW.MaxInline = level switch { 0 => 6, 1 => 3, _ => 0 };
        WeatherW.CityText.Visibility = level >= 2 ? Visibility.Collapsed : Visibility.Visible;
        ScheduleCompactCheck();
    }

    private bool ShouldHideTaskbar => _settings.HideWindowsTaskbar && !_forceNoHide;
    private bool IsTop => _settings.Edge == "top";

    public static readonly (string Id, string Name, double Factor)[] DockSizes =
    {
        ("s", "Klein", 0.85), ("m", "Mittel", 1.0), ("l", "Groß", 1.2), ("xl", "Sehr groß", 1.4),
    };

    private double DockScale => DockSizes.FirstOrDefault(s => s.Id == _settings.DockSize).Factor is double f && f > 0 ? f : 1.0;

    /// <summary>Skaliert das ganze Dock (Höhe, Icons, Schrift, Widgets) und lädt die Icons scharf neu.</summary>
    internal void ApplyDockSize()
    {
        RootGrid.LayoutTransform = Math.Abs(DockScale - 1) < 0.01 ? Transform.Identity : new ScaleTransform(DockScale, DockScale);
        ClaudeW.IconScale = DockScale;
        IconCache.Clear();
        foreach (var app in _apps) app.Icon = null;
        if (_hwnd == IntPtr.Zero) return;
        RefreshApps();
        foreach (var app in _apps) app.NotifyChanged();
        UpdatePosition();
        SchedulePositionUpdate();
    }

    // ------------------------------------------------------------------ Einstellungen beim Start nicht lesbar

    /// <summary>
    /// Konnten die Einstellungen beim Start nicht gelesen werden (z. B. direkt nach dem Hochfahren), läuft das
    /// Dock vorläufig mit Standardwerten, ohne zu speichern. Sobald die Datei lesbar ist, startet es sich neu –
    /// dann mit deinen echten Einstellungen (Ort, Stile, Uhr …).
    /// </summary>
    private void WatchForReadableSettings()
    {
        if (!Settings.LoadFailed) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (!Settings.IsReadable()) return;
            timer.Stop();
            Log.Write("Einstellungen jetzt lesbar – TaskDock startet neu, um sie zu laden");
            Updater.RestartApp(Close);
        };
        timer.Start();
    }

    // ------------------------------------------------------------------ Updates

    private readonly Updater _updater = new();
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    internal Updater Updates => _updater;

    private void StartUpdateChecks()
    {
        _updater.AvailableChanged += ShowUpdate;
        _updateTimer.Tick += async (_, _) => { if (_settings.AutoUpdateCheck) await _updater.CheckAsync(_settings.UpdateRepo); };
        _updateTimer.Start();
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20)); // nach dem Start, wenn das Netz sicher da ist
            if (_settings.AutoUpdateCheck) await _updater.CheckAsync(_settings.UpdateRepo);
        });
    }

    private void ShowUpdate()
    {
        if (_updater.Available is not { } r) return;
        UpdateText.Text = $"Update {r.Version.ToString(3)}";
        UpdateButton.ToolTip = $"Neue Version {r.Version.ToString(3)} – klicken zum Installieren (TaskDock startet neu)";
        UpdateButton.Visibility = Visibility.Visible;
    }

    private void Update_Click(object sender, RoutedEventArgs e) => _ = InstallUpdateAsync();

    internal async Task InstallUpdateAsync()
    {
        if (_updater.Available is not { } r) return;
        UpdateText.Text = "Lädt …";
        UpdateButton.IsEnabled = false;
        if (!await _updater.InstallAsync(r, Close))
        {
            UpdateText.Text = "Update fehlgeschlagen";
            UpdateButton.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------ Automatisch ausblenden

    private readonly DispatcherTimer _autoHideTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly TranslateTransform _slide = new();
    private bool _autoHidden;
    private DateTime _leftAt = DateTime.MaxValue;

    private bool AutoHide => _settings.DockAutoHide && _snapshotPath == null;

    internal void SetAutoHide(bool on)
    {
        _settings.DockAutoHide = on;
        _settings.Save();
        ApplyAutoHide();
    }

    /// <summary>
    /// Automatisch ausblenden: kein reservierter Platz (Fenster nutzen den ganzen Bildschirm), das Dock gleitet
    /// hervor, sobald die Maus an den Bildschirmrand stößt, und verschwindet wieder, wenn sie es verlässt.
    /// </summary>
    private void ApplyAutoHide()
    {
        if (_hwnd == IntPtr.Zero || _appBar == null || _cleanedUp) return;
        RootGrid.RenderTransform = _slide;
        if (AutoHide)
        {
            _appBar.Unregister();
            _leftAt = DateTime.Now;
            _autoHideTimer.Start();
        }
        else
        {
            _autoHideTimer.Stop();
            if (_autoHidden) RevealDock();
            _appBar.Register();
        }
        UpdatePosition();
        SchedulePositionUpdate();
        _desktop?.ScheduleWallpaperRefresh();
    }

    private void AutoHideTick()
    {
        if (!AutoHide || _fullscreenHidden || _dragging || _appDragging || _cleanedUp) return;
        if (!Win32.GetCursorPos(out var p)) return;
        var monitor = Win32.GetPrimaryMonitor(out _);
        bool atEdge = p.X >= monitor.Left && p.X < monitor.Right && (IsTop ? p.Y <= monitor.Top + 1 : p.Y >= monitor.Bottom - 2);
        if (_autoHidden)
        {
            if (atEdge) RevealDock();
            return;
        }
        // Sichtbar lassen, solange die Maus auf dem Dock oder einem seiner Ausklapp-Fenster/Menüs ist
        if (atEdge || IsOverOwnWindow(p) || Mouse.Captured != null)
        {
            _leftAt = DateTime.MaxValue;
            return;
        }
        if (_leftAt == DateTime.MaxValue) _leftAt = DateTime.Now;
        if ((DateTime.Now - _leftAt).TotalMilliseconds > 700) HideDock();
    }

    private static bool IsOverOwnWindow(Win32.POINT p)
    {
        var root = Win32.GetAncestor(Win32.WindowFromPoint(p), Win32.GA_ROOT);
        if (root == IntPtr.Zero) return false;
        Win32.GetWindowThreadProcessId(root, out uint pid);
        if (pid != (uint)Environment.ProcessId) return false;
        return !Win32.GetWindowTitle(root).StartsWith("TaskDock-Desktop-", StringComparison.Ordinal); // Desktop-Widgets zählen nicht
    }

    private void HideDock()
    {
        if (_autoHidden) return;
        _autoHidden = true;
        HidePreview();
        double distance = ActualHeight + 4;
        var anim = new System.Windows.Media.Animation.DoubleAnimation(IsTop ? -distance : distance, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn },
        };
        anim.Completed += (_, _) => { if (_autoHidden) Win32.ShowWindow(_hwnd, Win32.SW_HIDE); };
        _slide.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private void RevealDock()
    {
        if (!_autoHidden) return;
        _autoHidden = false;
        _leftAt = DateTime.MaxValue;
        if (_fullscreenHidden) return;
        Win32.ShowWindow(_hwnd, Win32.SW_SHOWNA);
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        var anim = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
        };
        _slide.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    // ------------------------------------------------------------------ Dock-Stil

    private DockStyles.Look _look = new();
    private string _resolvedStyle = "standard";
    private LinearGradientBrush? _coverBg;
    private SolidColorBrush? _coverAccent;

    /// <summary>Höhe der Leiste ohne Skalierung: schwebend mit Abstand zum Rand, randlos genau so hoch wie der Inhalt.</summary>
    private double BarHeight => _settings.DockFloating ? DockHeight + OuterGap + InnerGap : DockHeight;

    private void ApplyDockStyle()
    {
        _look = DockStyles.Get(_settings.DockStyle);
        _resolvedStyle = DockStyles.Resolve(_settings.DockStyle);
        if (_settings.DockStyle == "cover")
        {
            _coverBg ??= new LinearGradientBrush(Color.FromArgb(0xF2, 0x2A, 0x1E, 0x46), Color.FromArgb(0xF2, 0x10, 0x26, 0x3A),
                new Point(0, 0), new Point(1, 1));
            _coverAccent ??= new SolidColorBrush(Color.FromRgb(0xB8, 0x9C, 0xFF));
            _coverAccent = _coverAccent.IsFrozen ? _coverAccent : (SolidColorBrush)_coverAccent.GetAsFrozen();
            _look.Background = _coverBg;
            _look.Resources["Accent"] = _coverAccent;
            _look.Resources["IndicatorActive"] = _coverAccent;
        }
        DockStyles.ApplyResources(_look);
        DockBg.Background = _look.Background;
        DockBg.BorderBrush = _look.Border;
        DockBg.Effect = _look.Effect;
        ApplyDockShape();
        UpdateCoverColors();
        foreach (var app in _apps) app.NotifyChanged();
        UpdateSecondaryApps();
    }

    /// <summary>Schwebend (runde Ecken, Abstand) oder randlos am Bildschirmrand.</summary>
    /// <summary>Abstand der Leiste zum Fensterrand (ohne den Streifen für die Hover-Animation).</summary>
    private Thickness BaseMargin() => !_settings.DockFloating ? new Thickness(0)
        : IsTop ? new Thickness(SideMargin, OuterGap, SideMargin, InnerGap)
        : new Thickness(SideMargin, InnerGap, SideMargin, OuterGap);

    /// <summary>Streifen für die Hover-Animation in Bildschirm-Pixeln.</summary>
    private int OverflowPx => (int)Math.Ceiling(DockHoverFx.Overflow * DockScale * _scale);

    private void ApplyDockShape()
    {
        bool floating = _settings.DockFloating;
        var margin = BaseMargin();
        // Über dem Dock liegt ein unsichtbarer Streifen, in den Symbole beim Drüberfahren hineinwachsen
        var withRoom = IsTop
            ? new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + DockHoverFx.Overflow)
            : new Thickness(margin.Left, margin.Top + DockHoverFx.Overflow, margin.Right, margin.Bottom);
        DockBg.Margin = withRoom;
        DockContent.Margin = withRoom;
        DockBg.CornerRadius = new CornerRadius(floating ? 18 : 0);
        DockBg.BorderThickness = floating ? new Thickness(_look.BorderWidth)
            : IsTop ? new Thickness(0, 0, 0, _look.BorderWidth) : new Thickness(0, _look.BorderWidth, 0, 0);
        DockContent.Padding = new Thickness(floating ? 7 : 12, 0, floating ? 7 : 12, 0);
        UpdateSecondaryLooks();
    }

    /// <summary>Stil "Cover-Farben": Leiste und Akzent weich in die Farben des Album-Covers einfärben.</summary>
    private void UpdateCoverColors()
    {
        if (_settings.DockStyle != "cover")
        {
            UpdateCoverAccent();
            return;
        }
        if (_coverBg == null || _coverAccent == null) return;
        var palette = Palette.FromImage(MediaService.Instance.Cover);
        if (palette.Length == 0) return;
        var a = palette[0];
        var b = palette.Length > 1 ? palette[1] : a;
        var fade = TimeSpan.FromSeconds(1.2);
        var top = Palette.Dark(a, 0.30);
        var bottom = Palette.Dark(b, 0.16);
        _coverBg.GradientStops[0].BeginAnimation(GradientStop.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation(Color.FromArgb(0xF2, top.R, top.G, top.B), fade));
        _coverBg.GradientStops[1].BeginAnimation(GradientStop.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation(Color.FromArgb(0xF2, bottom.R, bottom.G, bottom.B), fade));
        // Akzent: Farbressourcen werden von WPF eingefroren – deshalb jeweils einen neuen Pinsel einsetzen
        static byte Mix(byte c) => (byte)(c + (255 - c) * 0.45);
        var accent = new SolidColorBrush(Color.FromRgb(Mix(a.R), Mix(a.G), Mix(a.B)));
        accent.Freeze();
        _coverAccent = accent;
        Application.Current.Resources["Accent"] = accent;
        Application.Current.Resources["IndicatorActive"] = accent;
        foreach (var app in _apps) app.NotifyChanged();
    }

    // ------------------------------------------------------------------ Akzent aus dem Cover (alle Stile)

    private readonly DispatcherTimer _accentFade = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private Color _accentFrom, _accentTo;
    private int _accentStep;
    private const int AccentSteps = 16;

    /// <summary>
    /// Akzentfarbe (Leuchtpunkte, Schalter, Fortschritt) weich in die kräftigste Farbe des Album-Covers überblenden.
    /// Ohne Song oder ausgeschaltet gilt wieder die Farbe des Dock-Stils.
    /// </summary>
    private void UpdateCoverAccent()
    {
        var res = Application.Current.Resources;
        var styleAccent = _look.Resources.TryGetValue("Accent", out var b) && b is SolidColorBrush sb ? sb.Color : DefaultAccent;
        Color target;
        var cover = MediaService.Instance.HasTrack ? MediaService.Instance.Cover : null;
        if (!_settings.CoverAccent || _settings.DockStyle == "neon" || cover == null)
        {
            if (!_coverAccentActive) return;
            target = styleAccent;
            _coverAccentActive = false;
        }
        else
        {
            var palette = Palette.FromImage(cover, 6);
            if (palette.Length == 0) return;
            // die kräftigste (gesättigtste) Farbe, nicht einfach die häufigste
            var vivid = palette.OrderByDescending(Saturation).First();
            if (Saturation(vivid) < 0.18) vivid = styleAccent; // graues Cover: Stilfarbe behalten
            bool light = DockStyles.Resolve(_settings.DockStyle) == "light";
            target = light ? Shade(vivid, 0.55) : Tint(vivid, 0.35);
            _coverAccentActive = true;
        }
        _accentFrom = res["Accent"] is SolidColorBrush now ? now.Color : styleAccent;
        _accentTo = target;
        _accentStep = 0;
        if (!_accentFade.IsEnabled)
        {
            _accentFade.Tick -= AccentFadeTick;
            _accentFade.Tick += AccentFadeTick;
            _accentFade.Start();
        }
    }

    private bool _coverAccentActive;
    private static readonly Color DefaultAccent = Color.FromRgb(0x60, 0xCD, 0xFF);

    private void AccentFadeTick(object? sender, EventArgs e)
    {
        _accentStep++;
        double t = Math.Min(1, _accentStep / (double)AccentSteps);
        t = 1 - Math.Pow(1 - t, 3); // weich auslaufen
        var c = Color.FromRgb(Lerp(_accentFrom.R, _accentTo.R, t), Lerp(_accentFrom.G, _accentTo.G, t), Lerp(_accentFrom.B, _accentTo.B, t));
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        Application.Current.Resources["Accent"] = brush;
        Application.Current.Resources["IndicatorActive"] = brush;
        if (_accentStep % 4 == 0 || _accentStep >= AccentSteps)
        {
            foreach (var app in _apps) app.NotifyChanged();
            UpdateSecondaryApps();
        }
        if (_accentStep >= AccentSteps) _accentFade.Stop();
    }

    private static byte Lerp(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);
    private static Color Tint(Color c, double f) => Color.FromRgb((byte)(c.R + (255 - c.R) * f), (byte)(c.G + (255 - c.G) * f), (byte)(c.B + (255 - c.B) * f));
    private static Color Shade(Color c, double f) => Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    private static double Saturation(Color c)
    {
        double max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0, min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0;
        return max <= 0 ? 0 : (max - min) / max * Math.Min(1, max * 1.6); // sehr dunkle Farben zählen weniger
    }

    // ------------------------------------------------------------------ Extras (Kacheln, Island, Downloads …)

    /// <summary>Eine der Extra-Einstellungen ändern, speichern und anwenden.</summary>
    internal void SetExtra(Action change)
    {
        change();
        _settings.Save();
        ApplyExtras();
    }

    private IslandWindow? _island;
    private string? _lastSongKey;
    private DownloadStack? _downloads;

    private void Downloads_Click(object sender, RoutedEventArgs e)
    {
        _downloads ??= new DownloadStack(DownloadsButton, () => IsTop);
        _downloads.Toggle();
    }

    private void ApplyExtras()
    {
        AppItem.TilesEnabled = _settings.IconTiles;
        foreach (var app in _apps) app.NotifyChanged();
        UpdateSecondaryApps();
        if (_hoverFx != null) _hoverFx.AppAnimations = _settings.AppAnimations;
        foreach (var d in _secondary) d.AppAnimations = _settings.AppAnimations;
        StatsW.ShowNet = _settings.ShowNetSpeed;
        DownloadsButton.Visibility = _settings.ShowDownloads ? Visibility.Visible : Visibility.Collapsed;
        if (!_settings.ShowIsland) _island?.HideNow();
        UpdateCoverAccent();
    }

    private void SetupIsland()
    {
        Island.Sink = m =>
        {
            if (!_settings.ShowIsland || _cleanedUp || _snapshotPath != null) return false;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.InvokeAsync(() => Island.Sink?.Invoke(m));
                return true;
            }
            if (_fullscreenHidden && !_peeking) return true; // im Spiel nicht stören (gilt als erledigt)
            _island ??= new IslandWindow();
            var monitor = Win32.GetPrimaryMonitor(out _);
            Rect anchor = IsVisible && !_autoHidden && ScreenRect(DockBg) is Rect r
                ? r
                : IsTop ? new Rect(monitor.Left, monitor.Top, monitor.Width, 0) : new Rect(monitor.Left, monitor.Bottom, monitor.Width, 0);
            _island.ShowMessage(m, anchor, _scale, IsTop);
            return true;
        };
        MediaService.Instance.TrackChanged += () => Dispatcher.InvokeAsync(AnnounceSong);
    }

    /// <summary>Neuer Song: Cover, Titel und Interpret kurz in der Island (nicht beim Start, nicht doppelt).</summary>
    private void AnnounceSong()
    {
        var m = MediaService.Instance;
        if (!m.HasTrack) return;
        var key = m.Title + "|" + m.Artist;
        if (_lastSongKey == null || !_settings.IslandSongs)
        {
            _lastSongKey = key;
            return;
        }
        if (key == _lastSongKey)
        {
            // Cover kam erst nach dem Titel: in der offenen Pille nachreichen
            if (m.Cover != null && _island?.IsShowing("song") == true)
                Island.Show("", m.Title, m.Artist, image: m.Cover, key: "song", seconds: 3);
            return;
        }
        _lastSongKey = key;
        Island.Show("", m.Title, string.IsNullOrWhiteSpace(m.Artist) ? m.Album : m.Artist, image: m.Cover, key: "song", seconds: 3);
    }

    internal void SetDockStyle(string id)
    {
        _settings.DockStyle = id;
        _settings.Save();
        ApplyDockStyle();
    }

    internal void SetDockFloating(bool floating)
    {
        if (_settings.DockFloating == floating) return;
        _settings.DockFloating = floating;
        _settings.Save();
        ApplyDockShape();
        UpdatePosition();
        SchedulePositionUpdate();
        _desktop?.ScheduleWallpaperRefresh();
    }

    // ------------------------------------------------------------------ Start / Ende

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        // Kein Fokus-Klau, nicht in Alt+Tab
        long ex = Win32.GetExStyle(_hwnd);
        ex |= Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
        ex &= ~Win32.WS_EX_APPWINDOW;
        Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));

        if (_snapshotPath != null)
        {
            StartSnapshotMode();
            return;
        }

        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        _taskbarCreatedMsg = Win32.RegisterWindowMessage("TaskbarCreated");

        if (ShouldHideTaskbar) _hider.Hide();
        else TaskbarHider.RestoreLeftover();

        _appBar = new AppBar(_hwnd);
        _appBar.Register();
        UpdatePosition();
        SchedulePositionUpdate(); // Windows braucht kurz, um den Arbeitsbereich neu zu berechnen

        _tracker = new WindowTracker();
        _tracker.Changed += RefreshApps;
        _tracker.ForegroundChanged += CheckFullscreen;
        _tracker.WindowShown += h => { if (ShouldHideTaskbar) _hider.OnWindowShown(h); };
        _tracker.Start();
        RefreshApps();
        ApplySecondaryDocks();
        ApplyTray();
        if (AutoHide) ApplyAutoHide();
        StartUpdateChecks();
        WatchForReadableSettings();

        _watchTimer.Start();
        RegisterSearchHotkey();
        Log.Write($"TaskDock gestartet (Taskleiste ausblenden: {ShouldHideTaskbar}, Skalierung {_scale:0.##})");

        try
        {
            _desktop = new Desktop.DesktopHost(_settings);
            _desktop.Start();
        }
        catch (Exception error) { Log.Error("Desktop starten", error); }
    }

    /// <summary>Gibt den reservierten Platz frei und stellt die Windows-Taskleiste wieder her.</summary>
    public void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try { _watchTimer.Stop(); _positionDebounce.Stop(); _previewDelay.Stop(); _autoHideTimer.Stop(); _edgeTimer.Stop(); _preview?.Close(); } catch { }
        try { Win32.UnregisterHotKey(_hwnd, SearchHotkeyId); _search?.Close(); _settingsWindow?.Close(); } catch { }
        try { Island.Sink = null; _island?.Close(); _downloads?.Close(); } catch { }
        try { TrayW.Attach(null); _tray?.Dispose(); _tray = null; } catch { } // Symbole zurück an den Explorer
        try { _desktop?.Shutdown(); } catch { }
        try { foreach (var d in _secondary) d.Close(); _secondary.Clear(); } catch { }
        try { _tracker?.Dispose(); } catch { }
        try { _appBar?.Unregister(); } catch { }
        try { _hider.Restore(); } catch { }
        // Nach dem Zurückholen der Taskleiste baut Windows den Desktop um – danach prüfen, ob das Bild da ist
        try { _desktop?.EnsureWallpaperVisibleOnExit(); } catch { }
        Settings.Flush(); // falls die Datei beim letzten Speichern gesperrt war
        Log.Write("TaskDock beendet");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_appBar != null && msg == (int)_appBar.CallbackMessage)
        {
            switch (wParam.ToInt32())
            {
                case AppBar.ABN_POSCHANGED: SchedulePositionUpdate(); break;
                case AppBar.ABN_FULLSCREENAPP: CheckFullscreen(); break;
            }
            handled = true;
        }
        else if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg && DateTime.Now >= TrayHost.IgnoreTaskbarCreatedUntil)
        {
            Log.Write("Explorer wurde neu gestartet – Dock meldet sich neu an");
            Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(1500);
                OnExplorerRestarted();
            });
        }
        else
        {
            switch (msg)
            {
                case Win32.WM_HOTKEY when wParam.ToInt32() == SearchHotkeyId:
                    OpenSearch();
                    handled = true;
                    break;
                case OpenSettingsMessage: // "TaskDock.exe --settings"
                    Dispatcher.BeginInvoke(OpenSettingsWindow);
                    handled = true;
                    break;
                case OpenPlayerMessage: // "TaskDock.exe --open-player" – wie Klick auf Titel/Cover im Dock
                    Dispatcher.BeginInvoke(MediaService.Instance.OpenSourceApp);
                    handled = true;
                    break;
                case Win32.WM_WINDOWPOSCHANGED: _appBar?.NotifyWindowPosChanged(); break;
                case Win32.WM_ACTIVATE: _appBar?.NotifyActivate(); break;
                case Win32.WM_DISPLAYCHANGE:
                case Win32.WM_DPICHANGED:
                    SchedulePositionUpdate();
                    _desktop?.ScheduleWallpaperRefresh();
                    break;
                case WM_SETTINGCHANGE when wParam.ToInt64() == SPI_SETWORKAREA:
                    _desktop?.ScheduleWallpaperRefresh(); // Arbeitsbereich geändert → Desktop wird umgebaut
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private void OnExplorerRestarted()
    {
        if (_appBar == null || _cleanedUp) return;
        _appBar.Unregister();
        _appBar.Register();
        if (AutoHide) _appBar.Unregister(); // automatisch ausblenden: keinen Platz reservieren
        foreach (var d in _secondary) d.ReRegister();
        if (ShouldHideTaskbar) _hider.Hide();
        UpdatePosition();
        SchedulePositionUpdate();
        try { _desktop?.OnExplorerRestarted(); } catch (Exception ex) { Log.Error("Desktop nach Explorer-Neustart", ex); }
    }

    // ------------------------------------------------------------------ Position

    private void SchedulePositionUpdate()
    {
        _positionDebounce.Stop();
        _positionDebounce.Start();
    }

    private void UpdatePosition()
    {
        if (_hwnd == IntPtr.Zero || _appBar == null || _cleanedUp) return;

        var monitor = Win32.GetPrimaryMonitor(out var hMonitor);
        double scale = Win32.GetMonitorScale(hMonitor);
        if (Math.Abs(scale - _scale) > 0.01)
        {
            _scale = scale;
            IconCache.Clear();
        }

        int thickness = (int)Math.Ceiling(BarHeight * DockScale * _scale);
        var rc = _appBar.SetPosition(IsTop ? AppBar.ABE_TOP : AppBar.ABE_BOTTOM, monitor, thickness);
        ApplyDockShape();

        // Fenster um den (durchsichtigen, durchklickbaren) Streifen für die Hover-Animation erweitern
        int extra = OverflowPx;
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, rc.Left, IsTop ? rc.Top : rc.Top - extra, rc.Width, rc.Height + extra, Win32.SWP_NOACTIVATE);
        foreach (var d in _secondary) d.Place(BarHeight, DockScale, IsTop);
    }

    private void CheckFullscreen()
    {
        if (_hwnd == IntPtr.Zero || _cleanedUp) return;
        if (_secondary.Count > 0)
        {
            var fg = Win32.GetForegroundWindow();
            foreach (var d in _secondary) d.CheckFullscreen(fg, w => IsFullscreenOn(w, d.Monitor));
        }
        bool fullscreen = IsFullscreenAppInFront();
        if (fullscreen == _fullscreenHidden) return;
        _fullscreenHidden = fullscreen;
        _peeking = false;
        // Effizienzmodus (EcoQoS) nur bei echtem Vollbild (Spiel, Video) – TaskDock nimmt dem Spiel dann keine
        // Rechenzeit weg; bei bloß maximierten Fenstern läuft das Dock (Animationen) normal weiter
        Efficiency.Set(fullscreen);
        if (fullscreen)
        {
            _island?.HideNow();
            _previewDelay.Stop();
            _preview?.HidePreview();
            Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
            _edgeSince = DateTime.MaxValue;
            _edgeTimer.Start(); // Dock per Maus am Bildschirmrand hervorholbar
        }
        else
        {
            _edgeTimer.Stop();
            if (!_autoHidden) // automatisch ausgeblendet → bleibt weg, bis die Maus an den Rand kommt
            {
                Win32.ShowWindow(_hwnd, Win32.SW_SHOWNA);
                Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            }
        }
    }

    // ------------------------------------------------------------------ Vollbild: Dock am Rand hervorholen

    private readonly DispatcherTimer _edgeTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private DateTime _edgeSince = DateTime.MaxValue, _peekLeftAt = DateTime.MaxValue;
    private bool _peeking;

    /// <summary>
    /// Bei Vollbild-Spielen/-Videos ist das Dock versteckt – und weil es die Windows-Taskleiste ersetzt, gäbe es sonst
    /// keinen Weg per Maus hinaus. Bleibt die Maus kurz am Bildschirmrand (z. B. im Spielmenü), kommt das Dock über das
    /// Vollbild; ein Klick auf eine App wechselt dorthin. Verlässt die Maus das Dock, verschwindet es wieder.
    /// </summary>
    private void EdgeTick()
    {
        if (!_fullscreenHidden || _cleanedUp || !Win32.GetCursorPos(out var p))
        {
            _edgeTimer.Stop();
            return;
        }
        var monitor = Win32.GetPrimaryMonitor(out _);
        bool atEdge = p.X >= monitor.Left && p.X < monitor.Right && (IsTop ? p.Y <= monitor.Top + 1 : p.Y >= monitor.Bottom - 2);
        var now = DateTime.Now;
        if (!_peeking)
        {
            if (!atEdge) { _edgeSince = DateTime.MaxValue; return; }
            if (_edgeSince == DateTime.MaxValue) { _edgeSince = now; return; }
            if ((now - _edgeSince).TotalMilliseconds < 350) return;
            _peeking = true;
            _peekLeftAt = DateTime.MaxValue;
            Efficiency.Set(false); // hervorgeholtes Dock soll flüssig reagieren
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNA);
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
            return;
        }
        if (atEdge || IsOverOwnWindow(p) || Mouse.Captured != null)
        {
            _peekLeftAt = DateTime.MaxValue;
            return;
        }
        if (_peekLeftAt == DateTime.MaxValue) { _peekLeftAt = now; return; }
        if ((now - _peekLeftAt).TotalMilliseconds < 800) return;
        _peeking = false;
        _edgeSince = DateTime.MaxValue;
        HidePreview();
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        Efficiency.Set(true);
    }

    private bool IsFullscreenAppInFront()
    {
        var fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == _hwnd) return false;
        if (NotFullscreenClasses.Contains(Win32.GetClassName(fg))) return false;
        var monitor = Win32.GetPrimaryMonitor(out var hMonitor);
        if (Win32.MonitorFromWindow(fg, Win32.MONITOR_DEFAULTTONEAREST) != hMonitor) return false;
        if (!Win32.GetWindowRect(fg, out var r)) return false;
        return r.Left <= monitor.Left && r.Top <= monitor.Top && r.Right >= monitor.Right && r.Bottom >= monitor.Bottom;
    }

    // ------------------------------------------------------------------ Apps

    private void RefreshApps()
    {
        if (_cleanedUp) return;
        var windows = WindowEnumerator.GetTaskbarWindows();
        var foreground = Win32.GetForegroundWindow();
        var existing = _apps.ToDictionary(a => a.Key);

        // 1) Angeheftete Apps in fester Reihenfolge
        var pinned = new List<AppItem>();
        foreach (var pin in _settings.Pins)
        {
            var key = "pin:" + pin.LaunchPath.ToLowerInvariant();
            if (pinned.Any(p => p.Key == key)) continue;
            if (!existing.TryGetValue(key, out var item))
            {
                item = new AppItem(key)
                {
                    Name = pin.Name,
                    ExePath = pin.ExePath ?? KnownExeFor(pin.Aumid),
                    Aumid = pin.Aumid,
                    LaunchPath = pin.LaunchPath,
                };
            }
            item.Pin = pin;
            item.Icon ??= LoadIcon(item, null);
            item.BeginUpdate();
            pinned.Add(item);
        }

        // 2) Fenster zuordnen: erst angeheftete Apps, sonst nach App gruppieren
        var running = new Dictionary<string, AppItem>();
        var newRunning = new List<AppItem>();
        foreach (var w in windows)
        {
            var target = pinned.FirstOrDefault(p => p.MatchesAumid(w))
                         ?? pinned.FirstOrDefault(p => p.MatchesExe(w))
                         ?? pinned.FirstOrDefault(p => p.MatchesLauncherFolder(w));
            if (target == null)
            {
                var key = RunningKey(w);
                if (!running.TryGetValue(key, out target))
                {
                    if (!existing.TryGetValue(key, out target) || target.IsPinned)
                        target = CreateRunningItem(key, w);
                    target.BeginUpdate();
                    running[key] = target;
                    newRunning.Add(target);
                }
            }
            target.Windows.Add(w);
            if (target.Icon == null) target.Icon = LoadIcon(target, w);
        }

        // 3) Laufende Apps behalten ihren Platz, neue kommen hinten dran
        var orderedRunning = _apps.Where(a => !a.IsPinned && running.ContainsKey(a.Key)).ToList();
        orderedRunning.AddRange(newRunning.Where(a => !orderedRunning.Contains(a)));

        var result = pinned.Concat(orderedRunning).ToList();
        foreach (var app in result) app.EndUpdate(foreground);
        Sync(result);
        Dispatcher.BeginInvoke(() => _hoverFx?.TrackLayout(), DispatcherPriority.Loaded); // Symbole gleiten an neue Plätze

        if (_preview?.IsShowing == true)
            _preview.Refresh(_apps.FirstOrDefault(a => a.Key == _preview.AppKey), AnchorOf, IsTop);
        UpdateSecondaryApps();
    }

    // ------------------------------------------------------------------ Fenstervorschau

    private void App_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is AppItem app) BeginHover(app, el);
    }

    private void App_MouseLeave(object sender, MouseEventArgs e) => EndHover();

    internal void BeginHover(AppItem app, FrameworkElement el)
    {
        if (!_settings.ShowPreviews || _dragging || _appDragging) return;
        _hoverApp = app;
        _hoverButton = el;
        _preview?.CancelHide();
        _previewDelay.Stop();
        if (app.Windows.Count == 0)
        {
            _preview?.ScheduleHide();
            return;
        }
        if (_preview?.IsShowing == true) ShowPreviewNow(); // schon offen → direkt umschalten
        else _previewDelay.Start();
    }

    internal void EndHover()
    {
        _previewDelay.Stop();
        _hoverApp = null;
        _hoverButton = null;
        _preview?.ScheduleHide();
    }

    private void ShowPreviewNow()
    {
        if (_hoverApp is not { } app || _hoverButton is not { } el || !el.IsMouseOver || app.Windows.Count == 0) return;
        try
        {
            _preview ??= new PreviewWindow();
            if (ScreenRect(el) is Rect anchor) _preview.ShowFor(app, anchor, IsTop);
        }
        catch (Exception ex) { Log.Error("Fenstervorschau", ex); }
    }

    private void HidePreview()
    {
        _previewDelay.Stop();
        _preview?.HidePreview();
    }

    private Rect? AnchorOf(AppItem app) =>
        AppsList.ItemContainerGenerator.ContainerFromItem(app) is FrameworkElement c ? ScreenRect(c) : null;

    /// <summary>Rechteck eines Elements in Bildschirm-Pixeln.</summary>
    private static Rect? ScreenRect(FrameworkElement el)
    {
        if (PresentationSource.FromVisual(el) == null) return null;
        var a = el.PointToScreen(new Point(0, 0));
        var b = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
        return new Rect(a, b);
    }

    private void Sync(List<AppItem> result)
    {
        for (int i = 0; i < result.Count; i++)
        {
            int idx = _apps.IndexOf(result[i]);
            if (idx == -1) _apps.Insert(i, result[i]);
            else if (idx != i) _apps.Move(idx, i);
        }
        while (_apps.Count > result.Count) _apps.RemoveAt(_apps.Count - 1);
    }

    private static string RunningKey(WindowInfo w) =>
        w.Aumid != null ? "aumid:" + w.Aumid.ToLowerInvariant()
        : w.ExePath != null ? "exe:" + w.ExePath.ToLowerInvariant()
        : "hwnd:" + w.Hwnd;

    /// <summary>Verknüpfungen ohne EXE-Ziel, deren Fenster trotzdem zu einer bekannten EXE gehören.</summary>
    private static string? KnownExeFor(string? aumid) =>
        string.Equals(aumid, "Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")
            : null;

    private static bool IsPackaged(string? exePath, string? aumid) =>
        aumid != null && (exePath == null || exePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase));

    private AppItem CreateRunningItem(string key, WindowInfo w)
    {
        // Eigene App-ID (Web-Apps wie Snapchat in Edge, Store-Apps): Name und Start über die App selbst
        var registeredName = RegisteredAppName(w.Aumid);
        var item = new AppItem(key)
        {
            Name = registeredName ?? (w.IsUwp ? w.Title : GetAppName(w.ExePath)),
            ExePath = w.ExePath,
            Aumid = w.Aumid,
        };
        item.LaunchPath = registeredName != null || IsPackaged(w.ExePath, w.Aumid) ? @"shell:AppsFolder\" + w.Aumid : w.ExePath;
        item.Icon = LoadIcon(item, w);
        return item;
    }

    private readonly Dictionary<string, string?> _registeredNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Name der App, wenn ihre App-ID im Startmenü registriert ist – sonst null.</summary>
    private string? RegisteredAppName(string? aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return null;
        if (!_registeredNames.TryGetValue(aumid, out var name))
            _registeredNames[aumid] = name = ShellInterop.GetDisplayName(@"shell:AppsFolder\" + aumid);
        return name;
    }

    private string GetAppName(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return "App";
        if (_nameCache.TryGetValue(exePath, out var name)) return name;
        try
        {
            var desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
            name = string.IsNullOrWhiteSpace(desc) ? Path.GetFileNameWithoutExtension(exePath) : desc.Trim();
        }
        catch { name = Path.GetFileNameWithoutExtension(exePath); }
        _nameCache[exePath] = name;
        return name;
    }

    private ImageSource? LoadIcon(AppItem item, WindowInfo? w)
    {
        int px = (int)Math.Round(IconDip * _scale * DockScale);

        if (item.LaunchPath != null && item.LaunchPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(item.LaunchPath))
        {
            var lnk = IconCache.Get($"lnk:{px}:{item.LaunchPath}", () => ShellInterop.GetShellIcon(item.LaunchPath, px));
            if (lnk != null) return lnk;
        }
        if (IsPackaged(item.ExePath, item.Aumid) || RegisteredAppName(item.Aumid) != null)
        {
            var pkg = IconCache.Get($"aumid:{px}:{item.Aumid}", () => ShellInterop.GetShellIcon(@"shell:AppsFolder\" + item.Aumid, px));
            if (pkg != null) return pkg;
        }
        if (w != null && item.Aumid != null && item.ExePath != null)
        {
            // Eigene App-ID ohne Startmenü-Eintrag: lieber das Fenster-Icon als das der EXE
            var own = ShellInterop.GetWindowIcon(w.Hwnd);
            if (own != null) return own;
        }
        if (item.ExePath != null && File.Exists(item.ExePath))
        {
            var exe = IconCache.Get($"exe:{px}:{item.ExePath}", () => ShellInterop.GetShellIcon(item.ExePath, px));
            if (exe != null) return exe;
        }
        if (item.Aumid != null)
        {
            var app = IconCache.Get($"aumid:{px}:{item.Aumid}", () => ShellInterop.GetShellIcon(@"shell:AppsFolder\" + item.Aumid, px));
            if (app != null) return app;
        }
        return w != null ? ShellInterop.GetWindowIcon(w.Hwnd) : null;
    }

    private void App_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AppItem app) return;
        HidePreview();
        if (_suppressClick) { _suppressClick = false; return; } // war ein Ziehen, kein Klick
        ActivateApp(app);
    }

    /// <summary>Klick auf ein App-Symbol (Haupt-Dock oder Dock eines weiteren Bildschirms).</summary>
    internal void ActivateApp(AppItem app)
    {
        HidePreview();
        // Dock auf einem weiteren Bildschirm: ohne Fenster dort die Fenster der App woanders nehmen
        var windows = app.Windows.Count > 0 ? app.Windows : _apps.FirstOrDefault(a => a.Key == app.Key)?.Windows ?? new();
        if (windows.Count == 0)
        {
            AppLauncher.Launch(app.LaunchPath, app.ExePath, app.Aumid);
            _hoverFx?.Launching(app.Key); // hüpft, bis das erste Fenster da ist
            foreach (var d in _secondary) d.Launching(app.Key);
            return;
        }

        var fg = Win32.GetForegroundWindow();
        var active = windows.FirstOrDefault(w => w.Hwnd == fg);
        if (active == null)
            AppLauncher.Activate(windows[0].Hwnd);          // nach vorne holen
        else if (windows.Count == 1)
            AppLauncher.Minimize(active.Hwnd);              // schon vorne → minimieren
        else
            AppLauncher.Activate(windows[^1].Hwnd);          // mehrere Fenster → durchschalten

        _tracker?.RequestRefresh();
    }

    private void App_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if ((sender as FrameworkElement)?.DataContext is AppItem app)
            AppLauncher.Launch(app.LaunchPath, app.ExePath, app.Aumid); // Mittelklick = neues Fenster
        e.Handled = true;
    }

    private void App_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement el || el.DataContext is not AppItem app) return;
        ShowAppMenu(app, el);
    }

    internal void ShowAppMenu(AppItem app, FrameworkElement el)
    {
        HidePreview();
        var menu = new ContextMenu();
        foreach (var w in app.Windows)
        {
            var hwnd = w.Hwnd;
            var title = w.Title.Length > 60 ? w.Title[..57] + "…" : w.Title;
            var mi = new MenuItem { Header = new TextBlock { Text = title } };
            mi.Click += (_, _) => AppLauncher.Activate(hwnd);
            menu.Items.Add(mi);
        }
        if (app.Windows.Count > 0) menu.Items.Add(new Separator());

        menu.Items.Add(Item(app.IsRunning ? "Neues Fenster" : "Öffnen",
            () => AppLauncher.Launch(app.LaunchPath, app.ExePath, app.Aumid)));
        menu.Items.Add(Item(app.IsPinned ? "Vom Dock lösen" : "Ans Dock anheften", () => TogglePin(app)));
        if (app.Windows.Count > 0)
        {
            var hwnds = app.Windows.Select(w => w.Hwnd).ToList();
            menu.Items.Add(Item(hwnds.Count == 1 ? "Fenster schließen" : "Alle Fenster schließen",
                () => hwnds.ForEach(AppLauncher.Close)));
        }
        OpenMenu(menu, el);
    }

    private void TogglePin(AppItem app)
    {
        if (app.Pin != null)
        {
            _settings.Pins.Remove(app.Pin);
        }
        else
        {
            var launch = app.LaunchPath ?? app.ExePath;
            if (string.IsNullOrEmpty(launch)) return;
            _settings.Pins.Add(new PinnedApp { LaunchPath = launch, ExePath = app.ExePath, Aumid = app.Aumid, Name = app.Name });
        }
        _settings.Save();
        RefreshApps();
    }

    // ------------------------------------------------------------------ Ziehen: sortieren, anheften, lösen

    private AppItem? _dragApp;
    private FrameworkElement? _dragButton;
    private Point _dragStart;
    private bool _appDragging, _suppressClick, _unpinOnDrop;
    private int _dropIndex = -1;

    private void App_PreviewDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement el || el.DataContext is not AppItem app) return;
        _dragApp = app;
        _dragButton = el;
        _dragStart = e.GetPosition(AppsList);
        _appDragging = false;
        _suppressClick = false;
    }

    private void App_PreviewMove(object sender, MouseEventArgs e)
    {
        if (_dragApp == null || _dragButton == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndAppDrag(); return; }
        var p = e.GetPosition(AppsList);
        if (!_appDragging)
        {
            if (Math.Abs(p.X - _dragStart.X) < 8 && Math.Abs(p.Y - _dragStart.Y) < 8) return;
            _appDragging = true;
            HidePreview();
            _hoverFx?.Leave();
            if (!_dragButton.IsMouseCaptured) _dragButton.CaptureMouse();
            _dragButton.Cursor = Cursors.SizeAll;
        }
        UpdateDropTarget(p);
        e.Handled = true;
    }

    private void App_PreviewUp(object sender, MouseButtonEventArgs e)
    {
        if (!_appDragging) { _dragApp = null; _dragButton = null; return; }
        e.Handled = true;          // kein Klick auslösen
        _suppressClick = true;     // falls der Knopf trotzdem einen Klick meldet
        var app = _dragApp;
        int index = _dropIndex;
        bool unpin = _unpinOnDrop;
        EndAppDrag();
        if (app != null) CommitDrop(app, index, unpin);
        Dispatcher.InvokeAsync(() => _suppressClick = false, DispatcherPriority.Background);
    }

    private void App_LostCapture(object sender, MouseEventArgs e)
    {
        if (_appDragging && Mouse.LeftButton != MouseButtonState.Pressed) return; // normales Loslassen läuft über PreviewUp
        if (_appDragging) EndAppDrag();
    }

    private void EndAppDrag()
    {
        if (_dragButton != null)
        {
            _dragButton.Opacity = 1;
            _dragButton.Cursor = null;
            if (_dragButton.IsMouseCaptured) _dragButton.ReleaseMouseCapture();
        }
        DropMarker.Visibility = Visibility.Collapsed;
        _appDragging = false;
        _dragApp = null;
        _dragButton = null;
        _dropIndex = -1;
        _unpinOnDrop = false;
    }

    private static bool CanPin(AppItem app) => app.IsPinned || !string.IsNullOrEmpty(app.LaunchPath ?? app.ExePath);

    /// <summary>Berechnet, wo das gezogene Symbol landen würde, und zeigt die Markierung dort an.</summary>
    private void UpdateDropTarget(Point p)
    {
        var app = _dragApp!;
        // Angeheftete App weit vom Dock weggezogen → loslassen löst sie
        bool away = IsTop ? p.Y > AppsList.ActualHeight + 60 : p.Y < -60;
        _unpinOnDrop = app.IsPinned && away;
        if (_unpinOnDrop)
        {
            _dragButton!.Opacity = 0.2;
            DropMarker.Visibility = Visibility.Collapsed;
            _dropIndex = -1;
            return;
        }
        _dragButton!.Opacity = 0.45;

        var others = new List<(AppItem App, double Left, double Right)>();
        foreach (var a in _apps)
        {
            if (a == app || AppsList.ItemContainerGenerator.ContainerFromItem(a) is not FrameworkElement c) continue;
            double left = c.TranslatePoint(new Point(0, 0), AppsList).X;
            others.Add((a, left, left + c.ActualWidth));
        }
        if (others.Count == 0) return;

        int index = others.Count(o => (o.Left + o.Right) / 2 < p.X);
        int pinnedOthers = others.Count(o => o.App.IsPinned);
        // Angeheftete Apps bleiben vorne. Eine laufende App bis zu den angehefteten ziehen = anheften.
        if (app.IsPinned) index = Math.Min(index, pinnedOthers);
        else if (!CanPin(app)) index = Math.Max(index, pinnedOthers);
        _dropIndex = index;
        DropMarker.Background = !app.IsPinned && index <= pinnedOthers ? Brushes.Gold : (Brush)FindResource("Accent");

        double x = index == 0 ? others[0].Left : others[index - 1].Right;
        if (index > 0 && index < others.Count) x = (others[index - 1].Right + others[index].Left) / 2;
        var pt = AppsList.TranslatePoint(new Point(x, 0), DropCanvas);
        Canvas.SetLeft(DropMarker, pt.X - DropMarker.Width / 2);
        Canvas.SetTop(DropMarker, (DropCanvas.ActualHeight - DropMarker.Height) / 2);
        DropMarker.Visibility = Visibility.Visible;
    }

    private void CommitDrop(AppItem app, int index, bool unpin)
    {
        try
        {
            if (unpin)
            {
                if (app.Pin != null) _settings.Pins.Remove(app.Pin);
                _settings.Save();
                RefreshApps();
                return;
            }
            if (index < 0) return;

            var (order, pinNow) = DropOrder(app, index);
            if (pinNow)
            {
                var launch = app.LaunchPath ?? app.ExePath!;
                app.Pin = new PinnedApp { LaunchPath = launch, ExePath = app.ExePath, Aumid = app.Aumid, Name = app.Name };
                Log.Write($"Per Ziehen angeheftet: {app.Name}");
            }
            if (app.IsPinned)
            {
                _settings.Pins = order.Where(a => a.IsPinned).Select(a => a.Pin!).ToList();
                _settings.Save();
            }
            if (pinNow) app.Pin = null; // das angeheftete Symbol baut RefreshApps neu auf
            Sync(order);                 // Reihenfolge der laufenden Apps merken
            RefreshApps();
        }
        catch (Exception ex) { Log.Error("Ziehen im Dock", ex); }
    }

    /// <summary>Neue Reihenfolge nach dem Ablegen – und ob die App dabei angeheftet wird.</summary>
    private (List<AppItem> Order, bool PinNow) DropOrder(AppItem app, int index)
    {
        var order = _apps.Where(a => a != app).ToList();
        int pinnedOthers = order.Count(a => a.IsPinned);
        index = Math.Clamp(index, 0, order.Count);
        order.Insert(index, app);
        return (order, !app.IsPinned && CanPin(app) && index <= pinnedOthers);
    }

    // ------------------------------------------------------------------ Dateien aufs Dock ziehen = anheften

    private void Apps_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = PinnableFiles(e.Data).Count > 0 ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
        if (e.Effects == DragDropEffects.None) { DropMarker.Visibility = Visibility.Collapsed; return; }
        DropMarker.Background = Brushes.Gold;
        // Markierung hinter den angehefteten Apps
        var lastPinned = _apps.LastOrDefault(a => a.IsPinned);
        double x = 0;
        if (lastPinned != null && AppsList.ItemContainerGenerator.ContainerFromItem(lastPinned) is FrameworkElement c)
            x = c.TranslatePoint(new Point(c.ActualWidth, 0), DropCanvas).X;
        Canvas.SetLeft(DropMarker, x - DropMarker.Width / 2);
        Canvas.SetTop(DropMarker, (DropCanvas.ActualHeight - DropMarker.Height) / 2);
        DropMarker.Visibility = Visibility.Visible;
    }

    private void Apps_DragLeave(object sender, DragEventArgs e) => DropMarker.Visibility = Visibility.Collapsed;

    private void Apps_Drop(object sender, DragEventArgs e)
    {
        DropMarker.Visibility = Visibility.Collapsed;
        var files = PinnableFiles(e.Data);
        if (files.Count == 0) return;
        e.Handled = true;
        try
        {
            var dir = Path.Combine(AppPaths.DataDir, "Pins");
            Directory.CreateDirectory(dir);
            foreach (var file in files)
            {
                PinnedApp pin;
                if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    var copy = Path.Combine(dir, Path.GetFileName(file));
                    File.Copy(file, copy, overwrite: true);
                    var (target, aumid) = ShellInterop.ResolveShortcut(copy);
                    pin = new PinnedApp
                    {
                        LaunchPath = copy,
                        ExePath = target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : null,
                        Aumid = aumid,
                        Name = Path.GetFileNameWithoutExtension(file),
                    };
                }
                else
                {
                    pin = new PinnedApp { LaunchPath = file, ExePath = file, Name = GetAppName(file) };
                }
                if (_settings.Pins.Any(p => string.Equals(p.LaunchPath, pin.LaunchPath, StringComparison.OrdinalIgnoreCase)
                                            || (pin.ExePath != null && string.Equals(p.ExePath, pin.ExePath, StringComparison.OrdinalIgnoreCase))))
                    continue;
                _settings.Pins.Add(pin);
                Log.Write($"Per Datei angeheftet: {pin.Name}");
            }
            _settings.Save();
            RefreshApps();
        }
        catch (Exception ex) { Log.Error("Datei anheften", ex); }
    }

    private static List<string> PinnableFiles(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop) || data.GetData(DataFormats.FileDrop) is not string[] files) return new();
        return files.Where(f => File.Exists(f) && (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                                                || f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    // ------------------------------------------------------------------ App-Leiste: Scrollen & Hover-Animation

    private DockHoverFx? _hoverFx;
    private double _appsOffset;

    private void SetupAppsArea()
    {
        _hoverFx = new DockHoverFx(() => _apps.Select(a => AppsList.ItemContainerGenerator.ContainerFromItem(a)).OfType<FrameworkElement>())
        {
            Mode = _settings.DockHoverEffect ?? "lupe",
        };
        AppsScroller.SizeChanged += (_, _) => LayoutApps();
        AppsList.SizeChanged += (_, _) => LayoutApps();
    }

    /// <summary>Leiste mittig setzen, Scrollposition anwenden und nur seitlich abschneiden (nach oben ist Platz).</summary>
    private void LayoutApps()
    {
        double max = Math.Max(0, AppsList.ActualWidth - AppsScroller.ActualWidth);
        _appsOffset = Math.Clamp(_appsOffset, 0, max);
        Canvas.SetLeft(AppsList, -_appsOffset);
        Canvas.SetTop(AppsList, Math.Round((AppsScroller.ActualHeight - AppsList.ActualHeight) / 2));
        double room = DockHoverFx.Overflow + 20;
        AppsScroller.Clip = new RectangleGeometry(new Rect(-6, IsTop ? -20 : -room, AppsScroller.ActualWidth + 12, AppsScroller.ActualHeight + room + 20));
    }

    private void AppsScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _appsOffset -= e.Delta / 2.0;
        LayoutApps();
        e.Handled = true;
    }

    private void AppsScroller_MouseMove(object sender, MouseEventArgs e)
    {
        if (_appDragging || _dragging || _hoverFx == null) return;
        _hoverFx.Move(e.GetPosition(AppsList).X);
    }

    private void AppsScroller_MouseLeave(object sender, MouseEventArgs e) => _hoverFx?.Leave();

    internal void SetHoverEffect(string mode)
    {
        _settings.DockHoverEffect = mode;
        _settings.Save();
        foreach (var d in _secondary) d.SetHoverMode(mode);
        if (_hoverFx == null) return;
        _hoverFx.Leave();
        _hoverFx.Simulate(null); // alles in Ruhelage, Effekte entfernen
        _hoverFx.Mode = mode;
    }

    // ------------------------------------------------------------------ Für das Einstellungsfenster

    internal Desktop.DesktopHost? DesktopHost => _desktop;
    internal string? ActiveHotkey => _activeHotkey;
    internal Task AskWeatherCityAsync() => WeatherW.AskCityAsync();
    internal void ApplyFocusSettings() => FocusW.ApplySettings();

    internal void SetPreviews(bool enabled)
    {
        _settings.ShowPreviews = enabled;
        _settings.Save();
        AppItem.PreviewsEnabled = enabled;
        if (!enabled) HidePreview();
        foreach (var app in _apps) app.NotifyChanged();
    }

    internal void SetSecondaryDocks(bool enabled)
    {
        _settings.SecondaryDocks = enabled;
        _settings.Save();
        ApplySecondaryDocks();
    }

    // ------------------------------------------------------------------ Weitere Bildschirme

    private readonly List<SecondaryDock> _secondary = new();

    private static bool SameRect(Win32.RECT a, Win32.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>Ein Dock pro weiterem Bildschirm anlegen bzw. entfernen (Einstellung, an-/abgesteckte Bildschirme).</summary>
    private void ApplySecondaryDocks()
    {
        if (_hwnd == IntPtr.Zero || _snapshotPath != null || _cleanedUp) return;
        try
        {
            var monitors = _settings.SecondaryDocks ? Win32.GetMonitors().Where(m => !m.Primary).ToList() : new();
            foreach (var d in _secondary.ToList())
            {
                if (monitors.Any(m => SameRect(m.Bounds, d.Monitor.Bounds) && m.Handle == d.Monitor.Handle)) continue;
                _secondary.Remove(d);
                d.Close();
            }
            foreach (var m in monitors)
            {
                if (_secondary.Any(d => SameRect(d.Monitor.Bounds, m.Bounds) && d.Monitor.Handle == m.Handle)) continue;
                var dock = new SecondaryDock(this, m);
                dock.SetHoverMode(_settings.DockHoverEffect ?? "lupe");
                dock.AppAnimations = _settings.AppAnimations;
                _secondary.Add(dock);
                dock.Show();
                Log.Write($"Dock auf weiterem Bildschirm {m.Bounds}");
            }
            _hider.IncludeSecondary = ShouldHideTaskbar && _secondary.Count > 0;
            UpdateSecondaryLooks();
            foreach (var d in _secondary) d.Place(BarHeight, DockScale, IsTop, force: true);
            UpdateSecondaryApps();
        }
        catch (Exception ex) { Log.Error("Dock weiterer Bildschirm", ex); }
    }

    private void UpdateSecondaryLooks()
    {
        foreach (var d in _secondary)
            d.SetLook(DockBg.Background, DockBg.BorderBrush, DockBg.Effect, DockBg.CornerRadius, DockBg.BorderThickness,
                BaseMargin(), DockContent.Padding, RootGrid.LayoutTransform, IsTop);
    }

    /// <summary>Angeheftete Apps plus die Apps mit Fenstern auf dem jeweiligen Bildschirm.</summary>
    private void UpdateSecondaryApps()
    {
        if (_secondary.Count == 0) return;
        var fg = Win32.GetForegroundWindow();
        var monitorOf = new Dictionary<IntPtr, IntPtr>();
        foreach (var app in _apps)
            foreach (var w in app.Windows)
                monitorOf[w.Hwnd] = Win32.MonitorFromWindow(w.Hwnd, Win32.MONITOR_DEFAULTTONEAREST);

        foreach (var dock in _secondary)
        {
            var list = new List<AppItem>();
            foreach (var app in _apps)
            {
                var here = app.Windows.Where(w => monitorOf.GetValueOrDefault(w.Hwnd) == dock.Monitor.Handle).ToList();
                if (here.Count == 0 && !app.IsPinned) continue;
                var view = new AppItem(app.Key)
                {
                    Name = app.Name,
                    ExePath = app.ExePath,
                    Aumid = app.Aumid,
                    LaunchPath = app.LaunchPath,
                    Pin = app.Pin,
                    Icon = app.Icon,
                };
                view.Windows.AddRange(here);
                view.EndUpdate(fg);
                list.Add(view);
            }
            dock.SetApps(list);
        }
    }

    /// <summary>Liegt ein Vollbild-Fenster genau über diesem Bildschirm?</summary>
    private static bool IsFullscreenOn(IntPtr window, Win32.MonitorInfo monitor)
    {
        if (NotFullscreenClasses.Contains(Win32.GetClassName(window))) return false;
        if (Win32.MonitorFromWindow(window, Win32.MONITOR_DEFAULTTONEAREST) != monitor.Handle) return false;
        if (!Win32.GetWindowRect(window, out var r)) return false;
        var m = monitor.Bounds;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom;
    }

    // ------------------------------------------------------------------ Schnellsuche & Einstellungen

    private const int SearchHotkeyId = 0x5444; // "TD"
    /// <summary>Nachricht an das laufende Dock: Einstellungen öffnen (von "TaskDock.exe --settings").</summary>
    public const int OpenSettingsMessage = 0x8000 + 0x54; // WM_APP + 0x54
    /// <summary>Nachricht an das laufende Dock: Musik-App öffnen und maximieren (von "TaskDock.exe --open-player").</summary>
    public const int OpenPlayerMessage = 0x8000 + 0x55;
    private Search.SearchWindow? _search;
    private SettingsWindow? _settingsWindow;
    private string? _activeHotkey;

    /// <summary>Meldet das Tastenkürzel der Suche an; ist es schon belegt (z. B. PowerToys), Strg+Alt+Leertaste.</summary>
    internal void RegisterSearchHotkey()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32.UnregisterHotKey(_hwnd, SearchHotkeyId);
        _activeHotkey = null;
        var wanted = _settings.SearchHotkey;
        if (string.IsNullOrWhiteSpace(wanted) || wanted.Equals("Aus", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var candidate in new[] { wanted, "Ctrl+Alt+Space" }.Distinct())
        {
            if (Win32.ParseHotkey(candidate) is not { } hk) continue;
            if (Win32.RegisterHotKey(_hwnd, SearchHotkeyId, hk.Mods, hk.Vk))
            {
                _activeHotkey = candidate;
                break;
            }
            Log.Write($"Tastenkürzel {candidate} ist schon belegt");
        }
        var label = HotkeyLabel(_activeHotkey);
        SearchButton.ToolTip = label != null ? $"Suchen ({label})" : "Suchen";
        if (_search != null) _search.HotkeyText = label ?? "";
        Log.Write($"Schnellsuche: {_activeHotkey ?? "kein Tastenkürzel"}");
    }

    internal static string? HotkeyLabel(string? hotkey) => hotkey?
        .Replace("Ctrl", "Strg").Replace("Space", "Leertaste").Replace("+", " + ");

    private void Search_Click(object sender, RoutedEventArgs e) => OpenSearch();

    private void OpenSearch()
    {
        try
        {
            if (_search == null)
            {
                _search = new Search.SearchWindow(_settings, OpenSettingsWindow) { HotkeyText = HotkeyLabel(_activeHotkey) ?? "" };
            }
            _search.Toggle();
        }
        catch (Exception ex) { Log.Error("Schnellsuche öffnen", ex); }
    }

    internal void OpenSettingsWindow()
    {
        try
        {
            if (_settingsWindow == null || !_settingsWindow.IsLoaded)
            {
                var window = new SettingsWindow(_settings, this);
                window.Closed += (_, _) => { if (ReferenceEquals(_settingsWindow, window)) _settingsWindow = null; };
                _settingsWindow = window;
                _settingsWindow.Show();
            }
            // War es minimiert oder liegt hinter anderen Fenstern: wiederherstellen und nach vorne holen
            // (das Dock zeigt eigene Fenster nicht als App – sonst käme man an ein minimiertes Fenster nicht mehr heran)
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            if (!_settingsWindow.IsVisible) _settingsWindow.Show();
            _settingsWindow.Topmost = true;
            _settingsWindow.Topmost = false;
            _settingsWindow.Activate();
            Win32.SetForegroundWindow(new WindowInteropHelper(_settingsWindow).Handle);
        }
        catch (Exception ex) { Log.Error("Einstellungen öffnen", ex); }
    }

    // ------------------------------------------------------------------ Start-Knopf

    private void Start_Click(object sender, RoutedEventArgs e) => Win32.SendKeys(Win32.VK_LWIN);

    private void Start_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Win32.SendKeys(Win32.VK_LWIN, (byte)'X');
    }

    // ------------------------------------------------------------------ Dock-Menü & Verschieben

    private void Dock_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        DockContent.CaptureMouse();
        DockContent.Cursor = Cursors.SizeNS;
        e.Handled = true;
    }

    private void Dock_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        DockContent.ReleaseMouseCapture();
        DockContent.Cursor = null;
        if (!Win32.GetCursorPos(out var p)) return;
        var monitor = Win32.GetPrimaryMonitor(out _);
        SetEdge(p.Y < monitor.Top + monitor.Height / 2 ? "top" : "bottom");
    }

    private void Dock_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowDockMenu(DockContent);
    }

    internal void ShowDockMenu(UIElement target)
    {
        var menu = BuildDockMenu();
        menu.Placement = PlacementMode.MousePoint;
        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private ContextMenu BuildDockMenu()
    {
        var menu = new ContextMenu();
        if (_updater.Available is { } update)
            menu.Items.Add(Item($"Update auf {update.Version.ToString(3)} installieren", () => _ = InstallUpdateAsync()));
        menu.Items.Add(Item("Einstellungen …", OpenSettingsWindow));
        menu.Items.Add(Item("Suchen …", OpenSearch));
        menu.Items.Add(new Separator());

        var widgets = new MenuItem { Header = "Widgets" };
        widgets.Items.Add(Toggle("Claude-Status", _settings.ShowClaude, v => _settings.ShowClaude = v));
        widgets.Items.Add(Toggle("Musik", _settings.ShowMedia, v => _settings.ShowMedia = v));
        widgets.Items.Add(Toggle("Fokus-Timer", _settings.ShowFocus, v => _settings.ShowFocus = v));
        widgets.Items.Add(Toggle("Wetter", _settings.ShowWeather, v => _settings.ShowWeather = v));
        widgets.Items.Add(Toggle("CPU & RAM", _settings.ShowStats, v => _settings.ShowStats = v));
        widgets.Items.Add(Toggle("Bluetooth", _settings.ShowBluetooth, v => _settings.ShowBluetooth = v));
        widgets.Items.Add(Toggle("Ton & Lautstärkemixer", _settings.ShowSound, v => _settings.ShowSound = v));
        widgets.Items.Add(Toggle("Netzwerk & Akku", _settings.ShowSystem, v => _settings.ShowSystem = v));
        menu.Items.Add(widgets);

        var desk = new MenuItem { Header = "Desktop" };
        desk.Items.Add(Toggle("Live-Hintergrund", _settings.DesktopWallpaper, v =>
        {
            _settings.DesktopWallpaper = v;
            _desktop?.ApplyWallpaper();
        }));
        var lyrics = Toggle("Songtexte", _settings.DesktopLyrics, v =>
        {
            _settings.DesktopLyrics = v;
            _desktop?.ApplyWallpaper();
        });
        lyrics.IsEnabled = _settings.DesktopWallpaper || (_desktop?.EngineMode ?? false); // Songtexte laufen auf dem Live-Hintergrund
        desk.Items.Add(lyrics);

        var styleMenu = new MenuItem { Header = "Songtext-Stil", IsEnabled = _settings.DesktopWallpaper || (_desktop?.EngineMode ?? false) };
        foreach (var (_, id, name) in Desktop.LyricsRenderer.Styles)
        {
            var styleId = id;
            var mi = Item(name, () =>
            {
                _settings.LyricsStyle = styleId;
                _settings.Save();
                _desktop?.ApplyWallpaper();
            });
            mi.IsChecked = Desktop.LyricsRenderer.Parse(_settings.LyricsStyle) == Desktop.LyricsRenderer.Parse(id);
            styleMenu.Items.Add(mi);
        }
        desk.Items.Add(styleMenu);

        var sizeMenu = new MenuItem { Header = "Songtext-Größe", IsEnabled = _settings.DesktopWallpaper || (_desktop?.EngineMode ?? false) };
        foreach (var (sizeId, sizeName) in new[] { ("s", "Klein"), ("m", "Mittel"), ("l", "Groß") })
        {
            var mi = Item(sizeName, () =>
            {
                _settings.LyricsSize = sizeId;
                _settings.Save();
                _desktop?.ApplyWallpaper();
            });
            mi.IsChecked = (_settings.LyricsSize ?? "m") == sizeId;
            sizeMenu.Items.Add(mi);
        }
        desk.Items.Add(sizeMenu);

        var fontMenu = new MenuItem { Header = "Songtext-Schrift", IsEnabled = _settings.DesktopWallpaper || (_desktop?.EngineMode ?? false) };
        foreach (var (fontId, fontName, family) in Desktop.LyricsRenderer.Fonts)
        {
            var fid = fontId;
            var mi = Item(fontName, () =>
            {
                _settings.LyricsFont = fid;
                _settings.Save();
                _desktop?.ApplyWallpaper();
            });
            if (family != null) mi.FontFamily = new FontFamily(family);
            mi.IsChecked = (_settings.LyricsFont ?? "auto") == fid;
            fontMenu.Items.Add(mi);
        }
        desk.Items.Add(fontMenu);

        double offset = _desktop?.CurrentLyricsOffset ?? 0;
        var timing = new MenuItem
        {
            Header = offset == 0 ? "Songtext-Timing (dieser Song)" : $"Songtext-Timing (dieser Song: {offset:+0.0;-0.0} s)",
            IsEnabled = (_settings.DesktopWallpaper || (_desktop?.EngineMode ?? false)) && _settings.DesktopLyrics,
        };
        timing.Items.Add(Item("0,5 s früher (Text kommt zu spät)", () => _desktop?.AdjustLyricsOffset(-0.5)));
        timing.Items.Add(Item("0,5 s später (Text kommt zu früh)", () => _desktop?.AdjustLyricsOffset(0.5)));
        timing.Items.Add(Item("Zurücksetzen", () => _desktop?.AdjustLyricsOffset(0)));
        desk.Items.Add(timing);
        desk.Items.Add(new Separator());
        foreach (var (id, name) in Desktop.DesktopHost.Widgets)
        {
            var widgetId = id;
            desk.Items.Add(Toggle(name, _desktop?.IsWidgetVisible(id) ?? true, v => _desktop?.SetWidgetVisible(widgetId, v)));
        }
        var deskStyle = new MenuItem { Header = "Widget-Stil" };
        foreach (var (styleId, styleName) in Desktop.DeskThemes.All)
        {
            var sid = styleId;
            var mi = Item(styleName, () =>
            {
                _settings.DeskStyle = sid;
                _settings.Save();
                _desktop?.ApplyDeskStyle();
            });
            mi.IsChecked = (_settings.DeskStyle ?? "glass") == sid;
            deskStyle.Items.Add(mi);
        }
        desk.Items.Add(deskStyle);
        var clockDesign = new MenuItem { Header = "Uhr-Design" };
        foreach (var (designId, designName) in Desktop.DeskClock.Designs)
        {
            var did = designId;
            var mi = Item(designName, () => _desktop?.SetClockDesign(did));
            mi.IsChecked = (_settings.DeskClockDesign ?? "standard") == did;
            clockDesign.Items.Add(mi);
        }
        desk.Items.Add(clockDesign);
        desk.Items.Add(new Separator());
        desk.Items.Add(Toggle("Equalizer", _settings.ShowEqualizer, v => { _settings.ShowEqualizer = v; _desktop?.ApplyWallpaper(); }));
        desk.Items.Add(Toggle("Desktop-Symbole ausblenden", _settings.HideDesktopIcons, v => { _settings.HideDesktopIcons = v; _desktop?.ApplyWallpaper(); }));
        desk.Items.Add(Item("Widgets an ihren Startplatz", () => _desktop?.ResetPositions()));
        menu.Items.Add(desk);

        menu.Items.Add(Item("Wetter-Ort ändern …", () => _ = WeatherW.AskCityAsync()));

        var position = new MenuItem { Header = "Position" };
        var bottom = Item("Unten", () => SetEdge("bottom"));
        bottom.IsChecked = !IsTop;
        var top = Item("Oben", () => SetEdge("top"));
        top.IsChecked = IsTop;
        position.Items.Add(bottom);
        position.Items.Add(top);
        menu.Items.Add(position);

        var sizeItem = new MenuItem { Header = "Größe" };
        foreach (var (id, name, _) in DockSizes)
        {
            var sizeId = id;
            var mi = Item(name, () =>
            {
                _settings.DockSize = sizeId;
                _settings.Save();
                ApplyDockSize();
            });
            mi.IsChecked = (_settings.DockSize ?? "m") == sizeId;
            sizeItem.Items.Add(mi);
        }
        menu.Items.Add(sizeItem);

        var styleItem = new MenuItem { Header = "Dock-Stil" };
        foreach (var (id, name) in DockStyles.All)
        {
            var styleId = id;
            var mi = Item(name, () => SetDockStyle(styleId));
            mi.IsChecked = (_settings.DockStyle ?? "standard") == styleId;
            styleItem.Items.Add(mi);
        }
        styleItem.Items.Add(new Separator());
        var floatingItem = Item("Schwebend mit runden Ecken", () => SetDockFloating(true));
        floatingItem.IsChecked = _settings.DockFloating;
        var edgeItem = Item("Randlos (wie Windows)", () => SetDockFloating(false));
        edgeItem.IsChecked = !_settings.DockFloating;
        styleItem.Items.Add(floatingItem);
        styleItem.Items.Add(edgeItem);
        styleItem.Items.Add(new Separator());
        var hoverItem = new MenuItem { Header = "Animation beim Drüberfahren" };
        foreach (var (modeId, modeName) in DockHoverFx.Modes)
        {
            var mid = modeId;
            var mi = Item(modeName, () => SetHoverEffect(mid));
            mi.IsChecked = (_settings.DockHoverEffect ?? "lupe") == mid;
            hoverItem.Items.Add(mi);
        }
        styleItem.Items.Add(hoverItem);
        var autoHide = new MenuItem { Header = "Automatisch ausblenden", IsCheckable = true, IsChecked = _settings.DockAutoHide };
        autoHide.Click += (_, _) => SetAutoHide(autoHide.IsChecked);
        styleItem.Items.Add(autoHide);
        styleItem.Items.Add(new Separator());
        styleItem.Items.Add(Toggle("Einheitliche Symbol-Kacheln", _settings.IconTiles, v => SetExtra(() => _settings.IconTiles = v)));
        styleItem.Items.Add(Toggle("Akzentfarbe aus dem Album-Cover", _settings.CoverAccent, v => SetExtra(() => _settings.CoverAccent = v)));
        styleItem.Items.Add(Toggle("Symbole gleiten und hüpfen", _settings.AppAnimations, v => SetExtra(() => _settings.AppAnimations = v)));
        styleItem.Items.Add(Toggle("Dynamic Island", _settings.ShowIsland, v => SetExtra(() => _settings.ShowIsland = v)));
        styleItem.Items.Add(Toggle("Neuer Song in der Dynamic Island", _settings.IslandSongs, v => SetExtra(() => _settings.IslandSongs = v)));
        styleItem.Items.Add(Toggle("Download-Stapel", _settings.ShowDownloads, v => SetExtra(() => _settings.ShowDownloads = v)));
        styleItem.Items.Add(Toggle("Netzwerk-Tempo", _settings.ShowNetSpeed, v => SetExtra(() => _settings.ShowNetSpeed = v)));
        menu.Items.Add(styleItem);

        menu.Items.Add(new Separator());
        menu.Items.Add(Toggle("Fenstervorschau beim Drüberfahren", _settings.ShowPreviews, v =>
        {
            _settings.ShowPreviews = v;
            AppItem.PreviewsEnabled = v;
            if (!v) HidePreview();
            foreach (var app in _apps) app.NotifyChanged();
        }));
        menu.Items.Add(Toggle("Windows-Taskleiste ausblenden", _settings.HideWindowsTaskbar, v =>
        {
            _settings.HideWindowsTaskbar = v;
            ApplyTaskbarHiding();
        }));
        menu.Items.Add(Toggle("Mit Windows starten", Autostart.IsEnabled(), Autostart.Set));

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Task-Manager", () => Run("taskmgr.exe")));
        menu.Items.Add(Item("Windows-Einstellungen", () => Run("ms-settings:")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("TaskDock beenden", Close));
        return menu;
    }

    // ------------------------------------------------------------------ Testmodus (--snapshot)

    /// <summary>
    /// Zeichnet das Dock unsichtbar außerhalb des Bildschirms und speichert es als PNG.
    /// Keine AppBar, kein Ausblenden der Taskleiste – stört also nichts, was gerade läuft.
    /// </summary>
    private void StartSnapshotMode()
    {
        var monitor = Win32.GetPrimaryMonitor(out var hMonitor);
        _scale = Win32.GetMonitorScale(hMonitor);
        int height = (int)Math.Ceiling(BarHeight * DockScale * _scale) + OverflowPx;
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, -30000, -30000, monitor.Width, height, Win32.SWP_NOACTIVATE | 0x0004 /*NOZORDER*/);

        _tracker = new WindowTracker();
        RefreshApps();
        foreach (var a in _apps)
            Log.Write($"DIAG app: {a.Name} | key={a.Key} | fenster={a.Windows.Count} | start={a.LaunchPath}");
        _desktop = new Desktop.DesktopHost(_settings, snapshot: true);
        _desktop.Start();
        if (Environment.GetCommandLineArgs().Contains("--preview-test"))
        {
            Dispatcher.InvokeAsync(async () =>
            {
                try { await PreviewTestAsync(); }
                catch (Exception ex) { Log.Error("Vorschau-Test", ex); }
                Close();
            });
            return;
        }
        Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(8000); // Widgets, Songtext und Audio laden lassen
            try
            {
                Log.Write("DIAG media: " + MediaW.DebugText);
                Log.Write("DIAG claude: " + ClaudeW.DebugText);
                Log.Write("DIAG system: " + StatsW.DebugText);
                Log.Write("DIAG lautstärke: " + (CoreAudio.Get() is { } vol ? $"{vol.Level * 100:0} %{(vol.Muted ? " (stumm)" : "")}" : "nicht lesbar"));
                var basePath = Path.ChangeExtension(_snapshotPath!, null);
                if (await BluetoothW.PrepareSnapshotAsync() is { } btPanel)
                {
                    Log.Write("DIAG bluetooth: " + BluetoothW.DebugText);
                    SaveStandalone(btPanel, basePath + "-bt.png", 360);
                }
                if (SoundW.PrepareSnapshot() is { } mixerPanel)
                {
                    await Task.Delay(400); // Pegel ein paar Mal messen
                    SoundW.PrepareSnapshot();
                    Log.Write("DIAG mixer: " + SoundW.DebugText);
                    SaveStandalone(mixerPanel, basePath + "-mixer.png", 440);
                }
                if (await WeatherW.PrepareSnapshotAsync() is { } weatherPanel)
                {
                    Log.Write("DIAG wetter: " + WeatherW.DebugText);
                    SaveStandalone(weatherPanel, basePath + "-weather.png", 440);
                }
                if (FocusW.PrepareSnapshot() is { } focusPanel)
                {
                    Log.Write("DIAG fokus: " + FocusW.DebugText);
                    SaveStandalone(focusPanel, basePath + "-focus.png", 320);
                }
                SaveSnapshot(_snapshotPath!);
                SaveHoverSnapshots(basePath);
                SaveDockStyleSnapshots(basePath);
                SaveDragSnapshot(basePath + "-drag.png");
                SaveMenuSnapshot(basePath + "-menu.png");
                _desktop.SaveSnapshots(basePath);
                await _desktop.SnapshotDeskStylesAsync(basePath);
                await _desktop.SnapshotClockDesignsAsync(basePath);
                await _desktop.SnapshotLyricStylesAsync(basePath);
                await SaveSearchSnapshotsAsync(basePath);
            }
            catch (Exception ex) { Log.Error("Snapshot", ex); }
            Close();
        });
    }

    /// <summary>
    /// Testet die Fenstervorschau mit einem eigenen Testfenster (außerhalb des Bildschirms, keine fremden Inhalte).
    /// Die Vorschau steht 6 s unten auf dem Hauptbildschirm; ihr Rechteck kommt ins Protokoll.
    /// </summary>
    private async Task PreviewTestAsync()
    {
        var text = new TextBlock
        {
            Text = "TaskDock\nVorschau-Test",
            FontSize = 54,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var test = new Window
        {
            Title = "Vorschau-Testfenster",
            Width = 800,
            Height = 450,
            Left = 1500,
            Top = 200,
            ShowActivated = false,
            ShowInTaskbar = false,
            Content = new Grid
            {
                Background = new LinearGradientBrush(Color.FromRgb(0xFF, 0x5F, 0x6D), Color.FromRgb(0x3A, 0x7B, 0xD5), 30),
                Children = { text },
            },
        };
        test.Show();
        await Task.Delay(800);
        var hwnd = new WindowInteropHelper(test).Handle;
        var item = new AppItem("test") { Name = "Testfenster", Icon = _apps.FirstOrDefault(a => a.Icon != null)?.Icon };
        item.Windows.Add(new WindowInfo { Hwnd = hwnd, Title = "Vorschau-Testfenster" });
        item.Windows.Add(new WindowInfo { Hwnd = hwnd, Title = "Zweites Fenster mit einem ziemlich langen Titel" });
        var mon = Win32.GetPrimaryMonitor(out _);
        _preview = new PreviewWindow();
        _preview.ShowFor(item, new Rect(mon.Left + 600, mon.Bottom - 70, 50, 50), false);
        await Task.Delay(500);
        Win32.GetWindowRect(_preview.Handle, out var r);
        Log.Write($"DIAG vorschau: {r} sichtbar={_preview.IsVisible}");
        await Task.Delay(6000);
        _preview.HidePreview();
        test.Close();
    }

    /// <summary>Testmodus: Suche (mit echten Treffern) und Einstellungsfenster zeichnen, ohne sie zu zeigen.</summary>
    private async Task SaveSearchSnapshotsAsync(string basePath)
    {
        var search = new Search.SearchWindow(_settings, () => { }) { HotkeyText = "Alt + Leertaste" };
        foreach (var (query, name) in new[] { ("spo", "apps"), ("12*7+3", "calc"), ("blue", "settings") })
        {
            var results = await search.TestSearchAsync(query);
            Log.Write($"DIAG suche '{query}': " + string.Join(" | ", results.Select(r => $"{r.KindText}: {r.Title} ({r.Score})")));
            search.ShowResultsForSnapshot(query, results);
            var frame = search.Frame_;
            search.Content = null;
            SaveStandalone(frame, $"{basePath}-search-{name}.png", 652);
            search.Content = frame;
        }
        search.Close();

        var settings = new SettingsWindow(_settings, this);
        SaveStandalone(settings.SnapshotContent(), $"{basePath}-settings.png", 860);
        settings.Close();
    }

    /// <summary>Testmodus: jede Hover-Animation im Endzustand zeichnen (Maus über dem 5. Symbol).</summary>
    private void SaveHoverSnapshots(string basePath)
    {
        if (_hoverFx == null || _apps.Count < 5) return;
        UpdateLayout();
        var original = _hoverFx.Mode;
        double x = 4 * 44 + 22; // Mitte des 5. Symbols
        foreach (var (mode, _) in DockHoverFx.Modes)
        {
            _hoverFx.Mode = mode;
            _hoverFx.Simulate(null);
            _hoverFx.Simulate(x);
            UpdateLayout();
            SaveSnapshot($"{basePath}-hover-{mode}.png");
        }
        _hoverFx.Simulate(null);
        _hoverFx.Mode = original;
    }

    /// <summary>Testmodus: jeden Dock-Stil einmal zeichnen (nur für diesen Lauf, nichts wird gespeichert).</summary>
    private void SaveDockStyleSnapshots(string basePath)
    {
        string style = _settings.DockStyle;
        bool floating = _settings.DockFloating;
        foreach (var (id, _) in DockStyles.All)
        {
            _settings.DockStyle = id;
            ApplyDockStyle();
            UpdateLayout();
            SaveSnapshot($"{basePath}-dockstyle-{id}.png");
            if (id == "light")
            {
                if (FocusW.PrepareSnapshot() is { } focus) SaveStandalone(focus, $"{basePath}-light-focus.png", 320);
                if (SoundW.PrepareSnapshot() is { } mixer) SaveStandalone(mixer, $"{basePath}-light-mixer.png", 440);
                SaveMenuSnapshot($"{basePath}-light-menu.png");
            }
        }
        _settings.DockFloating = false;
        _settings.DockStyle = "standard";
        ApplyDockStyle();
        UpdateLayout();
        SaveSnapshot($"{basePath}-dockstyle-randlos.png");
        _settings.DockFloating = floating;
        _settings.DockStyle = style;
        ApplyDockStyle();
        UpdateLayout();
    }

    /// <summary>Testmodus: Ziehen simulieren (laufende App zwischen die angehefteten) – ohne etwas zu speichern.</summary>
    private void SaveDragSnapshot(string path)
    {
        var app = _apps.LastOrDefault(a => !a.IsPinned) ?? _apps.LastOrDefault();
        if (app == null || AppsList.ItemContainerGenerator.ContainerFromItem(app) is not FrameworkElement el) return;
        var second = _apps.Count > 2 ? AppsList.ItemContainerGenerator.ContainerFromItem(_apps[2]) as FrameworkElement : null;
        double x = second?.TranslatePoint(new Point(4, 0), AppsList).X ?? 0;
        _dragApp = app;
        _dragButton = el;
        _appDragging = true;
        UpdateDropTarget(new Point(x, 10));
        var (order, pinNow) = DropOrder(app, _dropIndex);
        Log.Write($"DIAG ziehen: {app.Name} → Platz {_dropIndex}, anheften={pinNow} | {string.Join(", ", order.Select(a => (a.IsPinned ? "📌" : "") + a.Name))}");
        UpdateDropTarget(new Point(x, -100));
        Log.Write($"DIAG ziehen weg: lösen={_unpinOnDrop}");
        UpdateDropTarget(new Point(x, 10));
        SaveSnapshot(path);
        EndAppDrag();
    }

    private void SaveSnapshot(string path)
    {
        var root = (FrameworkElement)Content;
        root.UpdateLayout();
        int w = (int)Math.Ceiling(root.ActualWidth), h = (int)Math.Ceiling(root.ActualHeight) + 60;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var wallpaper = new LinearGradientBrush(Color.FromRgb(0x1D, 0x3B, 0x6E), Color.FromRgb(0x5B, 0x2C, 0x6F), 0);
            dc.DrawRectangle(wallpaper, null, new Rect(0, 0, w, h));
            // feste Ansicht: sonst skaliert der Pinsel je nach Schatten (Effekt-Rand) unterschiedlich
            var brush = new VisualBrush(root)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, root.ActualWidth, root.ActualHeight),
                Stretch = Stretch.None,
            };
            dc.DrawRectangle(brush, null, new Rect(0, 60, root.ActualWidth, root.ActualHeight));
        }
        SavePng(dv, w, h, path);
    }

    private void SaveMenuSnapshot(string path)
    {
        var source = BuildDockMenu();
        var items = source.Items.Cast<object>().ToList();
        source.Items.Clear();
        var menu = new Menu { Background = Brushes.Transparent, Foreground = (Brush)FindResource("TextPrimary") };
        menu.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(StackPanel)));
        foreach (var item in items) menu.Items.Add(item);
        var frame = new Border
        {
            Background = (Brush)FindResource("MenuBg"),
            BorderBrush = (Brush)FindResource("MenuBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(4),
            Width = 260,
            Child = menu,
        };
        frame.Measure(new Size(260, double.PositiveInfinity));
        frame.Arrange(new Rect(frame.DesiredSize));
        frame.UpdateLayout();
        int w = (int)Math.Ceiling(frame.ActualWidth) + 40, h = (int)Math.Ceiling(frame.ActualHeight) + 40;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x3F, 0x5F)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(frame), null, new Rect(20, 20, frame.ActualWidth, frame.ActualHeight));
        }
        SavePng(dv, w, h, path);
    }

    /// <summary>Zeichnet ein Element, das nicht im Fenster hängt (z. B. Inhalt eines Ausklapp-Fensters).</summary>
    private static void SaveStandalone(FrameworkElement el, string path, double width)
    {
        el.Measure(new Size(width, double.PositiveInfinity));
        el.Arrange(new Rect(el.DesiredSize));
        el.UpdateLayout();
        int w = (int)Math.Ceiling(el.ActualWidth) + 40, h = (int)Math.Ceiling(el.ActualHeight) + 40;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x3F, 0x5F)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(el), null, new Rect(20, 20, el.ActualWidth, el.ActualHeight));
        }
        SavePng(dv, w, h, path);
    }

    private static void SavePng(Visual visual, int w, int h, string path)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    internal void SetEdge(string edge)
    {
        if (_settings.Edge == edge) return;
        _settings.Edge = edge;
        _settings.Save();
        UpdatePosition();
        SchedulePositionUpdate();
    }

    internal void ApplyTaskbarHiding()
    {
        if (ShouldHideTaskbar) _hider.Hide();
        else _hider.Restore();
        UpdatePosition();
        SchedulePositionUpdate();
        _desktop?.ScheduleWallpaperRefresh();
    }

    internal void ApplyWidgetVisibility()
    {
        ClaudeW.Visibility = _settings.ShowClaude ? Visibility.Visible : Visibility.Collapsed;
        MediaW.Visibility = _settings.ShowMedia ? Visibility.Visible : Visibility.Collapsed;
        WeatherW.Visibility = _settings.ShowWeather ? Visibility.Visible : Visibility.Collapsed;
        FocusW.Visibility = _settings.ShowFocus ? Visibility.Visible : Visibility.Collapsed;
        StatsW.Visibility = _settings.ShowStats ? Visibility.Visible : Visibility.Collapsed;
        SystemW.Visibility = _settings.ShowSystem ? Visibility.Visible : Visibility.Collapsed;
        SoundW.Visibility = _settings.ShowSound ? Visibility.Visible : Visibility.Collapsed;
        // Das Bluetooth-Widget blendet sich zusätzlich selbst aus, wenn der PC kein Bluetooth hat
        BluetoothParent.Visibility = _settings.ShowBluetooth ? Visibility.Visible : Visibility.Collapsed;
        ApplyTray();
    }

    // ------------------------------------------------------------------ Infobereich

    private TrayHost? _tray;

    /// <summary>Infobereich-Symbole empfangen (an) oder dem Explorer zurückgeben (aus).</summary>
    private void ApplyTray()
    {
        if (_hwnd == IntPtr.Zero || _snapshotPath != null || _cleanedUp) return;
        try
        {
            if (_settings.ShowTray && _tray == null)
            {
                _tray = new TrayHost(Dispatcher);
                _tray.Start();
                if (!_tray.IsRunning) _tray = null;
                TrayW.Attach(_tray);
                var tray = _tray;
                Dispatcher.InvokeAsync(async () =>
                {
                    foreach (var wait in new[] { 6000, 24000 })
                    {
                        await Task.Delay(wait);
                        if (tray != null && tray == _tray)
                            Log.Write($"Infobereich: {tray.Icons.Count} Symbole ({tray.Describe()}), Taskleisten-Fenster vorne: {tray.IsFirst}");
                    }
                });
            }
            else if (!_settings.ShowTray && _tray != null)
            {
                TrayW.Attach(null);
                _tray.Dispose();
                _tray = null;
            }
            TrayW.Enabled = _settings.ShowTray;
        }
        catch (Exception ex) { Log.Error("Infobereich", ex); }
    }

    private void OpenMenu(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = IsTop ? PlacementMode.Bottom : PlacementMode.Top;
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header, Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception ex) { Log.Error("Menü " + header, ex); }
        };
        return mi;
    }

    private MenuItem Toggle(string header, bool isChecked, Action<bool> apply)
    {
        var mi = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        mi.Click += (_, _) =>
        {
            apply(mi.IsChecked);
            _settings.Save();
            ApplyWidgetVisibility();
        };
        return mi;
    }

    private static void Run(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Starten " + target, ex); }
    }
}
