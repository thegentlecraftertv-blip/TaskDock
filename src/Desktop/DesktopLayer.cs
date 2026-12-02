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
    /// <summary>
    /// Windows 11 24H2 und neuer ("raised desktop"): Icons und Hintergrund-Ebene sind Kinder von Progman,
    /// das per DirectComposition zeichnet. Ein Live-Hintergrund muss dann selbst Kind von Progman sein,
    /// als "layered" markiert und zwischen Icons (oben) und WorkerW (unten) einsortiert – sonst bleibt er unsichtbar.
    /// </summary>
    public static bool Raised { get; private set; }
    public static IntPtr Progman { get; private set; }
    public static IntPtr DefView { get; private set; }

    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    private const long WS_EX_LAYERED = 0x80000;
    private const uint LWA_ALPHA = 0x2;

    /// <summary>24H2: Fenster in Progman einhängen, layered machen und unter die Icons sortieren.</summary>
    public static void EmbedRaised(IntPtr hwnd, IntPtr workerW)
    {
        // Echtes Kindfenster (WS_CHILD statt WS_POPUP) – in der DirectComposition-Ebene von Progman werden
        // eingehängte Popup-Fenster sonst nicht mitgezeichnet.
        const long WS_POPUP = 0x80000000L, WS_CHILD = 0x40000000L, WS_CAPTION = 0xC00000L, WS_THICKFRAME = 0x40000L;
        long style = (Win32.GetStyle(hwnd) & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME)) | WS_CHILD;
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, new IntPtr(style));
        EnsureLayered(hwnd);
        // WPF schreibt seine eigenen Fenster-Stile zurück und wirft dabei WS_EX_LAYERED wieder raus.
        // Progman hat ab 24H2 keine eigene Zeichenfläche (WS_EX_NOREDIRECTIONBITMAP) – ohne LAYERED
        // bleibt das Kindfenster unsichtbar. Darum jede Stil-Änderung abfangen.
        System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(KeepLayeredHook);
        Win32.SetParent(hwnd, Progman);
        KeepOrder(hwnd, workerW);
        Log.Write($"Live-Hintergrund: in Progman eingehängt (24H2, Kindfenster, layered, unter den Icons) ex=0x{Win32.GetExStyle(hwnd):X}");
    }

    private static void EnsureLayered(IntPtr hwnd)
    {
        long ex = Win32.GetExStyle(hwnd);
        if ((ex & WS_EX_LAYERED) == 0) Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(ex | WS_EX_LAYERED));
        SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STYLESTRUCT { public uint Old; public uint New; }

    private static IntPtr KeepLayeredHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_STYLECHANGING = 0x007C, WM_STYLECHANGED = 0x007D;
        if (wParam.ToInt64() != Win32.GWL_EXSTYLE) return IntPtr.Zero;
        if (msg == WM_STYLECHANGING)
        {
            var s = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
            if ((s.New & WS_EX_LAYERED) == 0)
            {
                s.New |= (uint)WS_EX_LAYERED;
                Marshal.StructureToPtr(s, lParam, false);
            }
        }
        else if (msg == WM_STYLECHANGED)
        {
            // Nach einer Änderung braucht ein layered Fenster wieder seine Deckkraft, sonst bleibt es leer
            SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
        }
        return IntPtr.Zero;
    }

    /// <summary>Fürs Protokoll (24H2): Aufbau von Progman und Zustand des Live-Hintergrunds.</summary>
    public static void LogRaisedLayout(IntPtr ours)
    {
        try
        {
            var parts = new List<string>();
            for (var c = Win32.GetWindow(Progman, 5 /*GW_CHILD*/); c != IntPtr.Zero; c = Win32.GetWindow(c, 2 /*GW_HWNDNEXT*/))
            {
                Win32.GetWindowRect(c, out var r);
                string name = c == ours ? "TaskDock" : Win32.GetClassName(c);
                parts.Add($"{name} 0x{c:X} {(Win32.IsWindowVisible(c) ? "sichtbar" : "unsichtbar")} ({r.Left},{r.Top} {r.Width}x{r.Height}) st=0x{Win32.GetStyle(c):X} ex=0x{Win32.GetExStyle(c):X}");
            }
            Win32.GetWindowRect(Progman, out var pr);
            Log.Write($"DIAG 24H2: Progman ({pr.Left},{pr.Top} {pr.Width}x{pr.Height}) ex=0x{Win32.GetExStyle(Progman):X}, Kinder von oben: " + string.Join(" | ", parts));
        }
        catch (Exception ex) { Log.Error("DIAG 24H2", ex); }
    }

    /// <summary>Reihenfolge in Progman: Icons, darunter der Live-Hintergrund, ganz unten WorkerW.</summary>
    public static void KeepOrder(IntPtr hwnd, IntPtr workerW)
    {
        const uint flags = Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE;
        EnsureLayered(hwnd);
        if (DefView != IntPtr.Zero) Win32.SetWindowPos(hwnd, DefView, 0, 0, 0, 0, flags);
        // WorkerW (normales Hintergrundbild) immer ganz nach unten – nicht nur unter dieses Fenster,
        // sonst rutscht bei zwei Bildschirmen der zuerst eingehängte Live-Hintergrund darunter.
        if (workerW != IntPtr.Zero) Win32.SetWindowPos(workerW, new IntPtr(1) /*HWND_BOTTOM*/, 0, 0, 0, 0, flags);
    }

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
        Progman = progman;
        Raised = false;
        DefView = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (DefView != IntPtr.Zero)
        {
            var child = Win32.FindWindowEx(progman, IntPtr.Zero, "WorkerW", null);
            if (child != IntPtr.Zero)
            {
                Raised = true;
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
