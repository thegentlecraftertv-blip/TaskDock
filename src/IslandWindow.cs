using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using TaskDock.Native;

namespace TaskDock;

internal sealed record IslandMessage(string Glyph, string Title, string? Sub, double? Level, ImageSource? Image, string Key, double Seconds);

/// <summary>
/// Dynamic Island: eine kleine schwarze Pille über dem Dock, die kurz Ereignisse zeigt
/// (Lautstärke per Mausrad, Bluetooth verbunden, Timer fertig, neuer Song).
/// </summary>
internal static class Island
{
    /// <summary>Vom Dock gesetzt; liefert false, wenn die Pille aus ist (dann zeigt der Aufrufer seinen eigenen Hinweis).</summary>
    internal static Func<IslandMessage, bool>? Sink;

    public static bool Show(string glyph, string title, string? sub = null, double? level = null, ImageSource? image = null,
                            string key = "", double seconds = 2.2)
    {
        try { return Sink?.Invoke(new IslandMessage(glyph, title, sub, level is double l ? Math.Clamp(l, 0, 1) : null, image, key, seconds)) ?? false; }
        catch (Exception ex) { Services.Log.Error("Dynamic Island", ex); return false; }
    }
}

internal sealed class IslandWindow : Window
{
    private const double W = 520, H = 120;

    private readonly Border _pill;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly Border _art;
    private readonly TextBlock _glyph, _title, _sub;
    private readonly Grid _levelTrack;
    private readonly Border _levelFill;
    private readonly DispatcherTimer _hide = new();
    private string _key = "";
    private bool _shown;

    public IslandWindow()
    {
        Title = "TaskDock-Island";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = W;
        Height = H;
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        UseLayoutRounding = true;

        _art = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(9), Visibility = Visibility.Collapsed };
        _glyph = new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 17, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var iconBg = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)), Child = _glyph,
        };
        var icon = new Grid { VerticalAlignment = VerticalAlignment.Center, Children = { iconBg, _art } };

        _title = new TextBlock
        {
            FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300,
        };
        _sub = new TextBlock
        {
            FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300, Margin = new Thickness(0, 1, 0, 0),
        };
        _levelFill = new Border { CornerRadius = new CornerRadius(2), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _levelTrack = new Grid
        {
            Width = 150, Height = 4, Margin = new Thickness(0, 6, 0, 1), HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                new Border { CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)) },
                _levelFill,
            },
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 4, 0), Children = { _title, _sub, _levelTrack } };

        _pill = new Border
        {
            CornerRadius = new CornerRadius(24),
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x0A, 0x0A, 0x0C)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 7, 18, 7),
            MinHeight = 48,
            HorizontalAlignment = HorizontalAlignment.Center,
            RenderTransform = _scale,
            RenderTransformOrigin = new Point(0.5, 1),
            Opacity = 0,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 22, ShadowDepth = 4, Direction = 270, Opacity = 0.45 },
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, text } },
        };
        Content = new Grid { Children = { _pill } };

        _hide.Tick += (_, _) =>
        {
            _hide.Stop();
            Disappear();
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // nie aktivieren, nie in Alt+Tab, Klicks gehen durch
            long ex = Win32.GetExStyle(hwnd) | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | 0x20 /*WS_EX_TRANSPARENT*/;
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    public bool IsShowing(string key) => _shown && _key == key;

    /// <param name="anchor">Sichtbare Leiste des Docks in Bildschirm-Pixeln (die Pille sitzt mittig darüber bzw. darunter).</param>
    /// <param name="scale">Bildschirm-Skalierung (Pixel pro DIP).</param>
    public void ShowMessage(IslandMessage m, Rect anchor, double scale, bool dockAtTop)
    {
        bool sameKind = _shown && m.Key.Length > 0 && m.Key == _key;
        _key = m.Key;

        _title.Text = m.Title;
        _sub.Text = m.Sub ?? "";
        _sub.Visibility = string.IsNullOrEmpty(m.Sub) ? Visibility.Collapsed : Visibility.Visible;
        _glyph.Text = m.Glyph;
        if (m.Image != null)
        {
            _art.Background = new ImageBrush(m.Image) { Stretch = Stretch.UniformToFill };
            _art.Visibility = Visibility.Visible;
        }
        else _art.Visibility = Visibility.Collapsed;
        _levelTrack.Visibility = m.Level == null ? Visibility.Collapsed : Visibility.Visible;
        if (m.Level is double level)
        {
            var anim = new DoubleAnimation(level * _levelTrack.Width, TimeSpan.FromMilliseconds(sameKind ? 140 : 0))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _levelFill.BeginAnimation(WidthProperty, anim);
        }

        // Lage: mittig über (bzw. unter) der Leiste
        _pill.VerticalAlignment = dockAtTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _pill.RenderTransformOrigin = new Point(0.5, dockAtTop ? 0 : 1);
        double left = (anchor.Left + anchor.Width / 2) / scale - W / 2;
        double top = dockAtTop ? anchor.Bottom / scale + 8 : anchor.Top / scale - 8 - H;
        Left = left;
        Top = top;

        if (!IsVisible) Show();
        _hide.Stop();
        _hide.Interval = TimeSpan.FromSeconds(m.Seconds);
        _hide.Start();

        if (sameKind) return; // gleiche Art (z. B. Lautstärke weiterdrehen): nur Inhalt aktualisieren
        Appear(fromHidden: !_shown);
        _shown = true;
    }

    private void Appear(bool fromHidden)
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var dur = TimeSpan.FromMilliseconds(fromHidden ? 420 : 260);
        if (fromHidden)
        {
            _scale.ScaleX = 0.55;
            _scale.ScaleY = 0.55;
        }
        else
        {
            _scale.ScaleX = 0.93;
            _scale.ScaleY = 0.93;
        }
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
        _pill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
    }

    private void Disappear()
    {
        _shown = false;
        var dur = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.8, dur) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.8, dur) { EasingFunction = ease });
        var fade = new DoubleAnimation(0, dur);
        fade.Completed += (_, _) =>
        {
            if (!_shown) Hide();
        };
        _pill.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Sofort weg (z. B. beim Wechsel in ein Vollbild-Spiel).</summary>
    public void HideNow()
    {
        _hide.Stop();
        _shown = false;
        _pill.BeginAnimation(OpacityProperty, null);
        _pill.Opacity = 0;
        if (IsVisible) Hide();
    }
}
