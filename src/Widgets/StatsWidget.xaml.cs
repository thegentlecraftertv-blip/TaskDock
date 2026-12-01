using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Widgets;

public partial class StatsWidget : UserControl
{
    private const double BarWidth = 58;
    private static readonly Brush Warn = Frozen(0xFF, 0xB9, 0x00);
    private static readonly Brush Hot = Frozen(0xFF, 0x5F, 0x57);
    private static readonly Brush CpuNormal = Frozen(0x3D, 0xDC, 0x84);
    private static readonly Brush RamNormal = Frozen(0x60, 0xCD, 0xFF);
    private static readonly Brush GpuNormal = Frozen(0xB9, 0x8C, 0xFF);
    private static readonly Brush VramNormal = Frozen(0xFF, 0x9E, 0xC8);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private long _prevIdle, _prevTotal;

    public StatsWidget()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Measure();
        Measure();
        _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
        Loaded += (_, _) => _timer.Start();
    }

    /// <summary>Wenig Platz im Dock: GPU nur noch im Tooltip.</summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            if (_last != null) Apply(_last);
        }
    }
    private bool _compact;

    internal string DebugText => $"CPU {CpuText.Text} RAM {RamText.Text} GPU {GpuText.Text} VRAM {VramText.Text}";

    private sealed record Sample(double? Cpu, double? Ram, double UsedGb, double TotalGb, GpuSample? Gpu, (double Down, double Up)? Net);

    private Sample? _last;
    private int _measuring;

    /// <summary>
    /// Misst im Hintergrund: Grafikkarten-Zähler und Netzwerk-Statistik brauchen je über eine Sekunde und
    /// würden sonst das ganze Dock (Animationen, Klicks) regelmäßig einfrieren lassen.
    /// </summary>
    private void Measure()
    {
        if (Interlocked.Exchange(ref _measuring, 1) == 1) return; // vorige Messung läuft noch
        Task.Run(() =>
        {
            try
            {
                var sample = Read();
                Dispatcher.BeginInvoke(() => { _last = sample; Apply(sample); });
            }
            catch (Exception ex) { Log.Error("Systemmonitor", ex); }
            finally { Volatile.Write(ref _measuring, 0); }
        });
    }

    private Sample Read()
    {
        double? cpu = null;
        if (Win32.GetSystemTimes(out long idle, out long kernel, out long user))
        {
            long total = kernel + user; // Kernel-Zeit enthält die Leerlaufzeit
            long dIdle = idle - _prevIdle, dTotal = total - _prevTotal;
            _prevIdle = idle;
            _prevTotal = total;
            cpu = dTotal > 0 ? Math.Clamp(1.0 - (double)dIdle / dTotal, 0, 1) : 0;
        }
        double? ram = null;
        double usedGb = 0, totalGb = 0;
        var mem = new Win32.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win32.MEMORYSTATUSEX>() };
        if (Win32.GlobalMemoryStatusEx(ref mem))
        {
            ram = mem.dwMemoryLoad / 100.0;
            totalGb = mem.ullTotalPhys / 1024.0 / 1024 / 1024;
            usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / 1024.0 / 1024 / 1024;
        }
        return new Sample(cpu, ram, usedGb, totalGb, GpuMonitor.Read(), _showNet ? ReadNet() : null);
    }

    private void Apply(Sample s)
    {
        if (s.Cpu is double cpu) SetBar(CpuFill, CpuText, cpu, CpuNormal);
        string tip = $"Prozessor: {(s.Cpu ?? 0) * 100:0} % ausgelastet";
        if (s.Ram is double ram)
        {
            SetBar(RamFill, RamText, ram, RamNormal);
            tip += $"\nArbeitsspeicher: {s.UsedGb:0.0} von {s.TotalGb:0.0} GB belegt";
        }

        var gpu = s.Gpu;
        bool showGpu = gpu != null && !_compact;
        var gpuVis = showGpu ? Visibility.Visible : Visibility.Collapsed;
        GpuLabel.Visibility = GpuBar.Visibility = GpuText.Visibility = gpuVis;
        GpuGap.Width = new GridLength(showGpu ? 14 : 0);
        bool vram = gpu?.VramTotalGb is > 0;
        VramLabel.Visibility = VramBar.Visibility = VramText.Visibility = vram && showGpu ? Visibility.Visible : Visibility.Collapsed;
        if (gpu != null)
        {
            SetBar(GpuFill, GpuText, gpu.Load, GpuNormal);
            tip += $"\nGrafikkarte{(gpu.Name != null ? $" ({gpu.Name})" : "")}: {gpu.Load * 100:0} %";
            if (gpu.TempC is double t) tip += $" · {t:0} °C";
            if (vram)
            {
                SetBar(VramFill, VramText, gpu.VramUsedGb!.Value / gpu.VramTotalGb!.Value, VramNormal);
                tip += $"\nGrafikspeicher: {gpu.VramUsedGb:0.0} von {gpu.VramTotalGb:0} GB belegt";
            }
        }
        bool showNet = _showNet && !_compact;
        var netVis = showNet ? Visibility.Visible : Visibility.Collapsed;
        NetDown.Visibility = NetUp.Visibility = netVis;
        NetGap.Width = new GridLength(showNet ? 12 : 0);
        if (s.Net is (double down, double up))
        {
            DownText.Text = Rate(down);
            UpText.Text = Rate(up);
            tip += $"\nNetzwerk: ↓ {Rate(down)} · ↑ {Rate(up)}";
        }
        ToolTip = tip;
    }

    /// <summary>Netzwerk-Tempo im Dock anzeigen (Einstellung).</summary>
    public bool ShowNet
    {
        get => _showNet;
        set
        {
            if (_showNet == value) return;
            _showNet = value;
            if (_last != null) Apply(_last);
        }
    }
    private bool _showNet = true;

    private long _prevRx = -1, _prevTx;
    private DateTime _prevNetAt;

    /// <summary>Bytes pro Sekunde (empfangen, gesendet) über alle aktiven Netzwerkadapter seit dem letzten Aufruf.</summary>
    private (double, double)? ReadNet()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var s = nic.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
            var now = DateTime.UtcNow;
            (double, double)? result = null;
            if (_prevRx >= 0)
            {
                double sec = Math.Max(0.2, (now - _prevNetAt).TotalSeconds);
                result = (Math.Max(0, rx - _prevRx) / sec, Math.Max(0, tx - _prevTx) / sec);
            }
            _prevRx = rx;
            _prevTx = tx;
            _prevNetAt = now;
            return result;
        }
        catch { return null; }
    }

    private static string Rate(double bytesPerSecond) => bytesPerSecond switch
    {
        >= 1024 * 1024 => $"{bytesPerSecond / 1024 / 1024:0.0} MB/s",
        >= 1024 => $"{bytesPerSecond / 1024:0} KB/s",
        _ => $"{bytesPerSecond:0} B/s",
    };

    private static void SetBar(Border fill, TextBlock text, double value, Brush normal)
    {
        var target = Math.Max(3, value * BarWidth);
        fill.BeginAnimation(WidthProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        fill.Background = value > 0.85 ? Hot : value > 0.65 ? Warn : normal;
        text.Text = $"{value * 100:0}%";
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
