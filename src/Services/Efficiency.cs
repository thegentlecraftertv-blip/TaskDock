using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TaskDock.Services;

/// <summary>
/// Effizienzmodus (EcoQoS) von Windows 11 fuer TaskDock selbst: Ist der Bildschirm von einem Spiel oder
/// Vollbildfenster verdeckt, laeuft TaskDock auf sparsamen Zeitscheiben und nimmt dem Spiel keine Rechenzeit weg -
/// besonders bei Ryzen-Prozessoren (auch X3D), bei denen Hintergrundlast sonst Kerne und Boost-Takt mit dem Spiel teilt.
/// </summary>
internal static class Efficiency
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState info, int size);

    private static bool? _on;

    public static void Set(bool on)
    {
        if (_on == on) return;
        _on = on;
        try
        {
            var state = new PowerThrottlingState { Version = 1, ControlMask = 1 /* EXECUTION_SPEED */, StateMask = on ? 1u : 0u };
            using var me = Process.GetCurrentProcess();
            SetProcessInformation(me.Handle, 4 /* ProcessPowerThrottling */, ref state, Marshal.SizeOf<PowerThrottlingState>());
        }
        catch (Exception ex) { Log.Error("Effizienzmodus", ex); }
    }
}
