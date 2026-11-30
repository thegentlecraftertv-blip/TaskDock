using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Widgets;

/// <summary>Eine App im Lautstärkemixer.</summary>
public sealed class MixerRow : INotifyPropertyChanged
{
    private double _volume;
    private bool _muted;
    private double _peak;

    public MixerRow(AppAudio app) => App = app;

    public AppAudio App { get; set; }
    public string Name => App.Name;
    public ImageSource? Icon { get; set; }
    public string FallbackGlyph => App.IsSystemSounds ? "" : "";

    /// <summary>0–100, so wie Windows es meldet.</summary>
    public double Volume => _volume;

    /// <summary>Vom Nutzer am Regler gesetzt – geht sofort an Windows.</summary>
    public void SetVolumeFromUser(double value)
    {
        if (Math.Abs(value - _volume) < 0.01) return;
        _volume = value;
        AudioMixer.SetVolume(App, (float)(value / 100));
        Notify(nameof(VolumeText));
    }

    public string VolumeText => $"{Math.Round(_volume):0}%";
    public bool Muted => _muted;
    public string MuteGlyph => _muted ? "" : "";
    public double PeakWidth => Math.Max(0, _peak * 240);

    /// <summary>Werte von Windows übernehmen, ohne sie zurückzuschreiben.</summary>
    public void Load(double volume, bool muted)
    {
        bool changed = Math.Abs(volume - _volume) > 0.5 || muted != _muted;
        _volume = volume;
        _muted = muted;
        if (changed) Notify(nameof(Volume), nameof(VolumeText), nameof(Muted), nameof(MuteGlyph));
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        AudioMixer.SetMuted(App, muted);
        Notify(nameof(Muted), nameof(MuteGlyph));
    }

    public void SetPeak(double peak)
    {
        // schnell hoch, langsam runter – wirkt wie ein echtes Pegelinstrument
        double next = peak > _peak ? peak : Math.Max(peak, _peak - 0.06);
        if (Math.Abs(next - _peak) < 0.005) return;
        _peak = next;
        Notify(nameof(PeakWidth));
    }

    private void Notify(params string[] names)
    {
        foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Ton im Dock: Gesamtlautstärke auf einen Blick, Klick öffnet den Lautstärkemixer.</summary>
public partial class SoundWidget : UserControl
{
    private readonly ObservableCollection<MixerRow> _rows = new();
    private readonly ObservableCollection<AudioOutput> _outputs = new();
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _meters = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DispatcherTimer _hideText = new() { Interval = TimeSpan.FromSeconds(2) };
    private DateTime _closedAt;
    private bool _updatingMaster;
    private int _ticks;

    public SoundWidget()
    {
        InitializeComponent();
        AppList.ItemsSource = _rows;
        OutputList.ItemsSource = _outputs;
        _poll.Tick += (_, _) => Tick();
        _meters.Tick += (_, _) => UpdateMeters();
        Loaded += (_, _) =>
        {
            UpdateMaster();
            _poll.Start();
        };
        Flyout.Opened += (_, _) =>
        {
            OutputList.Visibility = Visibility.Collapsed;
            OutputChevron.Text = "";
            RefreshOutputs();
            RefreshApps();
            _meters.Start();
        };
        Flyout.Closed += (_, _) =>
        {
            _closedAt = DateTime.Now;
            _meters.Stop();
            ReleaseRows();
        };
    }

    internal string DebugText =>
        $"Ausgabe={OutputName.Text} | Gesamt={MasterText.Text} | " +
        string.Join(" | ", _rows.Select(r => $"{r.Name} {r.VolumeText}{(r.Muted ? " stumm" : "")}"));

    /// <summary>Testmodus: Mixer mit echten Daten füllen und den Inhalt zurückgeben (ohne ihn zu öffnen).</summary>
    internal FrameworkElement? PrepareSnapshot()
    {
        RefreshOutputs();
        RefreshApps();
        UpdateMeters();
        return Flyout.Child as FrameworkElement;
    }

    // ------------------------------------------------------------------ Dock-Anzeige

    private void Tick()
    {
        UpdateMaster();
        if (Flyout.IsOpen && ++_ticks % 2 == 0) RefreshApps(); // neue Apps / Änderungen aus Windows übernehmen
    }

    private void UpdateMaster()
    {
        var v = CoreAudio.Get();
        if (v == null)
        {
            VolGlyph.Text = "";
            VolText.Text = "";
            Root.ToolTip = "Kein Audiogerät";
            return;
        }
        var (level, muted) = v.Value;
        int pct = (int)Math.Round(level * 100);
        VolGlyph.Text = muted || pct == 0 ? "" : pct < 34 ? "" : pct < 67 ? "" : "";
        VolText.Text = muted ? "stumm" : $"{pct}%";
        Root.ToolTip = $"Lautstärke: {(muted ? "stumm" : pct + " %")}\nKlick: Lautstärkemixer · Mausrad: lauter/leiser · Mittelklick: stumm";

        if (!MasterSlider.IsMouseCaptureWithin)
        {
            _updatingMaster = true;
            MasterSlider.Value = pct;
            _updatingMaster = false;
        }
        MasterText.Text = $"{pct}%";
        MasterMuteGlyph.Text = muted ? "" : "";
    }

    private void Root_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.Now - _closedAt).TotalMilliseconds < 250) return;
        Flyout.IsOpen = !Flyout.IsOpen;
    }

    private void Root_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        CoreAudio.Change(e.Delta > 0 ? 0.02f : -0.02f);
        UpdateMaster();
        e.Handled = true;
        if (CoreAudio.Get() is { } now)
            Island.Show(now.Muted || now.Level <= 0.001 ? "" : now.Level < 0.34 ? "" : now.Level < 0.67 ? "" : "",
                "Lautstärke", now.Muted ? "Stumm" : $"{Math.Round(now.Level * 100):0} %", now.Level, key: "volume", seconds: 1.6);
    }

    private void Root_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        CoreAudio.ToggleMute();
        UpdateMaster();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ Mixer

    /// <summary>Nur echte Mausbedienung zählt – nie Werte, die beim Aufbau des Fensters entstehen.</summary>
    private static bool ByUser(Slider s) => s.IsMouseCaptureWithin || s.IsMouseOver;

    private void AppSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is Slider s && ByUser(s) && s.DataContext is MixerRow row) row.SetVolumeFromUser(e.NewValue);
    }

    private void MasterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingMaster || !ByUser(MasterSlider)) return;
        CoreAudio.Set((float)(e.NewValue / 100));
        MasterText.Text = $"{Math.Round(e.NewValue):0}%";
        UpdateMaster();
    }

    private void MasterMute_Click(object sender, RoutedEventArgs e)
    {
        CoreAudio.ToggleMute();
        UpdateMaster();
    }

    private void RefreshOutputs()
    {
        _outputs.Clear();
        foreach (var o in AudioMixer.GetOutputs()) _outputs.Add(o);
        var current = _outputs.FirstOrDefault(o => o.IsDefault);
        OutputName.Text = current?.Name ?? "Kein Ausgabegerät";
        OutputButton.IsEnabled = _outputs.Count > 1;
        OutputChevron.Visibility = _outputs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OutputButton_Click(object sender, RoutedEventArgs e)
    {
        bool show = OutputList.Visibility != Visibility.Visible;
        OutputList.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        OutputChevron.Text = show ? "" : "";
    }

    private void Output_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AudioOutput output || output.IsDefault) return;
        if (!AudioMixer.SetDefaultOutput(output.Id))
        {
            EmptyHint.Text = "Das Ausgabegerät ließ sich nicht wechseln.";
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }
        OutputList.Visibility = Visibility.Collapsed;
        OutputChevron.Text = "";
        RefreshOutputs();
        UpdateMaster();
        RefreshApps(); // Apps hängen am neuen Gerät
    }

    /// <summary>Liest die Apps neu ein; vorhandene Zeilen bleiben erhalten (sonst springt der Regler beim Ziehen).</summary>
    private void RefreshApps()
    {
        var apps = AudioMixer.GetApps();
        var keep = new List<MixerRow>();
        foreach (var app in apps)
        {
            var row = _rows.FirstOrDefault(r => r.App.Key == app.Key);
            if (row == null)
            {
                row = new MixerRow(app) { Icon = IconFor(app) };
            }
            else
            {
                AudioMixer.Release(new[] { row.App }); // alte Windows-Objekte freigeben
                row.App = app;
            }
            bool dragging = AppList.ItemContainerGenerator.ContainerFromItem(row) is UIElement c && c.IsMouseCaptureWithin;
            if (!dragging) row.Load(AudioMixer.GetVolume(app) * 100, AudioMixer.GetMuted(app));
            keep.Add(row);
        }

        foreach (var old in _rows.Where(r => !keep.Contains(r)).ToList())
        {
            AudioMixer.Release(new[] { old.App });
            _rows.Remove(old);
        }
        for (int i = 0; i < keep.Count; i++)
        {
            int idx = _rows.IndexOf(keep[i]);
            if (idx == -1) _rows.Insert(i, keep[i]);
            else if (idx != i) _rows.Move(idx, i);
        }
        if (EmptyHint.Text.StartsWith("Gerade", StringComparison.Ordinal) || _rows.Count > 0)
        {
            EmptyHint.Text = "Gerade nutzt keine App das Ausgabegerät.";
            EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ReleaseRows()
    {
        AudioMixer.Release(_rows.Select(r => r.App));
        _rows.Clear();
    }

    private void UpdateMeters()
    {
        foreach (var row in _rows) row.SetPeak(AudioMixer.GetPeak(row.App));
    }

    private void AppMute_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MixerRow row) row.SetMuted(!row.Muted);
    }

    private ImageSource? IconFor(AppAudio app)
    {
        if (app.IsSystemSounds) return null;
        int px = (int)Math.Round(26 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        bool packaged = app.Aumid != null && (app.ExePath == null || app.ExePath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase));
        if (packaged)
        {
            var icon = IconCache.Get($"aumid:{px}:{app.Aumid}", () => ShellInterop.GetShellIcon(@"shell:AppsFolder\" + app.Aumid, px));
            if (icon != null) return icon;
        }
        return app.ExePath != null
            ? IconCache.Get($"exe:{px}:{app.ExePath}", () => ShellInterop.GetShellIcon(app.ExePath, px))
            : null;
    }

    private void SoundSettings_Click(object sender, RoutedEventArgs e) => Open("ms-settings:sound");
    private void WindowsMixer_Click(object sender, RoutedEventArgs e) => Open("ms-settings:apps-volume");

    private void Open(string uri)
    {
        Flyout.IsOpen = false;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Öffnen " + uri, ex); }
    }
}
