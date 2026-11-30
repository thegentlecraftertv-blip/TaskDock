using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskDock.Services;

namespace TaskDock.Widgets;

/// <summary>Fokus-Timer (Pomodoro): Fokus- und Pausenphasen mit Ring im Dock, Ton und Hinweis am Phasenende.</summary>
public partial class FocusWidget : UserControl
{
    private enum Phase { Focus, Break }

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private Settings? _settings;
    private Phase _phase = Phase.Focus;
    private bool _running;
    private TimeSpan _remaining;
    private DateTime _endsAt;
    private int _sessionsToday;
    private DateTime _sessionDay = DateTime.Today;
    private DateTime _closedAt;

    public FocusWidget()
    {
        InitializeComponent();
        _tick.Tick += (_, _) => Tick();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.IsOpen = false; };
        Flyout.Closed += (_, _) => _closedAt = DateTime.Now;
    }

    public void Init(Settings settings)
    {
        _settings = settings;
        _remaining = PhaseLength(Phase.Focus);
        Render();
    }

    /// <summary>Neue Minuten aus den Einstellungen übernehmen (läuft gerade nichts, sofort anzeigen).</summary>
    public void ApplySettings()
    {
        if (_running) return;
        _remaining = PhaseLength(_phase);
        Render();
    }

    private TimeSpan PhaseLength(Phase p) => TimeSpan.FromMinutes(p == Phase.Focus
        ? Math.Clamp(_settings?.FocusMinutes ?? 25, 1, 180)
        : Math.Clamp(_settings?.BreakMinutes ?? 5, 1, 60));

    internal string DebugText => $"{PhaseText.Text} {BigTime.Text} läuft={_running}";

    internal FrameworkElement? PrepareSnapshot()
    {
        Render();
        return Flyout.Child as FrameworkElement;
    }

    // ------------------------------------------------------------------ Bedienung

    private void Root_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.Now - _closedAt).TotalMilliseconds < 250) return;
        Flyout.IsOpen = !Flyout.IsOpen;
    }

    private void StartPause_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _remaining = _endsAt - DateTime.Now;
            _running = false;
            _tick.Stop();
        }
        else
        {
            if (_remaining <= TimeSpan.Zero) _remaining = PhaseLength(_phase);
            _endsAt = DateTime.Now + _remaining;
            _running = true;
            _tick.Start();
        }
        Render();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _running = false;
        _tick.Stop();
        _phase = Phase.Focus;
        _remaining = PhaseLength(Phase.Focus);
        Render();
    }

    private void Skip_Click(object sender, RoutedEventArgs e) => NextPhase(announce: false);

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null || (sender as FrameworkElement)?.Tag is not string tag) return;
        var parts = tag.Split(',');
        _settings.FocusMinutes = int.Parse(parts[0]);
        _settings.BreakMinutes = int.Parse(parts[1]);
        _settings.Save();
        if (!_running)
        {
            _remaining = PhaseLength(_phase);
            Render();
        }
    }

    // ------------------------------------------------------------------ Ablauf

    private void Tick()
    {
        if (!_running) return;
        _remaining = _endsAt - DateTime.Now;
        if (_remaining <= TimeSpan.Zero) NextPhase(announce: true);
        else Render();
    }

    private void NextPhase(bool announce)
    {
        if (_phase == Phase.Focus)
        {
            if (_sessionDay != DateTime.Today) { _sessionDay = DateTime.Today; _sessionsToday = 0; }
            if (announce) _sessionsToday++;
            _phase = Phase.Break;
        }
        else
        {
            _phase = Phase.Focus;
        }
        _remaining = PhaseLength(_phase);
        if (_running) _endsAt = DateTime.Now + _remaining;
        Render();

        if (announce)
        {
            PlaySound();
            // Mit Dynamic Island dort melden, sonst als Hinweis über dem Widget
            if (Island.Show(_phase == Phase.Break ? "" : "", _phase == Phase.Break ? "Pause! ☕" : "Weiter geht's! 🎯",
                    _phase == Phase.Break ? $"Fokus geschafft – {(int)_remaining.TotalMinutes} Minuten Pause"
                                          : $"Pause vorbei – {(int)_remaining.TotalMinutes} Minuten Fokus",
                    key: "focus", seconds: 4))
                return;
            ToastTitle.Text = _phase == Phase.Break ? "Pause! ☕" : "Weiter geht's! 🎯";
            ToastText.Text = _phase == Phase.Break
                ? $"Fokus geschafft – jetzt {(int)_remaining.TotalMinutes} Minuten Pause."
                : $"Pause vorbei – {(int)_remaining.TotalMinutes} Minuten Fokus.";
            Toast.IsOpen = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
    }

    private static void PlaySound()
    {
        try
        {
            var wav = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Media\Windows Notify Calendar.wav");
            if (File.Exists(wav)) new SoundPlayer(wav).Play();
            else SystemSounds.Asterisk.Play();
        }
        catch { }
    }

    // ------------------------------------------------------------------ Anzeige

    private void Render()
    {
        var total = PhaseLength(_phase);
        var left = _remaining < TimeSpan.Zero ? TimeSpan.Zero : _remaining;
        double fraction = total.TotalSeconds > 0 ? 1 - left.TotalSeconds / total.TotalSeconds : 0;
        bool active = _running || left < total; // läuft oder pausiert mitten in einer Phase
        string time = $"{(int)left.TotalMinutes:00}:{left.Seconds:00}";

        BigTime.Text = time;
        PhaseText.Text = !active ? "Bereit" : _phase == Phase.Focus ? (_running ? "Fokus" : "Fokus · pausiert") : (_running ? "Pause" : "Pause · pausiert");
        StartGlyph.Text = _running ? "" : "";
        SmallTime.Text = time;
        SmallTime.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        BigArc.Data = Arc(170, 9, active ? fraction : 0);
        SmallArc.Data = Arc(24, 3, active ? fraction : 0);
        var accent = _phase == Phase.Break ? "#FF3DDC84" : null;
        if (accent != null)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(accent)!;
            BigArc.Stroke = brush;
            SmallArc.Stroke = brush;
        }
        else
        {
            BigArc.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
            SmallArc.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
        }
        SessionText.Text = _sessionsToday > 0 ? $"🍅 × {_sessionsToday} heute" : "";
        Root.ToolTip = active
            ? $"{(_phase == Phase.Focus ? "Fokus" : "Pause")}: noch {time}{(_running ? "" : " (pausiert)")}"
            : "Fokus-Timer – Klick zum Starten";
    }

    /// <summary>Kreisbogen für den Fortschrittsring (0 … 1, im Uhrzeigersinn ab 12 Uhr).</summary>
    private static Geometry Arc(double size, double thickness, double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 0.9999);
        if (fraction <= 0.0001) return Geometry.Empty;
        double r = (size - thickness) / 2;
        var c = new Point(size / 2, size / 2);
        double angle = fraction * 2 * Math.PI;
        var start = new Point(c.X, c.Y - r);
        var end = new Point(c.X + r * Math.Sin(angle), c.Y - r * Math.Cos(angle));
        var figure = new PathFigure { StartPoint = start, IsFilled = false };
        figure.Segments.Add(new ArcSegment(end, new Size(r, r), 0, angle > Math.PI, SweepDirection.Clockwise, true));
        var g = new PathGeometry(new[] { figure });
        g.Freeze();
        return g;
    }
}
