using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskDock.Services;

namespace TaskDock.Widgets;

/// <summary>Eine Zeile im Bluetooth-Fenster.</summary>
public sealed class BtRow : INotifyPropertyChanged
{
    public BtRow(BtDevice device) => Device = device;

    public BtDevice Device { get; }
    public string Name => Device.Name;
    public bool Connected => Device.IsConnected;
    public bool Enabled { get; set; } = true;
    public string Status { get; set; } = "";
    public string Action { get; set; } = "";

    public string Glyph => GlyphFor(Device.Kind);

    public static string GlyphFor(string kind) => kind switch
    {
        "headset" => "",   // Kopfhörer
        "audio" => "",     // Lautsprecher
        "mouse" => "",
        "keyboard" => "",
        "gamepad" => "",
        "phone" => "",
        _ => "",           // Bluetooth
    };

    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Bluetooth im Dock: Status auf einen Blick, Klick öffnet Schalter und Geräteliste.</summary>
public partial class BluetoothWidget : UserControl
{
    private static readonly Brush AccentBrush = (Brush)Application.Current.FindResource("Accent");

    private readonly ObservableCollection<BtRow> _rows = new();
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(8) };
    private bool? _radioOn;
    private bool _loading, _busy;
    private DateTime _closedAt;

    public BluetoothWidget()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _rows;
        _poll.Tick += async (_, _) => await RefreshAsync(full: false);
        Loaded += async (_, _) =>
        {
            await RefreshAsync(full: false);
            _poll.Start();
        };
        Flyout.Opened += async (_, _) => await RefreshAsync(full: true);
        Flyout.Closed += (_, _) => _closedAt = DateTime.Now;
    }

    internal string DebugText =>
        $"Funk={(_radioOn == null ? "keiner" : _radioOn == true ? "an" : "aus")} | " +
        string.Join(" | ", _rows.Select(r => $"{r.Name}: {r.Status}{(r.Device.CanConnect ? " (verbindbar)" : "")} [{r.Device.Kind}]"));

    /// <summary>Testmodus: Fensterinhalt mit echten Daten füllen und zurückgeben (ohne es zu öffnen).</summary>
    internal async Task<FrameworkElement?> PrepareSnapshotAsync()
    {
        await RefreshAsync(full: true);
        return Flyout.Child as FrameworkElement;
    }

    private void Root_Click(object sender, RoutedEventArgs e)
    {
        // Ein Klick auf den Knopf bei offenem Fenster schließt es (und soll es nicht gleich wieder öffnen)
        if ((DateTime.Now - _closedAt).TotalMilliseconds < 250) return;
        Flyout.IsOpen = !Flyout.IsOpen;
    }

    private async Task RefreshAsync(bool full)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            _radioOn = await BluetoothService.GetRadioStateAsync();
            var devices = _radioOn == true ? await BluetoothService.GetDevicesAsync(withAudio: full) : new List<BtDevice>();
            UpdateButton(devices);
            if (full || Flyout.IsOpen) UpdateFlyout(devices, full);
        }
        catch (Exception ex) { Log.Error("Bluetooth", ex); }
        finally { _loading = false; }
    }

    private void UpdateButton(List<BtDevice> devices)
    {
        if (_radioOn == null)
        {
            Visibility = Visibility.Collapsed; // kein Bluetooth im PC
            return;
        }
        Visibility = Visibility.Visible;
        var connected = devices.Where(d => d.IsConnected).ToList();
        AnnounceChanges(connected);

        if (_radioOn == false)
        {
            Glyph.Foreground = (Brush)Application.Current.FindResource("TextSecondary");
            Glyph.Opacity = 0.5;
            StateText.Visibility = Visibility.Collapsed;
            Root.ToolTip = "Bluetooth ist aus\nKlicken zum Einschalten";
        }
        else if (connected.Count > 0)
        {
            Glyph.Foreground = AccentBrush;
            Glyph.Opacity = 1;
            StateText.Text = (connected[0].Battery is int b ? $"{b} % · " : "") + connected[0].Name
                             + (connected.Count > 1 ? $" +{connected.Count - 1}" : "");
            StateText.Visibility = Visibility.Visible;
            Root.ToolTip = "Verbunden:\n" + string.Join("\n", connected.Select(d => "• " + d.Name + BatteryText(d)))
                           + "\nKlicken für alle Geräte";
        }
        else
        {
            Glyph.Foreground = (Brush)Application.Current.FindResource("TextPrimary");
            Glyph.Opacity = 1;
            StateText.Visibility = Visibility.Collapsed;
            Root.ToolTip = "Bluetooth an – nichts verbunden\nKlicken für alle Geräte";
        }
    }

    private static string BatteryText(BtDevice d) => d.Battery is int b ? $" · Akku {b} %" : "";

    private Dictionary<string, BtDevice>? _lastConnected;
    private readonly HashSet<string> _lowWarned = new();

    /// <summary>Verbunden/getrennt und schwacher Akku kurz in der Dynamic Island melden.</summary>
    private void AnnounceChanges(List<BtDevice> connected)
    {
        var now = connected.GroupBy(d => d.Name).ToDictionary(g => g.Key, g => g.First());
        if (_lastConnected != null)
        {
            foreach (var (name, d) in now)
            {
                if (!_lastConnected.ContainsKey(name))
                    Island.Show(BtRow.GlyphFor(d.Kind), name, "Verbunden" + BatteryText(d), d.Battery / 100.0, key: "bt");
                else if (d.Battery is int b && b <= 15 && _lowWarned.Add(name))
                    Island.Show("", name, $"Akku fast leer – {b} %", b / 100.0, key: "bt");
            }
            foreach (var (name, d) in _lastConnected)
                if (!now.ContainsKey(name))
                {
                    _lowWarned.Remove(name);
                    Island.Show(BtRow.GlyphFor(d.Kind), name, "Getrennt", key: "bt");
                }
        }
        _lastConnected = now;
    }

    private void UpdateFlyout(List<BtDevice> devices, bool withActions)
    {
        if (_busy) return;
        RadioSwitch.IsEnabled = _radioOn != null;
        RadioSwitch.IsChecked = _radioOn == true;

        _rows.Clear();
        foreach (var d in devices)
        {
            _rows.Add(new BtRow(d)
            {
                Status = d.IsConnected ? "Verbunden" + BatteryText(d) : "Nicht verbunden",
                Action = withActions && d.CanConnect ? (d.IsConnected ? "Trennen" : "Verbinden") : "",
            });
        }

        Hint.Text = _radioOn switch
        {
            null => "Dieser PC hat kein Bluetooth.",
            false => "Bluetooth ist aus.",
            _ when devices.Count == 0 => "Keine gekoppelten Geräte. Neue Geräte koppelst du in den Bluetooth-Einstellungen.",
            _ => "Klick auf Kopfhörer oder Lautsprecher verbindet bzw. trennt sie.",
        };
    }

    private async void RadioSwitch_Click(object sender, RoutedEventArgs e)
    {
        bool want = RadioSwitch.IsChecked == true;
        RadioSwitch.IsEnabled = false;
        Hint.Text = want ? "Bluetooth wird eingeschaltet …" : "Bluetooth wird ausgeschaltet …";
        bool ok = await BluetoothService.SetRadioAsync(want);
        if (!ok)
        {
            RadioSwitch.IsChecked = !want;
            Hint.Text = "Bluetooth ließ sich nicht umschalten.";
        }
        await Task.Delay(want ? 1500 : 500); // Geräte brauchen nach dem Einschalten kurz
        RadioSwitch.IsEnabled = true;
        await RefreshAsync(full: true);
    }

    private async void Device_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || (sender as FrameworkElement)?.DataContext is not BtRow row) return;
        if (!row.Device.CanConnect)
        {
            // Mäuse, Tastaturen usw. verbinden sich selbst – sonst helfen die Windows-Einstellungen
            OpenSettings();
            return;
        }

        _busy = true;
        bool connect = !row.Device.IsConnected;
        foreach (var r in _rows) { r.Enabled = false; r.Notify(); }
        row.Status = connect ? "Verbinde …" : "Trenne …";
        row.Action = "";
        row.Notify();

        bool ok = await BluetoothService.SetConnectedAsync(row.Device, connect);
        if (ok)
        {
            // warten, bis Windows den neuen Zustand meldet
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(750);
                if (await BluetoothService.IsConnectedAsync(row.Device) == connect) break;
            }
        }
        _busy = false;
        await RefreshAsync(full: true);
        if (!ok) Hint.Text = $"{row.Name} ließ sich nicht {(connect ? "verbinden" : "trennen")}. Ist das Gerät eingeschaltet und in der Nähe?";
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync(full: true);

    private void OpenSettings()
    {
        Flyout.IsOpen = false;
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Bluetooth-Einstellungen", ex); }
    }
}
