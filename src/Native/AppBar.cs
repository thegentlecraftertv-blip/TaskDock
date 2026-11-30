using System.Runtime.InteropServices;

namespace TaskDock.Native;

/// <summary>
/// Meldet das Dock bei Windows als "AppBar" an. Dadurch reserviert Windows den Platz am
/// Bildschirmrand, und maximierte Fenster überdecken das Dock nicht.
/// </summary>
internal sealed class AppBar
{
    private const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_GETSTATE = 4,
        ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9, ABM_SETSTATE = 10;

    public const int ABN_STATECHANGE = 0, ABN_POSCHANGED = 1, ABN_FULLSCREENAPP = 2;
    public const uint ABE_TOP = 1, ABE_BOTTOM = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Win32.RECT rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll")]
    private static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    private readonly IntPtr _hwnd;

    public uint CallbackMessage { get; }
    public bool IsRegistered { get; private set; }

    public AppBar(IntPtr hwnd)
    {
        _hwnd = hwnd;
        CallbackMessage = Win32.RegisterWindowMessage("TaskDock.AppBarCallback");
    }

    private APPBARDATA NewData() => new() { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd };

    public void Register()
    {
        if (IsRegistered) return;
        var d = NewData();
        d.uCallbackMessage = CallbackMessage;
        IsRegistered = SHAppBarMessage(ABM_NEW, ref d) != UIntPtr.Zero;
    }

    public void Unregister()
    {
        if (!IsRegistered) return;
        var d = NewData();
        SHAppBarMessage(ABM_REMOVE, ref d);
        IsRegistered = false;
    }

    /// <summary>Reserviert einen Streifen der Dicke <paramref name="thickness"/> (px) am Rand und gibt ihn zurück.</summary>
    public Win32.RECT SetPosition(uint edge, Win32.RECT monitor, int thickness)
    {
        var d = NewData();
        d.uEdge = edge;
        d.rc = monitor;
        Fit(ref d.rc, edge, thickness);
        if (!IsRegistered) return d.rc;

        SHAppBarMessage(ABM_QUERYPOS, ref d);
        // Die ausgeblendete Windows-Taskleiste eines weiteren Bildschirms reserviert ihren Streifen manchmal weiter
        // (48 px) - ABM_QUERYPOS schiebt das Dock dann darueber, und unter dem Dock bleibt ein Spalt. Sie ist
        // unsichtbar, also darf das Dock ihren Platz einnehmen.
        bool hiddenTaskbar = HiddenTaskbarCovers(d.rc, monitor, edge);
        if (hiddenTaskbar) d.rc = monitor;
        Fit(ref d.rc, edge, thickness);
        var wanted = d.rc;
        SHAppBarMessage(ABM_SETPOS, ref d);
        // ABM_SETPOS schiebt das Rechteck erneut vor der unsichtbaren Taskleiste weg (Dock nur noch ein schmaler Streifen)
        return hiddenTaskbar ? wanted : d.rc;
    }

    /// <summary>
    /// Liegt zwischen dem vom System angebotenen Streifen und dem Bildschirmrand nur eine ausgeblendete
    /// Windows-Taskleiste (Shell_TrayWnd / Shell_SecondaryTrayWnd)?
    /// </summary>
    private static bool HiddenTaskbarCovers(Win32.RECT offered, Win32.RECT monitor, uint edge)
    {
        bool moved = edge == ABE_TOP ? offered.Top > monitor.Top : offered.Bottom < monitor.Bottom;
        if (!moved) return false;
        var taskbars = Win32.GetSecondaryTaskbars();
        var main = Win32.FindExplorerTray();
        if (main != IntPtr.Zero) taskbars.Add(main);
        foreach (var h in taskbars)
        {
            if (Win32.IsWindowVisible(h) || !Win32.GetWindowRect(h, out var r)) continue;
            // Streifen am gleichen Rand dieses Bildschirms, ueber die ganze Breite
            bool onMonitor = r.Left >= monitor.Left - 1 && r.Right <= monitor.Right + 1 && r.Top >= monitor.Top - 1 && r.Bottom <= monitor.Bottom + 1;
            bool atEdge = edge == ABE_TOP ? r.Top <= monitor.Top + 1 : r.Bottom >= monitor.Bottom - 1;
            if (onMonitor && atEdge) return true;
        }
        return false;
    }

    private static void Fit(ref Win32.RECT rc, uint edge, int thickness)
    {
        if (edge == ABE_TOP) rc.Bottom = rc.Top + thickness;
        else rc.Top = rc.Bottom - thickness;
    }

    public void NotifyWindowPosChanged()
    {
        if (!IsRegistered) return;
        var d = NewData();
        SHAppBarMessage(ABM_WINDOWPOSCHANGED, ref d);
    }

    public void NotifyActivate()
    {
        if (!IsRegistered) return;
        var d = NewData();
        SHAppBarMessage(ABM_ACTIVATE, ref d);
    }

    // --- Zustand der Windows-Taskleiste (automatisch ausblenden) ---

    public static uint GetTaskbarState()
    {
        var d = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = Win32.FindExplorerTray() };
        return (uint)SHAppBarMessage(ABM_GETSTATE, ref d);
    }

    public static void SetTaskbarState(uint state)
    {
        var d = new APPBARDATA
        {
            cbSize = Marshal.SizeOf<APPBARDATA>(),
            hWnd = Win32.FindExplorerTray(),
            lParam = (IntPtr)state,
        };
        SHAppBarMessage(ABM_SETSTATE, ref d);
    }
}
