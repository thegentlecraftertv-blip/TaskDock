using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock;

/// <summary>
/// Dock auf einem weiteren Bildschirm: Start, die angehefteten Apps und die Apps, deren Fenster auf
/// diesem Bildschirm liegen, plus Uhr. Sieht aus wie das Haupt-Dock (gleicher Stil, gleiche Größe).
/// </summary>
internal sealed class SecondaryDock : Window
{
    private readonly MainWindow _main;
    private readonly Grid _root = new();
    private readonly Border _bg = new();
    private readonly Border _content = new() { Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) };
    private readonly StackPanel _apps = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _appsArea = new() { Background = Brushes.Transparent };
    private readonly DockHoverFx _fx;
    private double _offset;
    private bool _top;
    private AppBar? _appBar;
    private IntPtr _hwnd;
    private string _appsSignature = "", _placeSignature = "";
    private bool _hiddenForFullscreen;

    public Win32.MonitorInfo Monitor { get; }

    public SecondaryDock(MainWindow main, Win32.MonitorInfo monitor)
    {
        _main = main;
        Monitor = monitor;
        Title = "TaskDock-Dock-2";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        FontFamily = (FontFamily)FindResource("UiFont");
        SetResourceReference(ForegroundProperty, "TextPrimary");

        // Schon vor dem ersten Anzeigen auf den richtigen Bildschirm legen (kein Aufblitzen auf dem Hauptbildschirm)
        double scale = Win32.GetMonitorScale(Win32.MonitorFromPoint(new Win32.POINT(), Win32.MONITOR_DEFAULTTOPRIMARY));
        Left = monitor.Bounds.Left / scale;
        Top = (monitor.Bounds.Bottom - 70) / scale;
        Width = monitor.Bounds.Width / scale;
        Height = 68;

        var start = new Button
        {
            Style = (Style)FindResource("AppButton"),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Start",
            Content = StartLogo(),
        };
        start.Click += (_, _) => Win32.SendKeys(Win32.VK_LWIN);
        var divider = new Border { Width = 1, Height = 26, Margin = new Thickness(5, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        divider.SetResourceReference(Border.BackgroundProperty, "DockDivider");
        var clock = new Widgets.ClockWidget { Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        // App-Leiste wie im Haupt-Dock: nach oben nicht abgeschnitten (Hover-Animation), Mausrad scrollt
        _fx = new DockHoverFx(() => _apps.Children.OfType<FrameworkElement>());
        var canvas = new Canvas();
        canvas.Children.Add(_apps);
        var scroller = _appsArea;
        _appsArea.Children.Add(canvas);
        _appsArea.SizeChanged += (_, _) => LayoutApps();
        _apps.SizeChanged += (_, _) => LayoutApps();
        _appsArea.MouseMove += (_, e) => _fx.Move(e.GetPosition(_apps).X);
        _appsArea.MouseLeave += (_, _) => _fx.Leave();
        _appsArea.PreviewMouseWheel += (_, e) =>
        {
            _offset -= e.Delta / 2.0;
            LayoutApps();
            e.Handled = true;
        };
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(start, Dock.Left);
        DockPanel.SetDock(divider, Dock.Left);
        DockPanel.SetDock(clock, Dock.Right);
        dock.Children.Add(start);
        dock.Children.Add(divider);
        dock.Children.Add(clock);
        dock.Children.Add(scroller);
        _content.Child = dock;
        _content.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            _main.ShowDockMenu(_content);
        };
        _root.Children.Add(_bg);
        _root.Children.Add(_content);
        Content = _root;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = Win32.GetExStyle(_hwnd) | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            ex &= ~Win32.WS_EX_APPWINDOW;
            Win32.SetWindowLongPtr(_hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
            _appBar = new AppBar(_hwnd);
            _appBar.Register();
        };
        Closed += (_, _) => _appBar?.Unregister();
    }

    private Grid StartLogo()
    {
        var g = new Grid { Width = 20, Height = 20 };
        g.RowDefinitions.Add(new RowDefinition());
        g.RowDefinitions.Add(new RowDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var brush = (Brush)FindResource("StartTileBrush");
        for (int r = 0; r < 2; r++)
        for (int c = 0; c < 2; c++)
        {
            var rect = new Rectangle
            {
                RadiusX = 2,
                RadiusY = 2,
                Fill = brush,
                Margin = new Thickness(c == 0 ? 0 : 1, r == 0 ? 0 : 1, c == 0 ? 1 : 0, r == 0 ? 1 : 0),
            };
            Grid.SetRow(rect, r);
            Grid.SetColumn(rect, c);
            g.Children.Add(rect);
        }
        return g;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Positionsmeldungen anderer AppBars bewusst ignorieren: das Haupt-Dock legt alle Docks gemeinsam fest
        if (_appBar != null && msg == (int)_appBar.CallbackMessage) handled = true;
        else if (msg == Win32.WM_WINDOWPOSCHANGED) _appBar?.NotifyWindowPosChanged();
        else if (msg == Win32.WM_ACTIVATE) _appBar?.NotifyActivate();
        return IntPtr.Zero;
    }

    /// <summary>Gleiches Aussehen wie das Haupt-Dock (inklusive Streifen für die Hover-Animation).</summary>
    public void SetLook(Brush background, Brush border, Effect? effect, CornerRadius radius, Thickness borderThickness,
        Thickness margin, Thickness padding, Transform scale, bool top)
    {
        _top = top;
        var withRoom = top
            ? new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + DockHoverFx.Overflow)
            : new Thickness(margin.Left, margin.Top + DockHoverFx.Overflow, margin.Right, margin.Bottom);
        _bg.Background = background;
        _bg.BorderBrush = border;
        _bg.Effect = effect;
        _bg.CornerRadius = radius;
        _bg.BorderThickness = borderThickness;
        _bg.Margin = withRoom;
        _content.Margin = withRoom;
        _content.Padding = padding;
        _root.LayoutTransform = scale;
        LayoutApps();
    }

    public bool AppAnimations
    {
        set => _fx.AppAnimations = value;
    }

    public void Launching(string appKey) => _fx.Launching(appKey);

    public void SetHoverMode(string mode)
    {
        _fx.Leave();
        _fx.Simulate(null);
        _fx.Mode = mode;
    }

    private void LayoutApps()
    {
        double max = Math.Max(0, _apps.ActualWidth - _appsArea.ActualWidth);
        _offset = Math.Clamp(_offset, 0, max);
        Canvas.SetLeft(_apps, -_offset);
        Canvas.SetTop(_apps, Math.Round((_appsArea.ActualHeight - _apps.ActualHeight) / 2));
        double room = DockHoverFx.Overflow + 20;
        _appsArea.Clip = new RectangleGeometry(new Rect(-6, _top ? -20 : -room, _appsArea.ActualWidth + 12, _appsArea.ActualHeight + room + 20));
    }

    /// <summary>Platz am Bildschirmrand reservieren (nur wenn sich etwas geändert hat – sonst Endlos-Meldungen).</summary>
    public void Place(double barHeightDip, double dockScale, bool top, bool force = false)
    {
        if (_hwnd == IntPtr.Zero || _appBar == null) return;
        double scale = Win32.GetMonitorScale(Monitor.Handle);
        int thickness = (int)Math.Ceiling(barHeightDip * dockScale * scale);
        int extra = (int)Math.Ceiling(DockHoverFx.Overflow * dockScale * scale); // Streifen für die Hover-Animation
        var sig = $"{thickness}|{extra}|{top}|{Monitor.Bounds}";
        if (sig == _placeSignature && !force) return;
        _placeSignature = sig;
        var rc = _appBar.SetPosition(top ? AppBar.ABE_TOP : AppBar.ABE_BOTTOM, Monitor.Bounds, thickness);
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, rc.Left, top ? rc.Top : rc.Top - extra, rc.Width, rc.Height + extra, Win32.SWP_NOACTIVATE);
    }

    public void ReRegister()
    {
        _appBar?.Unregister();
        _appBar?.Register();
        _placeSignature = "";
    }

    /// <summary>Vollbild-Spiel/-Video auf diesem Bildschirm vorne → Dock ausblenden.</summary>
    public void CheckFullscreen(IntPtr foreground, Func<IntPtr, bool> isFullscreenOn)
    {
        if (_hwnd == IntPtr.Zero) return;
        bool hide = foreground != IntPtr.Zero && isFullscreenOn(foreground);
        if (hide == _hiddenForFullscreen) return;
        _hiddenForFullscreen = hide;
        if (hide) Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        else
        {
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNA);
            Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    /// <summary>App-Symbole neu setzen (nur wenn sich etwas geändert hat).</summary>
    public void SetApps(List<AppItem> apps)
    {
        var sig = AppItem.TilesEnabled + "#" + string.Join("|", apps.Select(a =>
            $"{a.Key}:{a.IndicatorWidth}:{a.IndicatorBrush}:{a.Icon != null}:{string.Join(",", a.Windows.Select(w => w.Hwnd))}"));
        if (sig == _appsSignature) return;
        _appsSignature = sig;
        _apps.Children.Clear();
        foreach (var app in apps)
        {
            var view = app;
            var grid = new Grid { Width = 44, Height = 44 };
            if (view.TileBrush is Brush tile)
                grid.Children.Add(new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(11), Background = tile });
            if (view.Icon != null)
            {
                var img = new Image { Source = view.Icon, Width = 28, Height = 28 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                grid.Children.Add(img);
            }
            else
            {
                var fallback = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x46)) };
                fallback.Child = new TextBlock { Text = view.Initial, FontWeight = FontWeights.SemiBold, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                grid.Children.Add(fallback);
            }
            grid.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0, 0, 0, 2),
                Width = view.IndicatorWidth,
                Background = view.IndicatorBrush,
            });
            var b = new Button { Style = (Style)FindResource("DockAppButton"), Content = grid, ToolTip = view.ToolTipText, DataContext = view };
            b.Click += (_, _) => _main.ActivateApp(view);
            b.MouseUp += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                AppLauncher.Launch(view.LaunchPath, view.ExePath, view.Aumid);
            };
            b.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                _main.ShowAppMenu(view, b);
            };
            b.MouseEnter += (_, _) => _main.BeginHover(view, b);
            b.MouseLeave += (_, _) => _main.EndHover();
            _apps.Children.Add(b);
        }
        Dispatcher.BeginInvoke(_fx.TrackLayout, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
