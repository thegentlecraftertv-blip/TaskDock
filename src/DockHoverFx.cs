using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using TaskDock.Services;

namespace TaskDock;

/// <summary>
/// Hover-Animationen der App-Symbole im Dock. Alle Werte werden Bild für Bild weich nachgeführt
/// (läuft nur, solange sich etwas bewegt – danach kostet es nichts mehr).
///   lupe      – wie das Mac-Dock: Symbole unter der Maus wachsen, Nachbarn etwas mit, die anderen rücken zur Seite
///   huepfen   – Symbol springt hoch und federt aus
///   leuchten  – Symbol wächst und leuchtet in seiner eigenen Farbe
///   schweben  – Symbol hebt sich mit weichem Schatten ab
///   zoom      – dezentes Vergrößern
///   aus       – keine Animation
/// </summary>
internal sealed class DockHoverFx
{
    public static readonly (string Id, string Name)[] Modes =
    {
        ("lupe", "Lupe (wie macOS)"),
        ("huepfen", "Hüpfen"),
        ("leuchten", "Leuchten"),
        ("schweben", "Schweben"),
        ("zoom", "Dezent"),
        ("aus", "Aus"),
    };

    /// <summary>Platz über dem Dock (geräteunabhängige Pixel), in den Symbole hineinwachsen dürfen.</summary>
    public const double Overflow = 40;

    private const double LupeMax = 1.62, LupeSpread = 1.25, LupeLift = 9;

    private sealed class Fx
    {
        public readonly ScaleTransform Scale = new();
        public readonly TranslateTransform Move = new();
        public double S = 1, X, Y, Glow;           // aktuelle Werte
        public double TS = 1, TX, TY, TGlow;       // Zielwerte
        public double VY;                          // Hüpfen: Geschwindigkeit
        public DropShadowEffect? Effect;
        public Color GlowColor = Colors.White;
        public bool WasHovered;
    }

    private readonly ItemsControl _list;
    private readonly Func<IEnumerable<object>> _items;
    private readonly Dictionary<FrameworkElement, Fx> _fx = new();
    private double? _cursor;
    private bool _running;
    private TimeSpan _lastFrame;

    public string Mode { get; set; } = "lupe";

    public DockHoverFx(ItemsControl list, Func<IEnumerable<object>> items)
    {
        _list = list;
        _items = items;
    }

    /// <summary>Maus bewegt sich über der App-Leiste (x relativ zur Leiste, ungestreckte Lage).</summary>
    public void Move(double x)
    {
        _cursor = x;
        Retarget();
    }

    public void Leave()
    {
        _cursor = null;
        Retarget();
    }

    /// <summary>Testmodus: Maus an Stelle x und sofort den Endzustand zeigen (ohne Animation).</summary>
    public void Simulate(double? x)
    {
        _cursor = x;
        Retarget();
        foreach (var fx in _fx.Values)
        {
            fx.S = fx.TS;
            fx.X = fx.TX;
            fx.Y = Mode == "huepfen" && fx.TS > 1.01 ? -16 : fx.TY; // Hüpfen: höchster Punkt
            fx.Glow = fx.TGlow;
            fx.VY = 0;
        }
        Apply();
    }

    // ------------------------------------------------------------------ Zielwerte

    private List<(FrameworkElement El, Fx Fx, double Left, double Width)> Containers()
    {
        var list = new List<(FrameworkElement, Fx, double, double)>();
        double left = 0;
        foreach (var item in _items())
        {
            if (_list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement el) continue;
            if (!_fx.TryGetValue(el, out var fx))
            {
                fx = new Fx();
                _fx[el] = fx;
                el.RenderTransformOrigin = new Point(0.5, 1);
                el.RenderTransform = new TransformGroup { Children = { fx.Scale, fx.Move } };
                if (item is AppItem app && app.Icon is BitmapSource icon)
                {
                    try { fx.GlowColor = Palette.FromImage(icon).FirstOrDefault(Colors.White); } catch { }
                }
            }
            double w = el.ActualWidth > 0 ? el.ActualWidth : 44;
            list.Add((el, fx, left, w));
            left += w;
        }
        // Verschwundene Symbole vergessen
        foreach (var gone in _fx.Keys.Where(k => !list.Any(c => ReferenceEquals(c.Item1, k))).ToList()) _fx.Remove(gone);
        return list;
    }

    private void Retarget()
    {
        var items = Containers();
        if (items.Count == 0) return;
        int hovered = _cursor is double cx ? items.FindIndex(i => cx >= i.Left && cx < i.Left + i.Width) : -1;

        if (Mode == "lupe")
        {
            // Größe nach Abstand zur Maus (Glockenkurve). Die Symbole (28 px) sind kleiner als ihr Platz (44 px),
            // darum passen auch vergrößerte Nachbarn nebeneinander – nichts muss verschoben werden, und das
            // Symbol unter der Maus ist immer genau das, das angeklickt wird.
            foreach (var (_, fx, left, w) in items)
            {
                double s = 1;
                if (_cursor is double x)
                {
                    double d = x - (left + w / 2), sigma = LupeSpread * w;
                    s = 1 + (LupeMax - 1) * Math.Exp(-d * d / (2 * sigma * sigma));
                }
                fx.TS = s;
                fx.TX = 0;
                fx.TY = -(s - 1) * LupeLift;
                fx.TGlow = 0;
            }
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                var fx = items[i].Fx;
                bool on = i == hovered;
                fx.TX = 0;
                (fx.TS, fx.TY, fx.TGlow) = Mode switch
                {
                    "huepfen" => (on ? 1.12 : 1.0, 0.0, 0.0),
                    "leuchten" => (on ? 1.2 : 1.0, on ? -3.0 : 0.0, on ? 1.0 : 0.0),
                    "schweben" => (on ? 1.14 : 1.0, on ? -12.0 : 0.0, on ? 1.0 : 0.0),
                    "zoom" => (on ? 1.12 : 1.0, 0.0, 0.0),
                    _ => (1.0, 0.0, 0.0),
                };
                if (Mode == "huepfen" && on && !fx.WasHovered) fx.VY = -560; // Absprung
                fx.WasHovered = on;
            }
        }
        Start();
    }

    // ------------------------------------------------------------------ Bild für Bild

    private void Start()
    {
        if (_running) return;
        _running = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.FromMilliseconds(Environment.TickCount64);
        double dt = _lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _lastFrame).TotalSeconds, 0.001, 0.05);
        _lastFrame = now;
        double k = 1 - Math.Exp(-dt * 16);   // weich, unabhängig von der Bildrate
        bool moving = false;

        foreach (var fx in _fx.Values)
        {
            fx.S += (fx.TS - fx.S) * k;
            fx.X += (fx.TX - fx.X) * k;
            fx.Glow += (fx.TGlow - fx.Glow) * k * 0.8;
            if (Mode == "huepfen")
            {
                // Sprung mit Schwerkraft und federnder Landung
                fx.VY += 2900 * dt;
                fx.Y += fx.VY * dt;
                if (fx.Y > 0)
                {
                    fx.Y = 0;
                    fx.VY = Math.Abs(fx.VY) < 90 ? 0 : -fx.VY * 0.38;
                }
                if (fx.VY != 0 || fx.Y < -0.05) moving = true;
            }
            else fx.Y += (fx.TY - fx.Y) * k;

            if (Math.Abs(fx.TS - fx.S) > 0.0005 || Math.Abs(fx.TX - fx.X) > 0.05 || Math.Abs(fx.TGlow - fx.Glow) > 0.005
                || (Mode != "huepfen" && Math.Abs(fx.TY - fx.Y) > 0.05))
                moving = true;
        }
        Apply();

        if (!moving)
        {
            CompositionTarget.Rendering -= OnFrame;
            _running = false;
        }
    }

    private void Apply()
    {
        foreach (var (el, fx) in _fx)
        {
            fx.Scale.ScaleX = fx.Scale.ScaleY = fx.S;
            fx.Move.X = fx.X;
            fx.Move.Y = fx.Y;
            if (fx.Glow > 0.01)
            {
                if (fx.Effect == null)
                {
                    fx.Effect = Mode == "schweben"
                        ? new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 9, Direction = 270 }
                        : new DropShadowEffect { Color = fx.GlowColor, BlurRadius = 26, ShadowDepth = 0 };
                    el.Effect = fx.Effect;
                }
                fx.Effect.Opacity = Mode == "schweben" ? fx.Glow * 0.55 : fx.Glow * 0.95;
            }
            else if (fx.Effect != null)
            {
                el.Effect = null; // Effekt nur solange sichtbar – spart Leistung
                fx.Effect = null;
            }
        }
    }
}
