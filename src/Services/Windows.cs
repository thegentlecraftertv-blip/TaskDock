using System.Diagnostics;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TaskDock.Native;

namespace TaskDock.Services;

public sealed class WindowInfo
{
    public IntPtr Hwnd { get; init; }
    public string Title { get; init; } = "";
    /// <summary>Pfad der EXE; bei UWP-Apps (ApplicationFrameHost) null.</summary>
    public string? ExePath { get; init; }
    public string? Aumid { get; init; }
    public uint ProcessId { get; init; }
    public bool IsUwp { get; init; }
}

/// <summary>Findet die Fenster, die auch die Windows-Taskleiste zeigen würde.</summary>
internal static class WindowEnumerator
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
    };

    public static List<WindowInfo> GetTaskbarWindows()
    {
        uint ownPid = (uint)Environment.ProcessId;
        var result = new List<WindowInfo>();
        Win32.EnumWindows((h, _) =>
        {
            try
            {
                if (IsTaskbarWindow(h))
                {
                    var info = Build(h);
                    if (info.ProcessId != ownPid) result.Add(info);
                }
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsTaskbarWindow(IntPtr h)
    {
        if (!Win32.IsWindowVisible(h)) return false;
        long ex = Win32.GetExStyle(h);
        bool appWindow = (ex & Win32.WS_EX_APPWINDOW) != 0;
        if (!appWindow)
        {
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return false;
            if ((ex & Win32.WS_EX_NOACTIVATE) != 0) return false;
            if (Win32.GetWindow(h, Win32.GW_OWNER) != IntPtr.Zero) return false;
        }
        if (Win32.IsCloaked(h)) return false;
        if (Win32.GetWindowTextLength(h) == 0) return false;
        if (IgnoredClasses.Contains(Win32.GetClassName(h))) return false;
        return true;
    }

    private static WindowInfo Build(IntPtr h)
    {
        Win32.GetWindowThreadProcessId(h, out uint pid);
        var (exe, processAumid) = Win32.GetProcessInfo(pid);
        bool isUwp = exe != null && exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
        // App-ID: zuerst die des Fensters, sonst die des Prozesses (Store-Apps wie Spotify)
        var aumid = ShellInterop.GetWindowAumid(h) ?? (isUwp ? null : processAumid);
        return new WindowInfo
        {
            Hwnd = h,
            Title = Win32.GetWindowTitle(h),
            ExePath = isUwp ? null : exe,
            Aumid = aumid,
            ProcessId = pid,
            IsUwp = isUwp,
        };
    }
}

/// <summary>Meldet, wenn Fenster auftauchen, verschwinden, den Titel ändern oder den Fokus bekommen.</summary>
internal sealed class WindowTracker : IDisposable
{
    public event Action? Changed;
    public event Action? ForegroundChanged;
    public event Action<IntPtr>? WindowShown;

    private readonly Win32.WinEventDelegate _proc;
    private readonly List<IntPtr> _hooks = new();
    private readonly DispatcherTimer _throttle = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _fallback = new() { Interval = TimeSpan.FromSeconds(3) };

    public WindowTracker()
    {
        _proc = OnWinEvent; // Referenz halten, sonst räumt der GC den Callback weg
        _throttle.Tick += (_, _) => { _throttle.Stop(); Raise(); };
        _fallback.Tick += (_, _) => Raise();
    }

    public void Start()
    {
        Hook(Win32.EVENT_SYSTEM_FOREGROUND, Win32.EVENT_SYSTEM_FOREGROUND);
        Hook(Win32.EVENT_SYSTEM_MINIMIZESTART, Win32.EVENT_SYSTEM_MINIMIZEEND);
        Hook(Win32.EVENT_OBJECT_DESTROY, Win32.EVENT_OBJECT_HIDE);
        Hook(Win32.EVENT_OBJECT_NAMECHANGE, Win32.EVENT_OBJECT_NAMECHANGE);
        Hook(Win32.EVENT_OBJECT_CLOAKED, Win32.EVENT_OBJECT_UNCLOAKED);
        _fallback.Start();
    }

    private void Hook(uint min, uint max)
    {
        var h = Win32.SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0, Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    public void RequestRefresh()
    {
        if (!_throttle.IsEnabled) _throttle.Start();
    }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
        try
        {
            if (ev == Win32.EVENT_SYSTEM_FOREGROUND)
            {
                ForegroundChanged?.Invoke();
                RequestRefresh();
                return;
            }
            if (ev == Win32.EVENT_OBJECT_SHOW) WindowShown?.Invoke(hwnd);
            if (ev != Win32.EVENT_OBJECT_DESTROY && (Win32.GetStyle(hwnd) & Win32.WS_CHILD) != 0) return;
            RequestRefresh();
        }
        catch (Exception ex) { Log.Error("WinEvent", ex); }
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log.Error("Fensterliste", ex); }
    }

    public void Dispose()
    {
        foreach (var h in _hooks) Win32.UnhookWinEvent(h);
        _hooks.Clear();
        _throttle.Stop();
        _fallback.Stop();
    }
}

internal static class IconCache
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string key, Func<ImageSource?> factory)
    {
        if (Cache.TryGetValue(key, out var cached)) return cached;
        ImageSource? img = null;
        try { img = factory(); }
        catch (Exception ex) { Log.Error("Icon " + key, ex); }
        Cache[key] = img;
        return img;
    }

    public static void Clear() => Cache.Clear();
}

internal static class AppLauncher
{
    public static void Launch(string? launchPath, string? exePath, string? aumid)
    {
        try
        {
            if (!string.IsNullOrEmpty(launchPath)) Start(launchPath);
            else if (!string.IsNullOrEmpty(exePath)) Start(exePath);
            else if (!string.IsNullOrEmpty(aumid)) Start(@"shell:AppsFolder\" + aumid);
        }
        catch (Exception ex) { Log.Error("Starten " + (launchPath ?? exePath ?? aumid), ex); }
    }

    private static void Start(string path)
    {
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
            return;
        }
        var psi = new ProcessStartInfo(path) { UseShellExecute = true };
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            psi.WorkingDirectory = Path.GetDirectoryName(path) ?? "";
        Process.Start(psi);
    }

    public static void Activate(IntPtr hwnd)
    {
        bool iconic = Win32.IsIconic(hwnd);
        bool wasMaximized = iconic ? RestoresMaximized(hwnd) : Win32.IsZoomed(hwnd);
        // Wie die Windows-Taskleiste: SC_RESTORE schicken (holt maximierte Fenster maximiert zurück)
        if (iconic) Win32.PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
        if (!Win32.SetForegroundWindow(hwnd) || Win32.GetForegroundWindow() != hwnd)
            Win32.SwitchToThisWindow(hwnd, true);
        if (wasMaximized) _ = KeepMaximizedAsync(hwnd);
    }

    /// <summary>
    /// Discord (Electron) macht sich nach dem Zurückholen aus dem Dock kurz darauf selbst zu einem normalen
    /// Fenster in Bildschirmgröße (leicht versetzt). War es maximiert, wird es dann gleich wieder maximiert.
    /// </summary>
    private static async Task KeepMaximizedAsync(IntPtr hwnd)
    {
        foreach (var wait in new[] { 250, 500, 1000 })
        {
            await Task.Delay(wait);
            if (!Win32.IsWindow(hwnd) || Win32.IsIconic(hwnd)) return; // inzwischen minimiert/geschlossen → nichts tun
            if (!Win32.IsZoomed(hwnd)) Win32.PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_MAXIMIZE, IntPtr.Zero);
        }
    }

    private static bool RestoresMaximized(IntPtr hwnd)
    {
        var p = new Win32.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
        return Win32.GetWindowPlacement(hwnd, ref p) && (p.flags & Win32.WPF_RESTORETOMAXIMIZED) != 0;
    }

    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030, SC_RESTORE = 0xF120;

    public static void Minimize(IntPtr hwnd) => Win32.PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE, IntPtr.Zero);

    public static void Close(IntPtr hwnd) => Win32.PostMessage(hwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}

/// <summary>Übernimmt beim ersten Start die angehefteten Apps der Windows-Taskleiste.</summary>
internal static class PinImporter
{
    public const int ImportVersion = 2;

    private static readonly System.Text.RegularExpressions.Regex PackagedAumid =
        new(@"[A-Za-z0-9][A-Za-z0-9.\-]*_[a-z0-9]{13}![A-Za-z0-9.\-_]+", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Liest die angehefteten Apps der Windows-Taskleiste in ihrer Reihenfolge:
    /// normale Programme als Verknüpfungen (.lnk) und Store-Apps (Spotify, WhatsApp …) über ihre App-ID.
    /// </summary>
    public static List<PinnedApp> ImportFromWindows()
    {
        var pins = new List<(int Order, PinnedApp Pin)>();
        try
        {
            var (even, odd) = ReadFavoritesText();

            // 1) Verknüpfungen
            var src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            if (Directory.Exists(src))
            {
                var dst = Path.Combine(AppPaths.DataDir, "Pins");
                Directory.CreateDirectory(dst);
                foreach (var file in Directory.GetFiles(src, "*.lnk"))
                {
                    var copy = Path.Combine(dst, Path.GetFileName(file));
                    File.Copy(file, copy, overwrite: true);
                    var (target, aumid) = ShellInterop.ResolveShortcut(copy);
                    pins.Add((IndexOf(even, odd, Path.GetFileName(file)), new PinnedApp
                    {
                        LaunchPath = copy,
                        ExePath = target != null && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : null,
                        Aumid = aumid,
                        Name = Path.GetFileNameWithoutExtension(file),
                    }));
                }
            }

            // 2) Store-Apps
            foreach (var text in new[] { even, odd })
            {
                foreach (System.Text.RegularExpressions.Match m in PackagedAumid.Matches(text))
                {
                    var aumid = m.Value;
                    if (pins.Any(p => string.Equals(p.Pin.Aumid, aumid, StringComparison.OrdinalIgnoreCase))) continue;
                    var name = ShellInterop.GetDisplayName(@"shell:AppsFolder\" + aumid);
                    if (name == null) continue; // nicht installiert
                    pins.Add((IndexOf(even, odd, aumid), new PinnedApp
                    {
                        LaunchPath = @"shell:AppsFolder\" + aumid,
                        Aumid = aumid,
                        Name = name,
                    }));
                }
            }
            Log.Write($"{pins.Count} angeheftete Apps aus der Windows-Taskleiste übernommen");
        }
        catch (Exception ex) { Log.Error("Angeheftete Apps übernehmen", ex); }

        return pins.OrderBy(p => p.Order).ThenBy(p => p.Pin.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Pin).ToList();
    }

    /// <summary>Der Registry-Blob mit den Taskleisten-Pins, als Text in beiden möglichen Byte-Ausrichtungen.</summary>
    private static (string Even, string Odd) ReadFavoritesText()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
            if (key?.GetValue("Favorites") is byte[] data && data.Length > 2)
                return (Encoding.Unicode.GetString(data), Encoding.Unicode.GetString(data, 1, data.Length - 1));
        }
        catch { }
        return ("", "");
    }

    private static int IndexOf(string even, string odd, string value)
    {
        int a = even.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        int b = odd.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        if (a < 0 && b < 0) return int.MaxValue;
        if (a < 0) return b;
        if (b < 0) return a;
        return Math.Min(a, b);
    }
}
