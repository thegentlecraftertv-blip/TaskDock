using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Desktop;

/// <summary>
/// Musik-reaktiver Live-Hintergrund: Farbflächen in den Cover-Farben, Equalizer und Songtexte.
/// Läuft als Kind-Fenster hinter den Desktop-Icons.
/// </summary>
internal sealed class WallpaperWindow : Window
{
    private const int BlobCount = 4;

    private readonly AudioSpectrum _audio;
    private readonly bool _overlay;
    private IntPtr _iconHost;
    private readonly MediaService _media = MediaService.Instance;
    private readonly Grid _root = new();
    private readonly Canvas _blobLayer = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Canvas _lyricsLayer = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly SpectrumBars _bars = new();
    private readonly LyricsRenderer _lyrics;
    private readonly Ellipse[] _blobs = new Ellipse[BlobCount];
    private readonly GradientStop[] _innerStops = new GradientStop[BlobCount];
    private readonly GradientStop[] _midStops = new GradientStop[BlobCount];
    private readonly SolidColorBrush _baseBrush;
    private readonly DispatcherTimer _frame = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly float[] _bands = new float[56];

    private double _bass;
    private bool _paused = true, _lyricsEnabled = true;
    private Color _accent = Palette.Default[0];
    private List<LyricLine>? _lines;
    private int _lineIndex = -1;
    private string _lyricsKey = "";
    private double _previewUntil;

    /// <param name="overlay">
    /// Nur Songtexte auf durchsichtigem, klickdurchlaessigem Fenster - fuer Wallpaper Engine, das den Hintergrund selbst
    /// zeichnet. Das Fenster haengt dann wie die Widgets direkt ueber den Desktop-Icons.
    /// </param>
    public WallpaperWindow(AudioSpectrum audio, bool overlay = false)
    {
        _audio = audio;
        _overlay = overlay;
        _lyrics = new LyricsRenderer(_lyricsLayer);
        Title = "TaskDock-Wallpaper";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Background = overlay ? Brushes.Transparent : Brushes.Black;
        // Windows 11 24H2: Kindfenster von Progman müssen "layered" sein. Ein normales WPF-Fenster lässt sich
        // nachträglich nicht dazu machen (WPF entfernt das Bit) – darum gleich als layered Fenster anlegen.
        if (overlay || DesktopLayer.Raised) AllowsTransparency = true;
        if (!overlay && DesktopLayer.Raised) _frame.Interval = TimeSpan.FromMilliseconds(50); // Software-Weg, etwas sparsamer

        _baseBrush = new SolidColorBrush(Palette.Dark(Palette.Default[0]));
        if (!overlay) _root.Background = _baseBrush;

        for (int i = 0; i < BlobCount; i++)
        {
            var c = Palette.Default[i % Palette.Default.Length];
            _innerStops[i] = new GradientStop(WithAlpha(c, 0.9), 0);
            _midStops[i] = new GradientStop(WithAlpha(c, 0.28), 0.45);
            var brush = new RadialGradientBrush();
            brush.GradientStops.Add(_innerStops[i]);
            brush.GradientStops.Add(_midStops[i]);
            brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
            _blobs[i] = new Ellipse { Fill = brush, IsHitTestVisible = false };
            _blobLayer.Children.Add(_blobs[i]);
        }
        if (!overlay) _root.Children.Add(_blobLayer);

        // Vignette: dunkle Ränder
        var vignette = new RadialGradientBrush { RadiusX = 0.75, RadiusY = 0.75 };
        vignette.GradientStops.Add(new GradientStop(Colors.Transparent, 0.45));
        vignette.GradientStops.Add(new GradientStop(Color.FromArgb(0xB4, 0, 0, 0), 1));
        vignette.Freeze();
        if (!overlay) _root.Children.Add(new Rectangle { Fill = vignette, IsHitTestVisible = false });

        _bars.VerticalAlignment = VerticalAlignment.Bottom;
        _bars.HorizontalAlignment = HorizontalAlignment.Center;
        _bars.Height = 230;
        _bars.Margin = new Thickness(0, 0, 0, 100); // über dem Dock
        _bars.Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 0, Opacity = 0.75, Color = _accent };
        _root.Children.Add(_bars);
        _root.Children.Add(_lyricsLayer);
        _root.SizeChanged += (_, _) => _bars.Width = Math.Max(200, _root.ActualWidth * 0.62);

        Content = _root;
        _frame.Tick += (_, _) => Frame();
        _media.TrackChanged += OnTrackChanged;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            long ex = Win32.GetExStyle(hwnd) | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            if (overlay) ex |= 0x20; // WS_EX_TRANSPARENT: Mausklicks gehen durch
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
            if (overlay)
            {
                ApplyOwner();
                HwndSource.FromHwnd(hwnd)?.AddHook(OverlayProc);
            }
        };
        Closed += (_, _) =>
        {
            _frame.Stop();
            _media.TrackChanged -= OnTrackChanged;
        };
    }

    /// <summary>Overlay: haengt das Fenster an die Icon-Ebene des Desktops (wie die Widgets).</summary>
    public void AttachToIconHost(IntPtr iconHost)
    {
        _iconHost = iconHost;
        ApplyOwner();
    }

    private void ApplyOwner()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _iconHost == IntPtr.Zero) return;
        Win32.SetWindowLongPtr(hwnd, Win32.GWLP_HWNDPARENT, _iconHost);
        Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>Immer direkt ueber den Desktop-Icons bleiben, nie vor anderen Fenstern.</summary>
    private IntPtr OverlayProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_WINDOWPOSCHANGING && _iconHost != IntPtr.Zero)
        {
            var wp = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32.WINDOWPOS>(lParam);
            var above = Win32.GetWindow(_iconHost, Win32.GW_HWNDPREV);
            if (above == hwnd || above == IntPtr.Zero)
            {
                wp.flags |= Win32.SWP_NOZORDER;
            }
            else
            {
                wp.hwndInsertAfter = above;
                wp.flags &= ~Win32.SWP_NOZORDER;
            }
            System.Runtime.InteropServices.Marshal.StructureToPtr(wp, lParam, false);
        }
        return IntPtr.Zero;
    }

    public bool IsPaused => _paused;

    /// <summary>Liefert die gespeicherte Verschiebung (Sekunden) für den laufenden Song.</summary>
    public Func<double>? LyricsOffset { get; set; }

    /// <summary>Nach einer Timing-Änderung die passende Zeile sofort neu zeigen.</summary>
    public void RefreshLyricsTiming() => _lineIndex = int.MinValue;

    public void Begin()
    {
        _ = _media.StartAsync();
        OnTrackChanged();
        SetPaused(false);
    }

    public void SetPaused(bool paused)
    {
        if (paused == _paused) return;
        _paused = paused;
        if (paused)
        {
            _frame.Stop();
            _audio.Stop();
            // ein letztes Standbild zeichnen – sonst bleibt ein Hintergrund, der sofort pausiert, leer
            Dispatcher.BeginInvoke(() => { if (_paused) Frame(); }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            _audio.Start();
            _frame.Start();
        }
    }

    /// <summary>Equalizer-Balken zeigen oder für einen ruhigeren Hintergrund ausblenden.</summary>
    public void SetEqualizerVisible(bool visible) => _bars.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    public void SetLyricsEnabled(bool enabled)
    {
        if (enabled == _lyricsEnabled) return;
        _lyricsEnabled = enabled;
        if (!enabled)
        {
            _lyrics.Clear();
            _lineIndex = -1;
        }
        else
        {
            _lyricsKey = ""; // Songtext für den laufenden Song neu laden
            OnTrackChanged();
        }
    }

    /// <summary>Stil und Größe der Songtexte; die aktuelle Zeile wird sofort im neuen Stil gezeigt.</summary>
    public void SetLyricsStyle(LyricStyle style, double size, FontFamily? font = null)
    {
        bool changed = style != _lyrics.Style || Math.Abs(size - _lyrics.Size) > 0.01 || !Equals(font?.Source, _lyrics.Font?.Source);
        _lyrics.Style = style;
        _lyrics.Size = size;
        _lyrics.Font = font;
        if (changed && _lines != null && _lineIndex >= 0 && _lineIndex < _lines.Count)
            _lyrics.Show(_lines[_lineIndex].Text, LineDuration(_lineIndex), _clock.Elapsed.TotalSeconds);
    }

    /// <summary>Testmodus: zeigt die aktuelle (oder eine Beispiel-)Zeile im gewünschten Stil.</summary>
    public void PreviewLyrics(LyricStyle style, string fallback, FontFamily? font = null)
    {
        _lyrics.Style = style;
        _lyrics.Font = font;
        _previewUntil = _clock.Elapsed.TotalSeconds + 3;
        var text = _lines != null && _lineIndex >= 0 && _lineIndex < _lines.Count && !string.IsNullOrWhiteSpace(_lines[_lineIndex].Text)
            ? _lines[_lineIndex].Text
            : fallback;
        _lyrics.Show(text, TimeSpan.FromSeconds(1.2), _clock.Elapsed.TotalSeconds);
    }

    // ------------------------------------------------------------------ Bild für Bild

    private void Frame()
    {
        double w = _root.ActualWidth, h = _root.ActualHeight;
        if (w < 10 || h < 10) return;
        double t = _clock.Elapsed.TotalSeconds;

        _audio.GetBands(_bands);
        double bass = 0;
        for (int i = 0; i < 6; i++) bass += _bands[i];
        bass /= 6;
        _bass = bass > _bass ? bass * 0.7 + _bass * 0.3 : _bass * 0.9;

        double big = Math.Max(w, h);
        for (int i = 0; i < BlobCount && !_overlay; i++)
        {
            double speed = 0.045 + i * 0.013, phase = i * 1.9;
            double cx = w * (0.5 + 0.38 * Math.Sin(t * speed + phase));
            double cy = h * (0.5 + 0.34 * Math.Cos(t * speed * 1.3 + phase * 0.7));
            double size = big * (0.56 + 0.1 * Math.Sin(t * 0.05 + phase)) * (1 + 0.12 * _bass);
            var e = _blobs[i];
            e.Width = e.Height = size;
            Canvas.SetLeft(e, cx - size / 2);
            Canvas.SetTop(e, cy - size / 2);
        }

        if (_bars.Visibility == Visibility.Visible) _bars.Update(_bands);
        UpdateLyrics(t);
        _lyrics.Update(_bass, t);
    }

    // ------------------------------------------------------------------ Farben

    private void OnTrackChanged()
    {
        var palette = Palette.FromImage(_media.Cover);
        _accent = palette[0];
        var fade = TimeSpan.FromSeconds(1.8);
        _baseBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Palette.Dark(palette[0], 0.09), fade));
        for (int i = 0; i < BlobCount; i++)
        {
            var c = palette[i % palette.Length];
            _innerStops[i].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c, 0.9), fade));
            _midStops[i].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(WithAlpha(c, 0.28), fade));
        }
        _bars.SetColors(palette[1 % palette.Length], palette[0]);
        if (_bars.Effect is DropShadowEffect glow) glow.Color = _accent;
        _lyrics.SetColors(palette[0], palette[1 % palette.Length]);

        // Songtext bei neuem Song neu laden – und noch einmal, wenn Spotify die richtige Länge erst später schickt
        // (die Länge entscheidet, welche Fassung des Songtexts passt). Nachgeliefertes Cover allein lädt nichts neu.
        var song = _media.Title + "|" + _media.Artist;
        var key = song + "|" + Math.Round(_media.Duration.TotalSeconds / 3);
        if (key == _lyricsKey) return;
        bool sameSong = _lyricsKey.StartsWith(song + "|", StringComparison.Ordinal);
        _lyricsKey = key;
        if (!sameSong)
        {
            _lines = null;
            _lineIndex = -1;
            _lyrics.FadeOut();
        }
        if (_media.HasTrack && _lyricsEnabled) _ = LoadLyricsAsync(key);
    }

    private async Task LoadLyricsAsync(string key)
    {
        await Task.Delay(250);
        if (key != _lyricsKey) return;
        var lines = await LyricsService.GetAsync(_media.Title, _media.Artist, _media.Album, _media.Duration);
        if (key != _lyricsKey) return;
        _lines = lines;
        _lineIndex = -1;
        Log.Write(lines == null ? "Keine Songtexte gefunden" : $"Songtext geladen ({lines.Count} Zeilen, Länge {_media.Duration.TotalSeconds:0} s)");
    }

    // ------------------------------------------------------------------ Songtexte

    internal string LyricsDebug => _lines == null ? "keine" : $"{_lines.Count} Zeilen, aktuell #{_lineIndex}: {_lyrics.CurrentText}";

    private void UpdateLyrics(double now)
    {
        if (!_lyricsEnabled || _lines == null || !_media.HasTrack) return;
        var pos = _media.Position + TimeSpan.FromMilliseconds(250) - TimeSpan.FromSeconds(LyricsOffset?.Invoke() ?? 0);
        int idx = -1;
        for (int i = 0; i < _lines.Count && _lines[i].Time <= pos; i++) idx = i;
        if (idx == _lineIndex) return;
        _lineIndex = idx;
        if (now < _previewUntil) return; // Testvorschau nicht überschreiben
        if (idx < 0) _lyrics.FadeOut();
        else _lyrics.Show(_lines[idx].Text, LineDuration(idx), now);
    }

    /// <summary>Zeit bis zur nächsten Zeile – danach richtet sich z. B. das Tempo von "Wort für Wort".</summary>
    private TimeSpan LineDuration(int idx)
    {
        if (_lines == null || idx < 0 || idx + 1 >= _lines.Count) return TimeSpan.FromSeconds(4);
        return _lines[idx + 1].Time - _lines[idx].Time;
    }

    internal static Color WithAlpha(Color c, double a) => Color.FromArgb((byte)(a * 255), c.R, c.G, c.B);
}

/// <summary>Equalizer-Balken, spiegelbildlich: Bass in der Mitte, Höhen außen.</summary>
internal sealed class SpectrumBars : FrameworkElement
{
    private readonly float[] _values = new float[56];
    private Color _bottom = Palette.Default[1], _top = Palette.Default[0];
    private Brush _brush = Brushes.White;

    public SpectrumBars()
    {
        IsHitTestVisible = false;
        SizeChanged += (_, _) => RebuildBrush();
    }

    public void SetColors(Color bottom, Color top)
    {
        _bottom = bottom;
        _top = top;
        RebuildBrush();
    }

    private void RebuildBrush()
    {
        double h = Math.Max(1, ActualHeight);
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, h),
            EndPoint = new Point(0, 0),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xE6, _bottom.R, _bottom.G, _bottom.B), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xF2, _top.R, _top.G, _top.B), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 1));
        brush.Freeze();
        _brush = brush;
        InvalidateVisual();
    }

    public void Update(float[] bands)
    {
        int n = Math.Min(bands.Length, _values.Length);
        for (int i = 0; i < n; i++)
        {
            float v = bands[i];
            _values[i] = v > _values[i] ? v * 0.65f + _values[i] * 0.35f : Math.Max(v, _values[i] - 0.03f);
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        int n = _values.Length;
        double slot = w / (n * 2), barW = slot * 0.6, radius = barW / 2;
        for (int i = 0; i < n; i++)
        {
            double bh = Math.Max(barW, _values[i] * h);
            double xr = w / 2 + i * slot + (slot - barW) / 2;
            double xl = w / 2 - (i + 1) * slot + (slot - barW) / 2;
            dc.DrawRoundedRectangle(_brush, null, new Rect(xr, h - bh, barW, bh), radius, radius);
            dc.DrawRoundedRectangle(_brush, null, new Rect(xl, h - bh, barW, bh), radius, radius);
        }
    }
}
