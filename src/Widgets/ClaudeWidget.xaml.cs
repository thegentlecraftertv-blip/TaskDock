using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Widgets;

/// <summary>Zeigt, was Claude Code gerade tut (liest nur den lokalen Sitzungsverlauf).</summary>
public partial class ClaudeWidget : UserControl
{
    private static readonly Brush Working = Frozen(0xD9, 0x77, 0x57);
    private static readonly Brush Waiting = Frozen(0x60, 0xCD, 0xFF);
    private static readonly Brush Done = Frozen(0x3D, 0xDC, 0x84);
    private static readonly Brush Idle = Frozen(0x8A, 0x8D, 0x96);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _tipText = new();
    private List<FileInfo> _sessions = new();
    private ClaudeStatus? _status;
    private string? _file;
    private long _fileLength;
    private DateTime _fileTime;
    private int _ticks;
    private bool _pulsing, _iconTried;
    private string? _claudeAumid;
    private Settings? _settings;

    public ClaudeWidget()
    {
        InitializeComponent();
        Root.ToolTip = new ToolTip { Content = _tipText, Placement = PlacementMode.Top };
        _timer.Tick += (_, _) => Tick();
    }

    public void Init(Settings settings)
    {
        _settings = settings;
        Tick();
        _timer.Start();
    }

    private double _iconScale = 1;

    /// <summary>Dock-Größe: Icon in passender Auflösung neu laden.</summary>
    public double IconScale
    {
        get => _iconScale;
        set
        {
            if (Math.Abs(value - _iconScale) < 0.01) return;
            _iconScale = value;
            _iconTried = false;
        }
    }

    internal string DebugText => $"{HeadText.Text} | {ActivityText.Text} | {_tipText.Text.Replace("\n", " | ")}";

    private void Tick()
    {
        try
        {
            if (_ticks % 5 == 0) _usage = ClaudeUsage.Read();
            if (_ticks++ % 5 == 0 || _file == null) _sessions = ClaudeActivity.FindRecentSessions();
            var newest = _sessions.FirstOrDefault();
            newest?.Refresh();
            if (newest == null || !newest.Exists || DateTime.Now - newest.LastWriteTime > ClaudeActivity.ActiveWindow)
            {
                _status = null;
                _file = null;
                Render();
                return;
            }
            if (newest.FullName != _file || newest.Length != _fileLength || newest.LastWriteTime != _fileTime)
            {
                _file = newest.FullName;
                _fileLength = newest.Length;
                _fileTime = newest.LastWriteTime;
                _status = ClaudeActivity.Parse(_file);
                if (_status != null)
                    _status.OtherActiveSessions = _sessions.Count(f => f.FullName != _file && DateTime.Now - f.LastWriteTime < TimeSpan.FromMinutes(5));
            }
            Render();
        }
        catch (Exception ex) { Log.Error("Claude-Widget", ex); }
    }

    private (UsageWindow? FiveHour, UsageWindow? Week, DateTimeOffset At)? _usage;

    /// <summary>Limits nur zeigen, wenn mindestens ein Fenster bekannt ist.</summary>
    private bool HasUsage => _usage is { } u && (u.FiveHour != null || u.Week != null);

    private void RenderLimits(List<string> tip)
    {
        Limits.Visibility = HasUsage ? Visibility.Visible : Visibility.Collapsed;
        if (_usage is not { } u || !HasUsage) return;
        SetLimit(FiveLabel, FiveBar, FiveFill, FiveText, u.FiveHour);
        SetLimit(WeekLabel, WeekBar, WeekFill, WeekText, u.Week);
        tip.Add("");
        if (u.FiveHour is { } f) tip.Add($"Limit 5 Stunden: {f.UsedPercent:0} % genutzt · zurückgesetzt {When(f.ResetsAt)}");
        if (u.Week is { } w) tip.Add($"Limit Woche: {w.UsedPercent:0} % genutzt · zurückgesetzt {When(w.ResetsAt)}");
        tip.Add($"Stand: {u.At.ToLocalTime():t} (kommt von Claude Code, nach jeder Antwort)");
    }

    private static void SetLimit(TextBlock label, Border bar, Border fill, TextBlock text, UsageWindow? w)
    {
        var vis = w == null ? Visibility.Collapsed : Visibility.Visible;
        label.Visibility = bar.Visibility = text.Visibility = vis;
        if (w == null) return;
        double v = Math.Clamp(w.UsedPercent / 100, 0, 1);
        fill.BeginAnimation(WidthProperty, new DoubleAnimation(Math.Max(3, v * bar.Width), TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        fill.Background = v > 0.9 ? Frozen(0xFF, 0x5F, 0x57) : v > 0.7 ? Frozen(0xFF, 0xB9, 0x00) : Working;
        text.Text = $"{w.UsedPercent:0}%";
    }

    private static string When(DateTimeOffset t)
    {
        var local = t.ToLocalTime();
        var left = t - DateTimeOffset.Now;
        string rest = left.TotalHours >= 1 ? $"in {(int)left.TotalHours} h {left.Minutes} min" : $"in {Math.Max(1, (int)left.TotalMinutes)} min";
        return local.Date == DateTime.Today ? $"um {local:t} ({rest})" : $"{local:ddd HH:mm} ({rest})";
    }

    private void Render()
    {
        var s = _status;
        if (s == null || s.State == ClaudeState.None)
        {
            if (HasUsage)
            {
                // Keine laufende Sitzung: nur die Limits zeigen
                Root.Visibility = Visibility.Visible;
                EnsureIcon();
                SetPulse(false);
                Dot.Fill = Idle;
                HeadText.Text = "Claude-Limits";
                var next = new[] { _usage!.Value.FiveHour, _usage.Value.Week }.Where(x => x != null).OrderBy(x => x!.ResetsAt).First()!;
                ActivityText.Text = "Nächster Reset " + When(next.ResetsAt);
                var limitTip = new List<string> { "Claude Code – keine aktive Sitzung" };
                RenderLimits(limitTip);
                limitTip.Add("Klicken: Claude öffnen");
                _tipText.Text = string.Join("\n", limitTip);
                return;
            }
            Root.Visibility = Visibility.Collapsed;
            SetPulse(false);
            return;
        }
        Root.Visibility = Visibility.Visible;
        EnsureIcon();

        var now = DateTimeOffset.Now;
        var sinceLast = now - s.LastEvent;
        string head;
        Brush dot;
        bool pulse = false;
        string activity = s.Activity;

        switch (s.State)
        {
            case ClaudeState.Working when sinceLast > TimeSpan.FromMinutes(15):
                head = "Claude · keine Aktivität";
                dot = Idle;
                break;
            case ClaudeState.Working:
                head = "Claude arbeitet" + (s.TurnStart is { } t && now > t ? " · " + Format(now - t) : "");
                if (sinceLast > TimeSpan.FromSeconds(15)) activity += " · " + Format(sinceLast);
                dot = Working;
                pulse = true;
                break;
            case ClaudeState.Waiting:
                head = "Claude wartet auf dich";
                dot = Waiting;
                pulse = true;
                break;
            case ClaudeState.Done:
                head = "Claude ist fertig";
                dot = Done;
                if (activity.StartsWith("Wartet", StringComparison.Ordinal) && s.Title != null) activity = s.Title;
                break;
            default:
                head = "Claude gestoppt";
                dot = Idle;
                break;
        }

        HeadText.Text = head;
        ActivityText.Text = activity;
        Dot.Fill = dot;
        SetPulse(pulse);

        var tip = new List<string>();
        tip.Add(s.Title != null ? $"Sitzung: {s.Title}" : "Claude Code");
        if (!string.IsNullOrEmpty(s.Project)) tip.Add($"Ordner: {s.Project}");
        if (s.PlanStep != null) tip.Add(s.PlanStep);
        tip.Add($"Zuletzt: {s.Activity} ({s.LastEvent.ToLocalTime():t})");
        if (s.OtherActiveSessions > 0)
            tip.Add(s.OtherActiveSessions == 1 ? "+1 weitere aktive Sitzung" : $"+{s.OtherActiveSessions} weitere aktive Sitzungen");
        RenderLimits(tip);
        tip.Add("Klicken: Claude öffnen");
        _tipText.Text = string.Join("\n", tip);
    }

    private void SetPulse(bool on)
    {
        if (on == _pulsing) return;
        _pulsing = on;
        if (on)
        {
            var anim = new DoubleAnimation(1, 0.3, TimeSpan.FromMilliseconds(850))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Timeline.SetDesiredFrameRate(anim, 12); // sparsam: das Dock ist ein transparentes Fenster
            Dot.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            Dot.BeginAnimation(OpacityProperty, null);
            Dot.Opacity = 1;
        }
    }

    /// <summary>Icon der installierten Claude-App, sonst ein oranges Ersatz-Symbol.</summary>
    private void EnsureIcon()
    {
        if (_iconTried) return;
        _iconTried = true;
        _claudeAumid = _settings?.Pins.FirstOrDefault(p => p.Aumid?.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase) == true)?.Aumid
                       ?? WindowEnumerator.GetTaskbarWindows().FirstOrDefault(IsClaudeWindow)?.Aumid;
        if (_claudeAumid == null) return;
        int px = (int)Math.Round(28 * VisualTreeHelper.GetDpi(this).DpiScaleX * _iconScale);
        var icon = ShellInterop.GetShellIcon(@"shell:AppsFolder\" + _claudeAumid, px);
        if (icon != null)
        {
            IconImage.Source = icon;
            IconFallback.Visibility = Visibility.Collapsed;
        }
    }

    private static bool IsClaudeWindow(WindowInfo w) =>
        w.ExePath != null && Path.GetFileName(w.ExePath).Equals("claude.exe", StringComparison.OrdinalIgnoreCase);

    private void OnClick(object sender, RoutedEventArgs e)
    {
        var window = WindowEnumerator.GetTaskbarWindows().FirstOrDefault(IsClaudeWindow);
        if (window != null) AppLauncher.Activate(window.Hwnd);
        else if (_claudeAumid != null) AppLauncher.Launch(null, null, _claudeAumid);
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
