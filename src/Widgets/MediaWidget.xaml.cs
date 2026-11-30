using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskDock.Services;

namespace TaskDock.Widgets;

/// <summary>Zeigt, was gerade läuft (Spotify, Browser, …), mit Fortschritt und Steuerung.</summary>
public partial class MediaWidget : UserControl
{
    private readonly MediaService _media = MediaService.Instance;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly TextBlock _tipText = new();

    public MediaWidget()
    {
        InitializeComponent();
        Root.ToolTip = new ToolTip { Content = _tipText, Placement = PlacementMode.Top };
        _media.TrackChanged += OnTrackChanged;
        _media.StateChanged += UpdateProgress;
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _progressTimer.Start();
        Loaded += async (_, _) =>
        {
            await _media.StartAsync();
            OnTrackChanged();
        };
    }

    internal string DebugText => _tipText.Text.Replace("\n", " | ");

    private void OnTrackChanged()
    {
        if (!_media.HasTrack)
        {
            Root.Visibility = Visibility.Collapsed;
            return;
        }
        var key = _media.Title + "|" + _media.Artist;
        bool newSong = _shownKey != null && key != _shownKey && Root.Visibility == Visibility.Visible;
        var cover = _media.Cover;
        bool newCover = !ReferenceEquals(cover, _shownCover);
        _shownKey = key;
        _shownCover = cover;

        TitleText.Text = _media.Title;
        ArtistText.Text = string.IsNullOrWhiteSpace(_media.Artist) ? _media.Album : _media.Artist;
        Root.Visibility = Visibility.Visible;
        if (newSong) SlideTextIn();
        if (newCover) FlipCover(cover, animate: newSong || _flipPending);
        _flipPending = newSong && cover == null; // Cover kommt oft kurz nach dem Titel – dann dort umblättern
        Dispatcher.BeginInvoke(StartMarquee, DispatcherPriority.Loaded);
        UpdateProgress();
    }

    private string? _shownKey;
    private BitmapSource? _shownCover;
    private bool _flipPending;

    /// <summary>Songwechsel: das Cover dreht sich wie eine Karte um, mittendrin kommt das neue Bild.</summary>
    private void FlipCover(BitmapSource? cover, bool animate)
    {
        void Swap()
        {
            Art.Background = cover != null ? new ImageBrush(cover) { Stretch = Stretch.UniformToFill } : null;
            ArtPlaceholder.Visibility = cover != null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (!animate)
        {
            ArtFlip.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            Swap();
            return;
        }
        var close = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseIn } };
        close.Completed += (_, _) =>
        {
            Swap();
            ArtFlip.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 } });
        };
        ArtFlip.BeginAnimation(ScaleTransform.ScaleXProperty, close);
    }

    /// <summary>Titel und Interpret gleiten von unten herein.</summary>
    private void SlideTextIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        TextSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
        TextArea.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
    }

    /// <summary>Laufschrift: Passt der Titel nicht hinein, läuft er langsam durch, wartet und springt zurück.</summary>
    private void StartMarquee()
    {
        TitleScroll.BeginAnimation(TranslateTransform.XProperty, null);
        TitleScroll.X = 0;
        TitleText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double overflow = TitleText.DesiredSize.Width - TitleClip.ActualWidth;
        if (TitleClip.ActualWidth <= 0 || overflow <= 2) return;
        double distance = overflow + 6;
        double travel = distance / 28.0; // Pixel pro Sekunde
        var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.5))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.5 + travel)),
            new SineEase { EasingMode = EasingMode.EaseInOut }));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.0 + travel))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.6 + travel)),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        TitleScroll.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    /// <summary>Mausrad über dem Musik-Widget: Lautstärke genau dieser App (z. B. nur Spotify).</summary>
    private void Root_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        var src = _media.SourceApp;
        if (string.IsNullOrEmpty(src)) return;
        var name = Path.GetFileNameWithoutExtension(src);
        var apps = AudioMixer.GetApps();
        try
        {
            var app = apps.FirstOrDefault(a => a.Aumid != null && a.Aumid.Equals(src, StringComparison.OrdinalIgnoreCase))
                      ?? apps.FirstOrDefault(a => a.ExePath != null && Path.GetFileNameWithoutExtension(a.ExePath).Equals(name, StringComparison.OrdinalIgnoreCase))
                      ?? apps.FirstOrDefault(a => !a.IsSystemSounds && a.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (app == null) return;
            float v = Math.Clamp(AudioMixer.GetVolume(app) + (e.Delta > 0 ? 0.04f : -0.04f), 0f, 1f);
            AudioMixer.SetVolume(app, v);
            Island.Show(v <= 0.001 ? "" : "", app.Name, $"Lautstärke {Math.Round(v * 100):0} %", v,
                image: _media.Cover, key: "appvolume", seconds: 1.6);
        }
        catch (Exception ex) { Log.Error("App-Lautstärke", ex); }
        finally { AudioMixer.Release(apps); }
    }

    private void UpdateProgress()
    {
        if (Root.Visibility != Visibility.Visible) return;
        PlayGlyph.Text = _media.IsPlaying ? "" : "";

        var total = _media.Duration;
        if (total.TotalSeconds <= 1)
        {
            ProgressArea.Visibility = Visibility.Collapsed;
            _tipText.Text = $"{TitleText.Text}\n{ArtistText.Text}";
            return;
        }
        var position = _media.Position;
        ProgressArea.Visibility = Visibility.Visible;
        ProgressArea.Cursor = _media.CanSeek ? Cursors.Hand : null;
        double width = ProgressArea.ActualWidth > 0 ? ProgressArea.ActualWidth : 128;
        ProgressFill.Width = Math.Max(0, width * position.TotalSeconds / total.TotalSeconds);
        _tipText.Text = $"{TitleText.Text}\n{ArtistText.Text}\n{FormatTime(position)} / {FormatTime(total)}"
                        + (_media.CanSeek ? "\nKlick auf den Balken: an diese Stelle springen" : "");
    }

    internal static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private async void Progress_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // Klick auf den Balken soll das Dock nicht verschieben
        if (!_media.CanSeek || ProgressArea.ActualWidth <= 0) return;
        double fraction = Math.Clamp(e.GetPosition(ProgressArea).X / ProgressArea.ActualWidth, 0, 1);
        await _media.SeekAsync(TimeSpan.FromSeconds(_media.Duration.TotalSeconds * fraction));
        UpdateProgress();
    }

    /// <summary>Klick auf Cover oder Titel: die Musik-App (z. B. Spotify) nach vorne holen bzw. öffnen.</summary>
    private void OpenApp_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _media.OpenSourceApp();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _media.PlayPause();
    private void Next_Click(object sender, RoutedEventArgs e) => _media.Next();
    private void Prev_Click(object sender, RoutedEventArgs e) => _media.Previous();
}
