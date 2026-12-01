using System.Windows;
using TaskDock.Native;
using TaskDock.Services;

namespace TaskDock;

/// <summary>
/// Startparameter:
///   --restore   Dock beenden (falls offen) und die Windows-Taskleiste sicher wiederherstellen
///   --exit      laufendes Dock beenden
///   --no-hide   Dock starten, ohne die Windows-Taskleiste auszublenden
/// </summary>
public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private MainWindow? _dock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args.Select(a => a.ToLowerInvariant()).ToArray();

        if (args.Contains("--restore"))
        {
            CloseRunningInstance();
            TaskbarHider.RestoreLeftover();
            Shutdown();
            return;
        }
        int sourcesTest = Array.IndexOf(args, "--lyrics-sources-test");
        if (sourcesTest >= 0 && sourcesTest + 4 < e.Args.Length)
        {
            // Testbefehl: jede weitere Songtext-Quelle einzeln fragen
            var a = e.Args;
            var sec = double.Parse(a[sourcesTest + 4], System.Globalization.CultureInfo.InvariantCulture);
            var found = Task.Run(() => LyricsSources.SearchAllAsync(a[sourcesTest + 2], a[sourcesTest + 1], a[sourcesTest + 3], TimeSpan.FromSeconds(sec)))
                .GetAwaiter().GetResult();
            foreach (var f in found)
            {
                var first = f.Lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Text));
                Log.Write($"QUELLEN-TEST {f.Source}: {f.Lines.Count} Zeilen, Länge {f.Duration:0} s, erste Zeile bei {first?.Time.TotalSeconds:0.0} s: {first?.Text}");
            }
            Shutdown();
            return;
        }
        int lyricsTest = Array.IndexOf(args, "--lyrics-test");
        if (lyricsTest >= 0 && lyricsTest + 4 < e.Args.Length)
        {
            // Testbefehl: --lyrics-test "Interpret" "Titel" "Album" Sekunden
            var a = e.Args;
            var seconds = double.Parse(a[lyricsTest + 4], System.Globalization.CultureInfo.InvariantCulture);
            // In einem eigenen Thread, sonst wartet der UI-Thread auf sich selbst
            var lines = Task.Run(() => Services.LyricsService.GetAsync(a[lyricsTest + 2], a[lyricsTest + 1], a[lyricsTest + 3], TimeSpan.FromSeconds(seconds)))
                .GetAwaiter().GetResult();
            var first = lines?.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l.Text));
            Log.Write($"LYRICS-TEST: {(first == null ? "nichts gefunden" : $"erste Zeile bei {first.Time.TotalSeconds:0.0} s: {first.Text}")}");
            Shutdown();
            return;
        }
        if (args.Contains("--audio-test"))
        {
            // Nur mithören (nichts am Ton ändern): Quelle und Pegel ins Protokoll
            var spectrum = new AudioSpectrum();
            spectrum.Start();
            var bands = new float[56];
            double sum = 0;
            int frames = 0;
            var until = DateTime.Now.AddSeconds(5);
            while (DateTime.Now < until)
            {
                Thread.Sleep(50);
                spectrum.GetBands(bands);
                if (DateTime.Now > until.AddSeconds(-3)) { sum += bands.Average(); frames++; }
            }
            Log.Write($"AUDIO-TEST: Quelle = {spectrum.SourceDescription}, mittlerer Ausschlag = {(frames > 0 ? sum / frames : 0):0.000}");
            spectrum.Dispose();
            Shutdown();
            return;
        }
        if (args.Contains("--update-test"))
        {
            Task.Run(() => Updater.VerifyLatestAsync(Updater.DefaultRepo)).GetAwaiter().GetResult();
            Shutdown();
            return;
        }
        if (args.Contains("--settings-test"))
        {
            SelfTest.RunSettings();
            Shutdown();
            return;
        }
        if (args.Contains("--settings") || args.Contains("--open-player"))
        {
            // Einstellungen bzw. Musik-App im laufenden Dock öffnen
            var dock = Win32.FindWindow(null, TaskDock.MainWindow.WindowTitle);
            if (dock != IntPtr.Zero)
            {
                Win32.GetWindowThreadProcessId(dock, out uint pid);
                AllowSetForegroundWindow(pid);
                int message = args.Contains("--settings") ? TaskDock.MainWindow.OpenSettingsMessage : TaskDock.MainWindow.OpenPlayerMessage;
                Win32.PostMessage(dock, (uint)message, IntPtr.Zero, IntPtr.Zero);
            }
            Shutdown();
            return;
        }
        if (args.Contains("--exit"))
        {
            CloseRunningInstance();
            Shutdown();
            return;
        }

        int snapIdx = Array.IndexOf(args, "--snapshot");
        string? snapshotPath = snapIdx >= 0 && snapIdx + 1 < e.Args.Length ? e.Args[snapIdx + 1] : null;

        if (snapshotPath == null && PackageContext.IsInsideOtherApp())
        {
            // Aus einer Store-App (z. B. Claude) gestartet: Windows leitet dann %APPDATA% in deren privaten Ordner um –
            // Einstellungen landeten dort und wären nach einem Neustart weg. Darum über den Explorer normal neu starten.
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Environment.ProcessPath}\"") { UseShellExecute = false });
                Shutdown();
                return;
            }
            catch { /* dann eben so weiterlaufen */ }
        }

        if (snapshotPath == null)
        {
            _mutex = new Mutex(true, @"Local\TaskDock.SingleInstance", out _ownsMutex);
            if (!_ownsMutex)
            {
                Shutdown();
                return;
            }
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Error("UI", ex.Exception);
            ex.Handled = true; // weiterlaufen statt abstürzen
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            Log.Write("Absturz: " + ex.ExceptionObject);
            try { _dock?.Cleanup(); } catch { }
            TaskbarHider.RestoreLeftover();
        };
        TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            Log.Error("Task", ex.Exception);
            ex.SetObserved();
        };
        SessionEnding += (_, _) => _dock?.Cleanup();
        UiStallWatch.Attach(Dispatcher);

        if (snapshotPath == null)
        {
            // Direkt nach dem Hochfahren sind Datenordner und Einstellungen manchmal noch nicht nutzbar – darauf warten
            if (args.Contains(Autostart.AutostartArg)) Autostart.WaitForSession(TimeSpan.FromSeconds(120));
            else Settings.WaitUntilReadable(TimeSpan.FromSeconds(20));
            Autostart.RepairApproval();
            ClaudeUsage.MigrateIfNeeded();
        }
        else Settings.ReadOnly = true; // Testläufe dürfen die Einstellungen des laufenden Docks nicht überschreiben
        _dock = new MainWindow(forceNoHide: args.Contains("--no-hide"), snapshotPath: snapshotPath);
        MainWindow = _dock;
        _dock.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _dock?.Cleanup();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        base.OnExit(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);

    private static void CloseRunningInstance()
    {
        var h = Win32.FindWindow(null, TaskDock.MainWindow.WindowTitle);
        if (h == IntPtr.Zero) return;
        Win32.PostMessage(h, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        for (int i = 0; i < 30 && Win32.IsWindow(h); i++) Thread.Sleep(100);
    }
}
