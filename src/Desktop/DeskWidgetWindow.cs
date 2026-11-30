using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Desktop;

/// <summary>
/// Rahmen für ein Desktop-Widget: liegt direkt über den Desktop-Icons (unter allen anderen Fenstern),
/// stiehlt keinen Fokus und lässt sich mit der Maus frei verschieben. Die Position wird gespeichert.
/// </summary>
internal sealed class DeskWidgetWindow : Window
{
    private readonly string _id;
    private readonly Settings _settings;
    private readonly Action<string> _hide;
    private readonly Action _reset;
    private readonly Func<FrameworkElement?> _backdropSource;
    private readonly EngineBackdrop? _engine;
    private readonly FrameworkElement _content;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    // Milchglas: weichgezeichnete Live-Kopie des Hintergrunds hinter der Karte
    private readonly Canvas _backdrop = new() { IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Rectangle _backdropImage = new();
    private BitmapCacheBrush? _backdropBrush;

    private IntPtr _hwnd, _iconHost;
    private bool _dragging;
    private Win32.POINT _dragStart;
    private double _startLeft, _startTop;
    private Size _lastCardSize = Size.Empty;

    public string Id => _id;

    /// <summary>Alle offenen Widgets – zum Einrasten aneinander.</summary>
    private static readonly List<DeskWidgetWindow> OpenWidgets = new();

    public static readonly (double Scale, string Name)[] Sizes =
    {
        (0.75, "Klein"), (0.9, "Etwas kleiner"), (1.0, "Normal"), (1.15, "Etwas größer"), (1.3, "Groß"), (1.55, "Riesig"),
    };

    private DeskPlacement Placement
    {
        get
        {
            if (!_settings.DeskWidgets.TryGetValue(_id, out var p)) _settings.DeskWidgets[_id] = p = new DeskPlacement();
            return p;
        }
    }

    /// <summary>Größe anwenden (gespeicherter Faktor, 0,6 – 1,8).</summary>
    public void ApplyScale()
    {
        double s = Math.Clamp(Placement.Scale <= 0 ? 1 : Placement.Scale, 0.6, 1.8);
        _content.LayoutTransform = Math.Abs(s - 1) < 0.01 ? Transform.Identity : new ScaleTransform(s, s);
        Dispatcher.BeginInvoke(UpdateGlass, DispatcherPriority.Loaded);
    }

    public void SetScale(double scale)
    {
        Placement.Scale = Math.Round(Math.Clamp(scale, 0.6, 1.8), 2);
        ApplyScale();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>Lage der sichtbaren Karte auf dem Bildschirm (geräteunabhängige Pixel).</summary>
    private Rect CardRect(double left, double top)
    {
        var card = Card;
        if (card == null || card.ActualWidth <= 0) return new Rect(left, top, ActualWidth, ActualHeight);
        var r = card.TransformToAncestor(this).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
        return new Rect(left + r.X, top + r.Y, r.Width, r.Height);
    }

    /// <summary>Zeichnet dieses Widget gerade Milchglas (Stil mit Glas und sichtbare Karte)?</summary>
    public bool WantsGlass =>
        IsVisible && TryFindResource(_content is DeskClock ? "DeskClockBlur" : "DeskBlur") is true;

    public DeskWidgetWindow(string id, FrameworkElement content, Settings settings, Point defaultPosition, IntPtr iconHost,
                            ResourceDictionary theme, Func<FrameworkElement?> backdropSource, EngineBackdrop? engine, Action<string> hide, Action reset)
    {
        _id = id;
        _settings = settings;
        _hide = hide;
        _reset = reset;
        _iconHost = iconHost;
        _backdropSource = backdropSource;
        _engine = engine;
        _content = content;
        ApplyTheme(theme);

        Title = "TaskDock-Desktop-" + id;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(FontFamilyProperty, "DeskFont");   // kommen aus dem gewählten Widget-Stil
        SetResourceReference(ForegroundProperty, "DeskText");
        UseLayoutRounding = true;

        _backdrop.Children.Add(_backdropImage);
        RenderOptions.SetBitmapScalingMode(_backdropImage, BitmapScalingMode.Linear);
        var root = new Grid();
        root.Children.Add(_backdrop);
        root.Children.Add(content);
        Content = root;

        var p = settings.DeskWidgets.TryGetValue(id, out var placement) && placement.X is double x && placement.Y is double y
            ? new Point(x, y)
            : defaultPosition;
        Left = p.X;
        Top = p.Y;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = Win32.GetExStyle(_hwnd) | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
            ApplyOwner();
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };

        // Milchglas mitführen: beim Verschieben, bei Größenänderungen und Stilwechseln
        LocationChanged += (_, _) => UpdateGlass();
        SizeChanged += (_, _) => UpdateGlass();
        ContentRendered += (_, _) => UpdateGlass();
        LayoutUpdated += (_, _) =>
        {
            var card = Card;
            var size = card == null ? Size.Empty : new Size(card.ActualWidth, card.ActualHeight);
            if (size != _lastCardSize)
            {
                _lastCardSize = size;
                UpdateGlass();
            }
        };

        MouseLeftButtonDown += OnDragStart;
        MouseMove += OnDragMove;
        MouseLeftButtonUp += OnDragEnd;
        MouseRightButtonUp += OnRightClick;
        PreviewMouseWheel += (_, e) =>
        {
            // Strg + Mausrad: Widget größer/kleiner
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            SetScale((Placement.Scale <= 0 ? 1 : Placement.Scale) + (e.Delta > 0 ? 0.05 : -0.05));
            e.Handled = true;
        };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SavePosition(); };
        OpenWidgets.Add(this);
        Closed += (_, _) => OpenWidgets.Remove(this);
        ApplyScale();
    }

    /// <summary>Die Karte des Widgets (oberstes Element des Widget-Inhalts).</summary>
    private Border? Card => (_content as UserControl)?.Content as Border;

    /// <summary>Setzt den Widget-Stil (alle Farben, Schriften und Formen wechseln sofort).</summary>
    public void ApplyTheme(ResourceDictionary theme)
    {
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(theme);
        Dispatcher.BeginInvoke(UpdateGlass, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Milchglas: Hinter der Karte liegt eine stark verkleinerte (dadurch weiche) Live-Kopie genau des
    /// Hintergrund-Ausschnitts, der hinter dem Widget liegt. Funktioniert mit dem Live-Hintergrund von TaskDock.
    /// </summary>
    public void UpdateGlass()
    {
        var card = Card;
        bool wanted = TryFindResource(_content is DeskClock ? "DeskClockBlur" : "DeskBlur") is true;
        var source = _backdropSource();
        var engine = source == null && _engine is { HasImage: true } ? _engine : null;
        if (!wanted || card == null || card.Visibility != Visibility.Visible
            || card.ActualWidth < 4 || !IsVisible
            || source == null && engine == null
            || source != null && PresentationSource.FromVisual(source) == null)
        {
            _backdrop.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Point wallScreen;
            if (source != null)
            {
                if (_backdropBrush == null || !ReferenceEquals(_backdropBrush.Target, source))
                {
                    _backdropBrush = new BitmapCacheBrush(source) { BitmapCache = new BitmapCache(0.06) };
                    _backdropImage.Fill = _backdropBrush;
                    RenderOptions.SetBitmapScalingMode(_backdropImage, BitmapScalingMode.Linear);
                }
                wallScreen = source.PointToScreen(new Point(0, 0));
                _backdropImage.Width = source.ActualWidth;
                _backdropImage.Height = source.ActualHeight;
            }
            else
            {
                // Wallpaper Engine: kleines Abbild seines Hintergrunds, glatt hochgezogen = weich
                if (!ReferenceEquals(_backdropImage.Fill, engine!.Brush))
                {
                    _backdropBrush = null;
                    _backdropImage.Fill = engine.Brush;
                    RenderOptions.SetBitmapScalingMode(_backdropImage, BitmapScalingMode.Fant);
                }
                wallScreen = new Point(engine.Bounds.Left, engine.Bounds.Top);
                _backdropImage.Width = engine.Bounds.Width / scale;
                _backdropImage.Height = engine.Bounds.Height / scale;
            }

            // Lage der Karte im Fenster
            var r = card.TransformToAncestor(this).TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            _backdrop.Margin = new Thickness(r.X, r.Y, 0, 0);
            _backdrop.Width = r.Width;
            _backdrop.Height = r.Height;
            double radius = card.CornerRadius.TopLeft;
            _backdrop.Clip = new RectangleGeometry(new Rect(0, 0, r.Width, r.Height), radius, radius);

            // Hintergrund so verschieben, dass genau der Teil hinter der Karte zu sehen ist
            var cardScreen = card.PointToScreen(new Point(0, 0));
            Canvas.SetLeft(_backdropImage, (wallScreen.X - cardScreen.X) / scale);
            Canvas.SetTop(_backdropImage, (wallScreen.Y - cardScreen.Y) / scale);
            _backdrop.Visibility = Visibility.Visible;
        }
        catch
        {
            _backdrop.Visibility = Visibility.Collapsed; // z. B. noch nicht angeordnet
        }
    }

    /// <summary>Hängt das Widget an die Icon-Ebene des Desktops (bleibt bei "Desktop anzeigen" sichtbar).</summary>
    public void SetIconHost(IntPtr iconHost)
    {
        _iconHost = iconHost;
        ApplyOwner();
    }

    private void ApplyOwner()
    {
        if (_hwnd == IntPtr.Zero || _iconHost == IntPtr.Zero) return;
        Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_HWNDPARENT, _iconHost);
        Win32.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_WINDOWPOSCHANGING && _iconHost != IntPtr.Zero)
        {
            // Immer direkt über den Desktop-Icons bleiben, nie vor anderen Fenstern
            var wp = Marshal.PtrToStructure<Win32.WINDOWPOS>(lParam);
            var above = Win32.GetWindow(_iconHost, Win32.GW_HWNDPREV);
            if (above == _hwnd || above == IntPtr.Zero)
            {
                wp.flags |= Win32.SWP_NOZORDER;
            }
            else
            {
                wp.hwndInsertAfter = above;
                wp.flags &= ~Win32.SWP_NOZORDER;
            }
            Marshal.StructureToPtr(wp, lParam, false);
        }
        return IntPtr.Zero;
    }

    // ------------------------------------------------------------------ Verschieben

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (!Win32.GetCursorPos(out _dragStart)) return;
        _dragging = true;
        _startLeft = Left;
        _startTop = Top;
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || !Win32.GetCursorPos(out var p)) return;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double left = _startLeft + (p.X - _dragStart.X) / scale;
        double top = _startTop + (p.Y - _dragStart.Y) / scale;
        // Einrasten (Alt gedrückt halten = frei verschieben)
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0) (left, top) = Snap(left, top, p, scale);
        Left = left;
        Top = top;
    }

    private const double SnapDistance = 14, EdgeGap = 16, WidgetGap = 12;

    /// <summary>
    /// Rastet die Karte ein: an den Rändern des Arbeitsbereichs (mit Abstand), in der Mitte und an den
    /// anderen Widgets (bündig oder mit gleichmäßigem Abstand daneben/darunter).
    /// </summary>
    private (double Left, double Top) Snap(double left, double top, Win32.POINT cursor, double scale)
    {
        var card = CardRect(left, top);
        double offX = card.X - left, offY = card.Y - top, w = card.Width, h = card.Height;

        // Arbeitsbereich des Bildschirms unter der Maus (ohne Dock)
        var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
        Win32.GetMonitorInfo(Win32.MonitorFromPoint(cursor, Win32.MONITOR_DEFAULTTONEAREST), ref mi);
        var area = new Rect(mi.rcWork.Left / scale, mi.rcWork.Top / scale, mi.rcWork.Width / scale, mi.rcWork.Height / scale);

        var xs = new List<double> { area.Left + EdgeGap, area.Right - EdgeGap - w, area.Left + (area.Width - w) / 2 };
        var ys = new List<double> { area.Top + EdgeGap, area.Bottom - EdgeGap - h, area.Top + (area.Height - h) / 2 };
        foreach (var other in OpenWidgets)
        {
            if (ReferenceEquals(other, this) || !other.IsVisible) continue;
            var o = other.CardRect(other.Left, other.Top);
            xs.AddRange(new[] { o.Left, o.Right - w, o.Right + WidgetGap, o.Left - WidgetGap - w });
            ys.AddRange(new[] { o.Top, o.Bottom - h, o.Bottom + WidgetGap, o.Top - WidgetGap - h });
        }

        double x = Nearest(card.X, xs), y = Nearest(card.Y, ys);
        return (x - offX, y - offY);
    }

    private static double Nearest(double value, List<double> targets)
    {
        double best = value, bestDist = SnapDistance;
        foreach (var t in targets)
        {
            double d = Math.Abs(t - value);
            if (d < bestDist)
            {
                best = t;
                bestDist = d;
            }
        }
        return best;
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        Cursor = null;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SavePosition()
    {
        var placement = Placement;
        placement.X = Math.Round(Left);
        placement.Y = Math.Round(Top);
        _settings.Save();
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu();
        var hide = new MenuItem { Header = "Widget ausblenden" };
        hide.Click += (_, _) => _hide(_id);
        var reset = new MenuItem { Header = "Alle Widgets an ihren Startplatz" };
        reset.Click += (_, _) => _reset();
        var size = new MenuItem { Header = "Größe (auch Strg + Mausrad)" };
        double current = Placement.Scale <= 0 ? 1 : Placement.Scale;
        foreach (var (factor, name) in Sizes)
        {
            var f = factor;
            var mi = new MenuItem { Header = name, IsCheckable = true, IsChecked = Math.Abs(current - f) < 0.03 };
            mi.Click += (_, _) => SetScale(f);
            size.Items.Add(mi);
        }
        menu.Items.Add(size);
        if (_content is DeskClock clock)
        {
            var design = new MenuItem { Header = "Uhr-Design" };
            foreach (var (id, name) in DeskClock.Designs)
            {
                var designId = id;
                var mi = new MenuItem { Header = name, IsCheckable = true, IsChecked = clock.Design == id };
                mi.Click += (_, _) =>
                {
                    clock.Design = designId;
                    _settings.DeskClockDesign = designId;
                    _settings.Save();
                };
                design.Items.Add(mi);
            }
            menu.Items.Add(design);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);
        menu.Items.Add(reset);
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}
