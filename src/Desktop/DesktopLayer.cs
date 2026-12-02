using System.Runtime.InteropServices;
using System.Text;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock.Desktop;

/// <summary>
/// Findet die Fenster des Windows-Desktops: die Ebene für das Hintergrundbild (hinter den Icons)
/// und die Ebene mit den Desktop-Icons. Dasselbe Verfahren nutzen Live-Wallpaper-Programme.
/// </summary>
internal static class DesktopLayer
{
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPI_GETDESKWALLPAPER = 0x0073;

    public static (IntPtr WallpaperHost, IntPtr IconHost) Find()
    {
        var progman = Win32.FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return (IntPtr.Zero, IntPtr.Zero);

        // Bittet den Explorer, eine eigene Ebene hinter den Icons anzulegen
        Win32.SendMessageTimeout(progman, 0x052C, IntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
        Win32.SendMessageTimeout(progman, 0x052C, new IntPtr(0xD), new IntPtr(1), 0, 1000, out _);

        IntPtr iconHost = IntPtr.Zero, wallpaperHost = IntPtr.Zero;

        // Windows 11 24H2 und neuer: Icons (SHELLDLL_DefView) und Hintergrund-Ebene (WorkerW) liegen beide
        // als Kinder in Progman. Dann ist ein oberstes WorkerW irgendein unsichtbares Fenster – dort
        // eingehängt, bliebe der Live-Hintergrund (samt Songtext im Himmel) unsichtbar.
        if (Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
        {
            var child = Win32.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            if (child != IntPtr.Zero)
            {
                Log.Write($"Desktop-Ebenen (Windows 11 24H2): Hintergrund=0x{child:X} Icons=0x{progman:X}");
                return (child, progman);
            }
        }

        Win32.EnumWindows((top, _) =>
        {
            if (Win32.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                iconHost = top;
                wallpaperHost = Win32.FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
            }
            return true;
        }, IntPtr.Zero);

        // Neuere Windows-Versionen: die Ebene liegt als Kind in Progman
        if (wallpaperHost == IntPtr.Zero) wallpaperHost = Win32.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
        if (iconHost == IntPtr.Zero) iconHost = progman;
        Log.Write($"Desktop-Ebenen: Hintergrund=0x{wallpaperHost:X} Icons=0x{iconHost:X}");
        return (wallpaperHost, iconHost);
    }

    private static string CurrentWallpaperPath()
    {
        var sb = new StringBuilder(520);
        Win32.SystemParametersInfoGet(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0);
        return sb.ToString();
    }

    /// <summary>
    /// Setzt das normale Hintergrundbild neu. Achtung: Neben einem Live-Hintergrund schaltet jeder Aufruf
    /// zwischen "Bild sichtbar" und "schwarz" um – deshalb nur nach <see cref="LooksBlack"/> aufrufen.
    /// </summary>
    public static void RefreshWallpaper()
    {
        try { Win32.SystemParametersInfoSet(SPI_SETDESKWALLPAPER, 0, CurrentWallpaperPath(), 0); }
        catch (Exception ex) { Log.Error("Hintergrund auffrischen", ex); }
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr hdc, int x, int y);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    /// <summary>
    /// Schaut in die Desktop-Ebene (ohne die Fenster darüber): Ist dort, wo das normale Hintergrundbild
    /// sein sollte, nur Schwarz? Bei einem einfarbigen Hintergrund wird nie "schwarz" gemeldet.
    /// </summary>
    public static bool LooksBlack(IntPtr host, bool includePrimary)
    {
        if (host == IntPtr.Zero || string.IsNullOrEmpty(CurrentWallpaperPath())) return false;

        var monitors = new List<Win32.RECT>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, _, rectPtr, _) =>
        {
            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
            Win32.GetMonitorInfo(hMon, ref mi);
            bool primary = (mi.dwFlags & 1) != 0;
            if (includePrimary || !primary) monitors.Add(Marshal.PtrToStructure<Win32.RECT>(rectPtr));
            return true;
        }, IntPtr.Zero);
        if (monitors.Count == 0) return false;

        if (!Win32.GetWindowRect(host, out var hr) || hr.Width <= 0 || hr.Height <= 0) return false;
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, hr.Width, hr.Height);
        var old = SelectObject(mem, bmp);
        try
        {
            if (!PrintWindow(host, mem, 2 /* PW_RENDERFULLCONTENT */)) return false;
            int total = 0, dark = 0;
            foreach (var m in monitors)
            {
                for (int ix = 1; ix <= 4; ix++)
                for (int iy = 1; iy <= 3; iy++)
                {
                    int x = m.Left + m.Width * ix / 5 - hr.Left;
                    int y = m.Top + m.Height * iy / 4 - hr.Top;
                    uint c = GetPixel(mem, x, y);
                    if (c == 0xFFFFFFFF) continue;
                    total++;
                    if ((c & 0xFF) <= 2 && ((c >> 8) & 0xFF) <= 2 && ((c >> 16) & 0xFF) <= 2) dark++;
                }
            }
            return total > 0 && dark == total;
        }
        catch (Exception ex)
        {
            Log.Error("Desktop prüfen", ex);
            return false;
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>
    /// Ist der Hauptbildschirm gerade (fast) ganz von einem Fenster verdeckt?
    /// Dann sieht niemand den Hintergrund und er kann pausieren – z. B. während eines Spiels.
    /// </summary>
    public static bool IsPrimaryCovered()
    {
        var monitor = Win32.GetPrimaryMonitor(out var hMonitor);
        return IsMonitorCovered(hMonitor, monitor);
    }

    /// <summary>Ist dieser Bildschirm (fast) ganz von einem Fenster verdeckt?</summary>
    public static bool IsMonitorCovered(IntPtr hMonitor, Win32.RECT monitor)
    {
        double monitorArea = (double)monitor.Width * monitor.Height;
        foreach (var w in WindowEnumerator.GetTaskbarWindows())
        {
            if (Win32.IsIconic(w.Hwnd)) continue;
            if (Win32.MonitorFromWindow(w.Hwnd, Win32.MONITOR_DEFAULTTONEAREST) != hMonitor) continue;
            if (Win32.IsZoomed(w.Hwnd)) return true;
            if (!Win32.GetWindowRect(w.Hwnd, out var r)) continue;
            int iw = Math.Min(r.Right, monitor.Right) - Math.Max(r.Left, monitor.Left);
            int ih = Math.Min(r.Bottom, monitor.Bottom) - Math.Max(r.Top, monitor.Top);
            if (iw > 0 && ih > 0 && iw * (double)ih / monitorArea >= 0.8) return true;
        }
        return false;
    }
}
