using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Desktop;

/// <summary>
/// Verwaltet den Live-Hintergrund und die Desktop-Widgets.
/// Ist der Hauptbildschirm verdeckt (Spiel, maximiertes Fenster), pausiert der Hintergrund
/// samt Audio-Analyse, damit er keine Leistung kostet.
/// </summary>
internal sealed class DesktopHost
{
    public static readonly (string Id, string Name)[] Widgets =
    {
        ("clock", "Uhr"),
        ("nowplaying", "Now Playing"),
        ("monitor", "Systemmonitor"),
        ("todo", "To-do-Liste"),
    };

    private readonly Settings _settings;
    private readonly bool _snapshot;
    private readonly AudioSpectrum _audio = new();
    private readonly Dictionary<string, DeskWidgetWindow> _open = new();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _ensuring, _ensureAgain;
    private int _watchTicks;
    private ResourceDictionary _theme;
    private WallpaperWindow? _wallpaper;
    private readonly EngineBackdrop _engine = new();
    private bool _engineMode;
    private int _engineFlip;
    private IntPtr _wallpaperHost, _iconHost;
    private bool _stopped;

    public DesktopHost(Settings settings, bool snapshot = false)
    {
        _settings = settings;
        _snapshot = snapshot;
        _theme = DeskThemes.Get(settings.DeskStyle);
        MediaService.Instance.TrackChanged += () => DeskThemes.UpdateAurora(Palette.FromImage(MediaService.Instance.Cover));
        _engine.Changed += RefreshWidgetGlass;
        _watch.Tick += (_, _) =>
        {
            if (_watchTicks % 3 == 2) CheckEngine(); // alle 3 s reicht: Prozessliste und Fensterbaum sind nicht gratis
            CheckCovered();
            if (++_watchTicks % 20 == 0) ScheduleWallpaperRefresh(); // regelmäßig nachsehen
            // Explorer blendet die Desktop-Symbole beim Umbau des Desktops manchmal wieder ein
            if (_settings.HideDesktopIcons && _watchTicks % 3 == 0) ApplyDesktopIcons();
        };
    }

    /// <summary>
    /// Nach Änderungen der Bildschirmaufteilung (Taskleiste ein/aus, Auflösung, Explorer-Neustart)
    /// malt Windows den Desktop der anderen Monitore manchmal schwarz statt mit dem Hintergrundbild.
    /// Kurz danach wird nachgesehen und das Bild nur dann neu gesetzt, wenn es wirklich fehlt.
    /// </summary>
    public void ScheduleWallpaperRefresh()
    {
        if (_stopped || _snapshot || _engineMode) return;
        if (_ensuring)
        {
            _ensureAgain = true;
            return;
        }
        _ = EnsureWallpaperVisibleAsync();
    }

    private async Task EnsureWallpaperVisibleAsync()
    {
        _ensuring = true;
        try
        {
            do
            {
                _ensureAgain = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 1500 : 2000);
                    if (_stopped) return;
                    if (!DesktopLayer.LooksBlack(_wallpaperHost, includePrimary: _wallpaper == null)) break;
                    Log.Write("Desktop schwarz statt Hintergrundbild – Bild wird neu gesetzt");
                    DesktopLayer.RefreshWallpaper();
                }
            } while (_ensureAgain && !_stopped);
        }
        finally { _ensuring = false; }
    }

    /// <summary>Beim Beenden: sicherstellen, dass auf allen Monitoren wieder das normale Bild zu sehen ist.</summary>
    public void EnsureWallpaperVisibleOnExit()
    {
        if (_snapshot || _engineMode) return;
        var host = _wallpaperHost != IntPtr.Zero ? _wallpaperHost : DesktopLayer.Find().WallpaperHost;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Thread.Sleep(900);
            if (!DesktopLayer.LooksBlack(host, includePrimary: true)) return;
            Log.Write("Beim Beenden: Desktop schwarz – Hintergrundbild wird neu gesetzt");
            DesktopLayer.RefreshWallpaper();
        }
    }

    public void Start()
    {
        if (!_snapshot) (_wallpaperHost, _iconHost) = DesktopLayer.Find();
        _engineMode = !_snapshot && EngineBackdrop.IsActive(_wallpaperHost);
        if (_engineMode) Log.Write("Wallpaper Engine erkannt - Songtexte als Overlay, Glas nach seinem Hintergrund");
        _ = MediaService.Instance.StartAsync();
        ApplyWallpaper();
        ApplyWidgets();
        if (!_snapshot) _watch.Start();
    }

    public bool IsWidgetVisible(string id) =>
        !_settings.DeskWidgets.TryGetValue(id, out var p) || p.Visible;

    public void SetWidgetVisible(string id, bool visible)
    {
        if (!_settings.DeskWidgets.TryGetValue(id, out var p)) _settings.DeskWidgets[id] = p = new DeskPlacement();
        p.Visible = visible;
        _settings.Save();
        ApplyWidgets();
    }

    // ------------------------------------------------------------------ Hintergrund

    /// <summary>Wallpaper Engine zeichnet den Hintergrund: TaskDock zeigt dann nur Songtexte (Overlay) und Glas.</summary>
    public bool EngineMode => _engineMode;

    private void CheckEngine()
    {
        if (_stopped || _snapshot) return;
        bool now = EngineBackdrop.IsActive(_wallpaperHost);
        if (now == _engineMode)
        {
            _engineFlip = 0;
            return;
        }
        if (++_engineFlip < 2) return; // erst umschalten, wenn der neue Zustand zweimal hintereinander gesehen wurde
        _engineFlip = 0;
        _engineMode = now;
        Log.Write(now ? "Wallpaper Engine gestartet - TaskDock-Hintergrund wird durch Overlay ersetzt"
                      : "Wallpaper Engine beendet - TaskDock-Hintergrund kommt zurueck");
        (_wallpaperHost, _iconHost) = DesktopLayer.Find();
        CloseExtras();
        if (_wallpaper != null) CloseWallpaper();
        ApplyWallpaper();
        foreach (var w in _open.Values) w.SetIconHost(_iconHost);
        RefreshWidgetGlass();
        if (!now) ScheduleWallpaperRefresh();
    }

    public void ApplyWallpaper()
    {
        if (_stopped) return;
        // Mit Wallpaper Engine zeichnet TaskDock keinen eigenen Hintergrund: Es bleibt ein durchsichtiges Overlay,
        // solange Songtexte oder der Equalizer (gehoert dann zum Schalter "Live-Hintergrund") gezeigt werden sollen.
        bool want = _engineMode ? _settings.DesktopLyrics || (_settings.DesktopWallpaper && _settings.ShowEqualizer) : _settings.DesktopWallpaper;
        if (_engineMode) _engine.Start(_wallpaperHost, EngineBackdropWanted);
        else _engine.Stop();
        if (want && _wallpaper == null) CreateWallpaper();
        else if (!want && _wallpaper != null) CloseWallpaper();
        ApplyExtraWallpapers(want && !_engineMode && _settings.WallpaperAllMonitors && !_snapshot && _wallpaper != null);
        _wallpaper?.SetLyricsStyle(LyricsRenderer.Parse(_settings.LyricsStyle), LyricsRenderer.SizeFactor(_settings.LyricsSize),
            LyricsRenderer.ParseFont(_settings.LyricsFont));
        LyricsService.ExtraSources = _settings.LyricsExtraSources;
        _wallpaper?.SetEqualizerVisible(_settings.ShowEqualizer && (!_engineMode || _settings.DesktopWallpaper));
        foreach (var (w, _) in _extra) w.SetEqualizerVisible(_settings.ShowEqualizer);
        ApplyDesktopIcons();
        _wallpaper?.SetLyricsEnabled(_settings.DesktopLyrics);
    }

    // ------------------------------------------------------------------ Weitere Bildschirme

    private readonly List<(WallpaperWindow Window, Win32.MonitorInfo Monitor)> _extra = new();
    private string _monitorSignature = "";

    private static bool SameRect(Win32.RECT a, Win32.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    /// <summary>Live-Hintergrund (ohne Songtexte) auf jedem weiteren Bildschirm – oder keiner.</summary>
    private void ApplyExtraWallpapers(bool want)
    {
        var monitors = want ? Win32.GetMonitors().Where(m => !m.Primary).ToList() : new();
        bool closed = false;
        foreach (var e in _extra.ToList())
        {
            if (monitors.Any(m => SameRect(m.Bounds, e.Monitor.Bounds))) continue;
            CloseExtra(e);
            closed = true;
        }
        if (closed) ScheduleWallpaperRefresh(); // dort soll wieder das normale Bild erscheinen
        foreach (var m in monitors)
        {
            if (_extra.Any(e => SameRect(e.Monitor.Bounds, m.Bounds))) continue;
            try
            {
                double scale = Win32.GetMonitorScale(m.Handle);
                var window = new WallpaperWindow(_audio) { Width = m.Bounds.Width / scale, Height = m.Bounds.Height / scale };
                window.SetLyricsEnabled(false);
                if (!EmbedInHost(window, m.Bounds, scale)) continue;
                window.Begin();
                _extra.Add((window, m));
                Log.Write($"Live-Hintergrund auf weiterem Bildschirm {m.Bounds}");
            }
            catch (Exception ex) { Log.Error("Hintergrund weiterer Bildschirm", ex); }
        }
        if (_extra.Count > 0) CheckCovered();
    }

    private void CloseExtra((WallpaperWindow Window, Win32.MonitorInfo Monitor) e)
    {
        _extra.Remove(e);
        try
        {
            e.Window.SetPaused(true);
            e.Window.Close();
        }
        catch (Exception ex) { Log.Error("Hintergrund weiterer Bildschirm schließen", ex); }
    }

    private void CloseExtras()
    {
        foreach (var e in _extra.ToList()) CloseExtra(e);
        if (!_stopped) ScheduleWallpaperRefresh();
    }

    /// <summary>Nach Änderungen der Bildschirme (Auflösung, Anordnung, an-/abgesteckt) alles neu aufbauen.</summary>
    public void OnDisplayChanged()
    {
        if (_stopped || _snapshot) return;
        var sig = string.Join(";", Win32.GetMonitors().Select(m => m.Bounds.ToString()));
        if (sig == _monitorSignature) return;
        bool first = _monitorSignature.Length == 0;
        _monitorSignature = sig;
        if (first) return;
        Log.Write("Bildschirme geändert – Live-Hintergrund wird neu aufgebaut");
        CloseExtras();
        if (_wallpaper != null) CloseWallpaper();
        ApplyWallpaper();
    }

    /// <summary>Hängt ein Hintergrund-Fenster in die Desktop-Ebene und legt es genau auf den Bildschirm.</summary>
    private bool EmbedInHost(WallpaperWindow window, Win32.RECT monitor, double scale)
    {
        if (_wallpaperHost == IntPtr.Zero)
        {
            Log.Write("Live-Hintergrund: keine Desktop-Ebene gefunden");
            window.Close();
            return false;
        }
        // Als Kind-Fenster zählen Left/Top relativ zur Desktop-Ebene (die links beim 2. Monitor beginnen kann).
        // Darum die Zielposition schon vor dem ersten Anzeigen setzen – sonst bleibt ein Abdruck auf dem 2. Monitor.
        var rc = monitor;
        Win32.MapWindowPoints(IntPtr.Zero, EmbedParent, ref rc, 2);
        window.Left = rc.Left / scale;
        window.Top = rc.Top / scale;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (DesktopLayer.Raised) DesktopLayer.EmbedRaised(hwnd, _wallpaperHost);
        else Win32.SetParent(hwnd, _wallpaperHost);
        PlaceInHost(hwnd, monitor);
        window.Show();
        PlaceInHost(hwnd, monitor);
        window.Dispatcher.InvokeAsync(async () =>
        {
            await Task.Delay(400);
            PlaceInHost(hwnd, monitor);
            if (DesktopLayer.Raised)
            {
                await Task.Delay(2000);
                DesktopLayer.LogRaisedLayout(hwnd);
            }
        });
        return true;
    }

    /// <summary>Elternfenster des Live-Hintergrunds: WorkerW, ab Windows 11 24H2 Progman selbst.</summary>
    private IntPtr EmbedParent => DesktopLayer.Raised && DesktopLayer.Progman != IntPtr.Zero ? DesktopLayer.Progman : _wallpaperHost;

    /// <summary>Das Abbild von Wallpaper Engine wird nur gemacht, solange ein Glas-Widget es braucht und man es sieht.</summary>
    private bool EngineBackdropWanted() =>
        _open.Values.Any(w => w.WantsGlass) && !DesktopLayer.IsPrimaryCovered();

    private void CreateWallpaper()
    {
        var monitor = Win32.GetPrimaryMonitor(out var hMonitor);
        double scale = Win32.GetMonitorScale(hMonitor);
        if (_engineMode)
        {
            CreateOverlay(monitor, scale);
            return;
        }
        var window = new WallpaperWindow(_audio)
        {
            Width = monitor.Width / scale,
            Height = monitor.Height / scale,
        };
        _monitorSignature = string.Join(";", Win32.GetMonitors().Select(m => m.Bounds.ToString()));

        if (_snapshot)
        {
            window.Left = -30000;
            window.Top = -30000;
            window.Show();
        }
        else
        {
            if (!EmbedInHost(window, monitor, scale)) return;
            window.Dispatcher.InvokeAsync(async () =>
            {
                await Task.Delay(400);
                // Normales Hintergrundbild auf den anderen Monitoren prüfen – zweimal, weil das Ausblenden
                // der Taskleiste beim Start den Desktop noch einmal umbaut.
                ScheduleWallpaperRefresh();
                await Task.Delay(6000);
                ScheduleWallpaperRefresh();
            });
        }
        window.LyricsOffset = () => CurrentLyricsOffset;
        _wallpaper = window;
        window.Begin();
        window.Dispatcher.BeginInvoke(RefreshWidgetGlass, DispatcherPriority.Loaded);
        if (!_snapshot) CheckCovered();
        Log.Write("Live-Hintergrund gestartet");
    }

    /// <summary>Songtexte fuer Wallpaper Engine: durchsichtiges Fenster ueber den Desktop-Icons, ohne eigenen Hintergrund.</summary>
    private void CreateOverlay(Win32.RECT monitor, double scale)
    {
        var window = new WallpaperWindow(_audio, overlay: true)
        {
            Left = monitor.Left / scale,
            Top = monitor.Top / scale,
            Width = monitor.Width / scale,
            Height = monitor.Height / scale,
        };
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        window.AttachToIconHost(_iconHost);
        window.Show();
        Win32.SetWindowPos(hwnd, IntPtr.Zero, monitor.Left, monitor.Top, monitor.Width, monitor.Height, Win32.SWP_NOACTIVATE | Win32.SWP_NOZORDER);
        window.LyricsOffset = () => CurrentLyricsOffset;
        _wallpaper = window;
        window.Begin();
        CheckCovered();
        Log.Write("Songtext-Overlay fuer Wallpaper Engine gestartet");
    }

    private void PlaceInHost(IntPtr hwnd, Win32.RECT monitor)
    {
        var rc = monitor;
        Win32.MapWindowPoints(IntPtr.Zero, EmbedParent, ref rc, 2);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, rc.Left, rc.Top, monitor.Width, monitor.Height, Win32.SWP_NOACTIVATE | Win32.SWP_NOZORDER);
        if (DesktopLayer.Raised) DesktopLayer.KeepOrder(hwnd, _wallpaperHost);
    }

    private void CloseWallpaper()
    {
        var w = _wallpaper;
        _wallpaper = null;
        if (w == null) return;
        try
        {
            w.SetPaused(true);
            w.Close();
        }
        catch (Exception ex) { Log.Error("Hintergrund schließen", ex); }
        RefreshWidgetGlass();
        ScheduleWallpaperRefresh(); // beim Beenden übernimmt EnsureWallpaperVisibleOnExit
        Log.Write("Live-Hintergrund beendet");
    }

    private void CheckCovered()
    {
        try
        {
            // Effizienzmodus schaltet das Dock (MainWindow.CheckFullscreen) – hier gilt schon ein maximiertes
            // Fenster als "verdeckt", und das Dock soll dann nicht gedrosselt laufen
            _wallpaper?.SetPaused(DesktopLayer.IsPrimaryCovered());
            foreach (var (window, monitor) in _extra)
                window.SetPaused(DesktopLayer.IsMonitorCovered(monitor.Handle, monitor.Bounds));
        }
        catch (Exception ex) { Log.Error("Hintergrund pausieren", ex); }
    }

    // ------------------------------------------------------------------ Songtext-Timing

    public double CurrentLyricsOffset =>
        _settings.LyricsOffsets.TryGetValue(MediaService.Instance.TrackKey, out var o) ? o : 0;

    /// <summary>Verschiebt die Songtexte des laufenden Songs (positiv = später) und merkt sich das.</summary>
    public void AdjustLyricsOffset(double delta)
    {
        if (!MediaService.Instance.HasTrack) return;
        var key = MediaService.Instance.TrackKey;
        double value = delta == 0 ? 0 : Math.Round(CurrentLyricsOffset + delta, 1);
        if (Math.Abs(value) < 0.05) _settings.LyricsOffsets.Remove(key);
        else _settings.LyricsOffsets[key] = value;
        _settings.Save();
        _wallpaper?.RefreshLyricsTiming();
    }

    // ------------------------------------------------------------------ Widgets

    public void ApplyWidgets()
    {
        if (_stopped) return;
        int index = 0;
        foreach (var (id, _) in Widgets)
        {
            bool want = IsWidgetVisible(id);
            if (want && !_open.ContainsKey(id)) Open(id, index);
            else if (!want && _open.TryGetValue(id, out var w))
            {
                _open.Remove(id);
                w.Close();
            }
            index++;
        }
    }

    private void Open(string id, int index)
    {
        FrameworkElement content = id switch
        {
            "clock" => new DeskClock { Design = _settings.DeskClockDesign },
            "nowplaying" => new DeskNowPlaying(),
            "monitor" => new DeskMonitor(),
            _ => new DeskTodo(_settings),
        };
        var window = new DeskWidgetWindow(id, content, _settings, DefaultPosition(id, index), _iconHost, _theme,
            backdropSource: () => _engineMode ? null : _wallpaper?.Content as FrameworkElement,
            engine: _engine,
            hide: wid => SetWidgetVisible(wid, false),
            reset: ResetPositions);
        if (_snapshot)
        {
            window.Left = -30000 + index * 700;
            window.Top = -30000;
        }
        window.Show();
        _open[id] = window;
    }

    private static Point DefaultPosition(string id, int index)
    {
        var area = SystemParameters.WorkArea; // Hauptbildschirm, in WPF-Einheiten
        return id switch
        {
            "clock" => new Point(area.Left + 40, area.Top + 40),
            "nowplaying" => new Point(area.Right - 560, area.Top + 40),
            "monitor" => new Point(area.Right - 460, area.Top + 300),
            "todo" => new Point(area.Left + 40, area.Top + 300),
            _ => new Point(area.Left + 40 + index * 40, area.Top + 40 + index * 40),
        };
    }

    /// <summary>Widget-Stil wechseln – alle offenen Widgets übernehmen ihn sofort.</summary>
    public void ApplyDeskStyle()
    {
        _theme = DeskThemes.Get(_settings.DeskStyle);
        DeskThemes.UpdateAurora(Palette.FromImage(MediaService.Instance.Cover));
        foreach (var w in _open.Values) w.ApplyTheme(_theme);
    }

    /// <summary>Milchglas der Widgets an den (neuen) Live-Hintergrund anpassen.</summary>
    private void RefreshWidgetGlass()
    {
        foreach (var w in _open.Values) w.UpdateGlass();
    }

    /// <summary>Testmodus: alle Widgets in jedem Stil als Bild speichern.</summary>
    public async Task SnapshotDeskStylesAsync(string basePath)
    {
        var original = _settings.DeskStyle;
        DeskThemes.UpdateAurora(Palette.FromImage(MediaService.Instance.Cover));
        foreach (var (styleId, _) in DeskThemes.All)
        {
            foreach (var w in _open.Values) w.ApplyTheme(DeskThemes.Get(styleId));
            await Task.Delay(300);
            foreach (var (id, w) in _open)
                if (w.Content is FrameworkElement el) Save(el, $"{basePath}-style-{styleId}-{id}.png", 1);
        }
        foreach (var w in _open.Values) w.ApplyTheme(DeskThemes.Get(original));
    }

    private bool _iconsHidden;

    /// <summary>
    /// Desktop-Symbole aus-/einblenden. Nur die Anzeige wird versteckt (nicht die Windows-Einstellung) –
    /// beim Beenden von TaskDock oder nach einem Explorer-Neustart sind sie wieder da.
    /// </summary>
    public void ApplyDesktopIcons()
    {
        if (_snapshot) return;
        var view = FolderView();
        if (view == IntPtr.Zero) return;
        bool ours = _settings.HideDesktopIcons && !_stopped;
        bool windowsHides = WindowsHidesIcons();
        bool visible = Win32.IsWindowVisible(view);
        if ((ours || windowsHides) && visible)
        {
            Win32.ShowWindow(view, Win32.SW_HIDE);
        }
        else if (!ours && !windowsHides && _iconsHidden && !visible)
        {
            // Nur wieder einblenden, was TaskDock selbst ausgeblendet hat – nie gegen die Windows-Einstellung
            Win32.ShowWindow(view, Win32.SW_SHOWNA);
        }
        _iconsHidden = ours;
    }

    /// <summary>Windows-Einstellung "Desktopsymbole anzeigen" (Rechtsklick auf den Desktop → Ansicht) ist aus?</summary>
    private static bool WindowsHidesIcons()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("HideIcons") is int v && v != 0;
        }
        catch { return false; }
    }

    private IntPtr FolderView()
    {
        var host = _iconHost != IntPtr.Zero ? _iconHost : DesktopLayer.Find().IconHost;
        var defView = Win32.FindWindowEx(host, IntPtr.Zero, "SHELLDLL_DefView", null);
        return defView == IntPtr.Zero ? IntPtr.Zero : Win32.FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>Design der Desktop-Uhr wechseln (sofort sichtbar, wird gespeichert).</summary>
    public void SetClockDesign(string id)
    {
        _settings.DeskClockDesign = id;
        _settings.Save();
        foreach (var w in _open.Values)
            if (w.Content is System.Windows.Controls.Panel root)
                foreach (var clock in root.Children.OfType<DeskClock>()) clock.Design = id;
    }

    /// <summary>Testmodus: jedes Uhr-Design im aktuellen Stil als Bild speichern.</summary>
    public async Task SnapshotClockDesignsAsync(string basePath)
    {
        if (!_open.TryGetValue("clock", out var window) || window.Content is not System.Windows.Controls.Panel root) return;
        var clock = root.Children.OfType<DeskClock>().FirstOrDefault();
        if (clock == null) return;
        var original = clock.Design;
        foreach (var (id, _) in DeskClock.Designs)
        {
            clock.Design = id;
            await Task.Delay(400);
            Save(root, $"{basePath}-uhr-{id}.png", 1);
        }
        clock.Design = original;
    }

    /// <summary>Alle Widgets auf eine Größe setzen (einzeln: Rechtsklick oder Strg + Mausrad).</summary>
    public void SetAllWidgetScale(double scale)
    {
        foreach (var (id, _) in Widgets)
        {
            if (!_settings.DeskWidgets.TryGetValue(id, out var p)) _settings.DeskWidgets[id] = p = new DeskPlacement();
            p.Scale = scale;
        }
        foreach (var w in _open.Values) w.ApplyScale();
        _settings.Save();
    }

    public void ResetPositions()
    {
        foreach (var p in _settings.DeskWidgets.Values)
        {
            p.X = null;
            p.Y = null;
        }
        _settings.Save();
        foreach (var w in _open.Values.ToList()) w.Close();
        _open.Clear();
        ApplyWidgets();
    }

    // ------------------------------------------------------------------ Explorer-Neustart & Ende

    public void OnExplorerRestarted()
    {
        if (_stopped || _snapshot) return;
        (_wallpaperHost, _iconHost) = DesktopLayer.Find();
        _engineMode = EngineBackdrop.IsActive(_wallpaperHost);
        if (_wallpaper != null)
        {
            try { _wallpaper.SetPaused(true); _wallpaper.Close(); } catch { } // war Kind des alten Explorers
            _wallpaper = null;
        }
        foreach (var e in _extra.ToList()) CloseExtra(e);
        ApplyWallpaper();
        foreach (var w in _open.Values) w.SetIconHost(_iconHost);
    }

    public void Shutdown()
    {
        if (_stopped) return;
        _stopped = true;
        _watch.Stop();
        foreach (var w in _open.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _open.Clear();
        foreach (var e in _extra.ToList()) CloseExtra(e);
        CloseWallpaper();
        _engine.Stop();
        _audio.Dispose();
        if (_iconsHidden)
        {
            // Desktop-Symbole zurück – außer Windows selbst blendet sie aus
            var view = FolderView();
            if (view != IntPtr.Zero && !WindowsHidesIcons()) Win32.ShowWindow(view, Win32.SW_SHOWNA);
            _iconsHidden = false;
        }
    }

    // ------------------------------------------------------------------ Testmodus

    /// <summary>Testmodus: jede Songtext-Variante einmal zeigen und als Bild speichern.</summary>
    public async Task SnapshotLyricStylesAsync(string basePath)
    {
        if (_wallpaper?.Content is not FrameworkElement wall) return;
        foreach (var (style, id, _) in LyricsRenderer.Styles)
        {
            if (style == LyricStyle.Mix) continue;
            _wallpaper.PreviewLyrics(style, "Hier kommt dein Songtext im neuen Stil");
            await Task.Delay(1400);
            Save(wall, $"{basePath}-lyr-{id}.png", 0.5);
        }
        // Schriftarten im Stil "Schweben"
        foreach (var (fontId, _, family) in LyricsRenderer.Fonts)
        {
            if (family == null) continue;
            _wallpaper.PreviewLyrics(LyricStyle.Float, "Hier kommt dein Songtext", LyricsRenderer.ParseFont(fontId));
            await Task.Delay(900);
            Save(wall, $"{basePath}-font-{fontId}.png", 0.35);
        }
        _wallpaper.SetLyricsStyle(LyricsRenderer.Parse(_settings.LyricsStyle), LyricsRenderer.SizeFactor(_settings.LyricsSize),
            LyricsRenderer.ParseFont(_settings.LyricsFont));
    }

    public void SaveSnapshots(string basePath)
    {
        if (_wallpaper?.Content is FrameworkElement wall)
        {
            Log.Write("DIAG songtext: " + _wallpaper.LyricsDebug);
            Save(wall, basePath + "-wallpaper.png", 0.5);
        }
        foreach (var (id, w) in _open)
            if (w.Content is FrameworkElement el) Save(el, $"{basePath}-{id}.png", 1);
    }

    private static void Save(FrameworkElement el, string path, double scale)
    {
        el.UpdateLayout();
        int w = Math.Max(1, (int)(el.ActualWidth * scale)), h = Math.Max(1, (int)(el.ActualHeight * scale));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14)), null, new Rect(0, 0, w, h));
            var brush = new VisualBrush(el)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, el.ActualWidth, el.ActualHeight), // nur der sichtbare Bereich
                Stretch = Stretch.Fill,
            };
            dc.DrawRectangle(brush, null, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
