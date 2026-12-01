using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;

namespace TaskDock.Services;

/// <summary>
/// Schreibt ins Protokoll, wenn ein einzelner Arbeitsschritt die Oberfläche länger als 400 ms blockiert –
/// samt dem Namen der Methode (bei Timern: der Tick-Handler). So lassen sich Ruckler gezielt finden.
/// </summary>
internal static class UiStallWatch
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly Dictionary<DispatcherOperation, long> Started = new();
    private static readonly Dictionary<string, DateTime> LastLogged = new();

    public static void Attach(Dispatcher dispatcher)
    {
        dispatcher.Hooks.OperationStarted += (_, e) => Started[e.Operation] = Clock.ElapsedMilliseconds;
        dispatcher.Hooks.OperationCompleted += (_, e) => Done(e.Operation);
        dispatcher.Hooks.OperationAborted += (_, e) => Started.Remove(e.Operation);
    }

    private static void Done(DispatcherOperation op)
    {
        if (!Started.Remove(op, out var start)) return;
        long ms = Clock.ElapsedMilliseconds - start;
        if (ms < 400) return;
        string name = Describe(op);
        // höchstens einmal pro Minute je Ursache
        if (LastLogged.TryGetValue(name, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(1)) return;
        LastLogged[name] = DateTime.Now;
        Log.Write($"Ruckler: Oberfläche {ms} ms blockiert durch {name}");
    }

    private static string Describe(DispatcherOperation op)
    {
        try
        {
            var method = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(op) as Delegate;
            if (method == null) return "?";
            // DispatcherTimer: den eigentlichen Tick-Handler nennen
            var args = typeof(DispatcherOperation).GetField("_args", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(op);
            if ((method.Target as DispatcherTimer ?? args as DispatcherTimer) is { } timer)
            {
                var tick = typeof(DispatcherTimer).GetField("Tick", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(timer) as Delegate;
                if (tick != null)
                    return "Timer " + string.Join(", ", tick.GetInvocationList().Select(Name));
            }
            return Name(method);
        }
        catch { return "?"; }
    }

    private static string Name(Delegate d) => $"{d.Method.DeclaringType?.FullName}.{d.Method.Name}";
}
