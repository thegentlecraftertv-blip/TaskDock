using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Desktop;

/// <summary>
/// Wallpaper Engine: erkennt, ob es gerade den Hintergrund zeichnet, und liefert ein kleines, laufend
/// aktualisiertes Abbild davon. Hinter den Glas-Widgets wird damit das Milchglas gezeichnet, denn Wallpaper Engine
/// laeuft in einem fremden Fenster und laesst sich nicht wie der eigene Live-Hintergrund als Pinsel verwenden.
/// </summary>
internal sealed class EngineBackdrop
{
    private const int Shrink = 16;          // Abbild = 1/16 der Groesse -> von selbst weich gezeichnet
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(700);

    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = Every };
    private IntPtr _host;
    private bool _busy, _running;
    private Func<bool>? _wanted;

    /// <summary>Das Abbild; aendert sich das Bild, aendert sich dieser Pinsel von selbst in allen Widgets.</summary>
    public ImageBrush Brush { get; } = new() { Stretch = Stretch.Fill };

    /// <summary>Lage der Desktop-Ebene (und damit des Abbilds) in Bildschirm-Pixeln.</summary>
    public Win32.RECT Bounds { get; private set; }

    public bool HasImage { get; private set; }

    /// <summary>Kommt, sobald das erste Abbild da ist oder sich der Bildschirmausschnitt aendert.</summary>
    public event Action? Changed;

    public EngineBackdrop()
    {
        _timer.Tick += (_, _) => Capture();
    }

    /// <param name="wanted">Gefragt vor jedem Bild: braucht gerade jemand das Abbild?</param>
    public void Start(IntPtr host, Func<bool> wanted)
    {
        _host = host;
        _wanted = wanted;
        if (_running) return;
        _running = true;
        _timer.Start();
        Capture();
    }

    public void Stop()
    {
        _running = false;
        _timer.Stop();
        if (!HasImage) return;
        HasImage = false;
        Brush.ImageSource = null;
        Changed?.Invoke();
    }

    private void Capture()
    {
        if (!_running || _busy || _host == IntPtr.Zero || _wanted?.Invoke() == false) return;
        _busy = true;
        var host = _host;
        var dispatcher = _timer.Dispatcher;
        Task.Run(() =>
        {
            try
            {
                var shot = Grab(host);
                if (shot == null) return;
                dispatcher.BeginInvoke(() =>
                {
                    if (!_running) return;
                    var (pixels, w, h, rect) = shot.Value;
                    var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, w * 4);
                    bmp.Freeze();
                    Brush.ImageSource = bmp;
                    bool first = !HasImage;
                    bool moved = !SameRect(rect, Bounds);
                    HasImage = true;
                    Bounds = rect;
                    if (first || moved) Changed?.Invoke();
                });
            }
            catch (Exception ex) { Log.Error("Wallpaper-Engine-Abbild", ex); }
            finally { _busy = false; }
        });
    }

    private static bool SameRect(Win32.RECT a, Win32.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    // ------------------------------------------------------------------ Erkennen

    /// <summary>
    /// Wallpaper Engine zeichnet gerade den Hintergrund: sein Programm laeuft und in der Desktop-Ebene
    /// haengt ein "WPE..."-Fenster (so sieht man auch, wenn es nur im Hintergrund sitzt, aber nichts zeigt).
    /// </summary>
    public static bool IsActive(IntPtr wallpaperHost)
    {
        if (wallpaperHost == IntPtr.Zero) return false;
        bool process = false;
        foreach (var name in new[] { "wallpaper64", "wallpaper32" })
        {
            var list = Process.GetProcessesByName(name);
            process |= list.Length > 0;
            foreach (var p in list) p.Dispose();
        }
        if (!process) return false;

        bool found = false;
        var sb = new StringBuilder(128);
        EnumChildWindows(wallpaperHost, (h, _) =>
        {
            sb.Clear();
            GetClassName(h, sb, sb.Capacity);
            if (sb.ToString().StartsWith("WPE", StringComparison.Ordinal))
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // ------------------------------------------------------------------ Abbild machen

    private static (byte[] Pixels, int W, int H, Win32.RECT Rect)? Grab(IntPtr host)
    {
        if (!GetWindowRect(host, out var r) || r.Width <= 0 || r.Height <= 0) return null;
        int w = r.Width, h = r.Height;
        int sw = Math.Max(16, w / Shrink), sh = Math.Max(9, h / Shrink);

        var screen = GetDC(IntPtr.Zero);
        var full = CreateCompatibleDC(screen);
        var fullBmp = CreateCompatibleBitmap(screen, w, h);
        var oldFull = SelectObject(full, fullBmp);
        var small = CreateCompatibleDC(screen);
        var smallBmp = CreateCompatibleBitmap(screen, sw, sh);
        var oldSmall = SelectObject(small, smallBmp);
        try
        {
            if (!PrintWindow(host, full, 2 /* PW_RENDERFULLCONTENT */)) return null;
            SetStretchBltMode(small, 4 /* HALFTONE */);
            if (!StretchBlt(small, 0, 0, sw, sh, full, 0, 0, w, h, 0x00CC0020)) return null;

            var info = new BITMAPINFO { biSize = 40, biWidth = sw, biHeight = -sh, biPlanes = 1, biBitCount = 32 };
            var pixels = new byte[sw * sh * 4];
            if (GetDIBits(small, smallBmp, 0, (uint)sh, pixels, ref info, 0) == 0) return null;
            return (pixels, sw, sh, new Win32.RECT { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom });
        }
        finally
        {
            SelectObject(small, oldSmall);
            DeleteObject(smallBmp);
            DeleteDC(small);
            SelectObject(full, oldFull);
            DeleteObject(fullBmp);
            DeleteDC(full);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
        public uint colors;
    }

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Win32.RECT rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
}
