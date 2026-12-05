using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GSMTC = global::Windows.Media.Control;

namespace TaskDock.Services;

/// <summary>
/// Gemeinsame Verbindung zur Windows-Mediensteuerung (Spotify, Browser …):
/// Titel, Cover, Abspielstatus und eine laufend hochgerechnete Position.
/// </summary>
internal sealed class MediaService
{
    public static MediaService Instance { get; } = new();

    private GSMTC.GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GSMTC.GlobalSystemMediaTransportControlsSession? _session;
    private Dispatcher? _dispatcher;
    private DispatcherTimer? _poll;
    private string _trackKey = "";
    private long _coverHash;
    private TimeSpan _start, _end;
    private DateTimeOffset _lastReport;
    // Eigener Ankerpunkt: Position zu einem Zeitpunkt. Von dort wird beim Abspielen weitergezählt.
    private TimeSpan _anchorPos;
    private DateTimeOffset _anchorTime;
    private double _rate = 1;

    /// <summary>Neuer Song oder neues Cover.</summary>
    public event Action? TrackChanged;
    /// <summary>Play/Pause, Springen im Song oder Steuerbarkeit hat sich geändert.</summary>
    public event Action? StateChanged;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public string Album { get; private set; } = "";
    public BitmapSource? Cover { get; private set; }
    public bool HasTrack => _session != null && (Title.Length > 0 || Artist.Length > 0);
    public bool IsPlaying { get; private set; }
    public bool CanSeek { get; private set; }

    public TimeSpan Duration => _end - _start > TimeSpan.Zero ? _end - _start : TimeSpan.Zero;

    /// <summary>Apps melden die Position nur ab und zu – beim Abspielen wird weitergerechnet.</summary>
    public TimeSpan Position
    {
        get
        {
            var pos = _anchorPos;
            if (IsPlaying)
            {
                var since = DateTimeOffset.Now - _anchorTime;
                if (since > TimeSpan.Zero && since < TimeSpan.FromHours(6))
                    pos += TimeSpan.FromTicks((long)(since.Ticks * _rate));
            }
            if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
            if (Duration > TimeSpan.Zero && pos > Duration) pos = Duration;
            return pos;
        }
    }

    private Task? _startTask;

    /// <summary>Verbindet sich einmalig mit der Mediensteuerung (mehrfach aufrufbar).</summary>
    public Task StartAsync() => _startTask ??= StartCoreAsync();

    private async Task StartCoreAsync()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        try
        {
            _manager = await GSMTC.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => Post(Attach);
            _manager.SessionsChanged += (_, _) => Post(Attach);
            Attach();
            _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            int ticks = 0;
            _poll.Tick += (_, _) =>
            {
                RefreshState();
                // Meldungen kommen nur von der angezeigten App – darum ab und zu nachsehen, ob Spotify woanders spielt
                if (++ticks % 3 == 0 && !ReferenceEquals(PickSession(), _session)) Attach();
            };
            _poll.Start();
        }
        catch (Exception ex) { Log.Error("Mediensteuerung", ex); }
    }

    private void Post(Action action) => _dispatcher?.InvokeAsync(action);

    /// <summary>
    /// Meldet an jeden Empfänger einzeln: wirft einer einen Fehler, bekommen die anderen (Hintergrund,
    /// Songtexte, Widgets) den neuen Song trotzdem mit.
    /// </summary>
    private static void Raise(Action? handlers, string what)
    {
        if (handlers == null) return;
        foreach (Action h in handlers.GetInvocationList())
        {
            try { h(); }
            catch (Exception ex) { Log.Error($"{what} ({h.Method.DeclaringType?.Name})", ex); }
        }
    }

    /// <summary>Name der App hinter der aktuellen Wiedergabe (z. B. "Spotify.exe").</summary>
    public string SourceApp => _session?.SourceAppUserModelId ?? "";
    public bool IsSpotify => MusicApps.IsSpotify(SourceApp);
    public bool IsAppleMusic => MusicApps.IsAppleMusic(SourceApp);

    /// <summary>Gewählte Musik-App ("auto", "spotify", "applemusic") – Einstellungen setzen sie.</summary>
    public static string Preferred { get; private set; } = MusicApps.Auto;

    /// <summary>Andere Musik-App gewählt: sofort zu ihr wechseln.</summary>
    public void SetPreferred(string? id)
    {
        Preferred = MusicApps.Normalize(id);
        Post(Attach);
    }

    /// <summary>
    /// Welche Wiedergabe angezeigt wird. Gewählte Musik-App: sie zuerst (spielend vor pausiert), sonst eine spielende
    /// App. Automatisch: eine Musik-App (Spotify, Apple Music), die spielt, dann jede spielende App, dann eine
    /// pausierte Musik-App. So springen Dock und Songtexte nicht zu einem Video im Browser.
    /// </summary>
    private GSMTC.GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager == null) return null;
        try
        {
            var sessions = _manager.GetSessions().ToList();
            bool Playing(GSMTC.GlobalSystemMediaTransportControlsSession s)
            {
                try { return s.GetPlaybackInfo()?.PlaybackStatus == GSMTC.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
                catch { return false; }
            }
            var preferred = Preferred;
            bool Music(GSMTC.GlobalSystemMediaTransportControlsSession s) =>
                MusicApps.Matches(preferred, s.SourceAppUserModelId ?? "");
            if (preferred != MusicApps.Auto)
                return sessions.FirstOrDefault(s => Music(s) && Playing(s))
                    ?? sessions.FirstOrDefault(Music)
                    ?? sessions.FirstOrDefault(Playing)
                    ?? _manager.GetCurrentSession();
            return sessions.FirstOrDefault(s => Music(s) && Playing(s))
                ?? sessions.FirstOrDefault(Playing)
                ?? sessions.FirstOrDefault(Music)
                ?? _manager.GetCurrentSession();
        }
        catch { return _manager.GetCurrentSession(); }
    }

    private void Attach()
    {
        var next = PickSession();
        if (!ReferenceEquals(next, _session))
        {
            if (_session != null)
            {
                _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _session.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            _session = next;
            _trackKey = "";
            if (_session != null)
            {
                _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                _session.TimelinePropertiesChanged += OnTimelineChanged;
            }
        }
        RefreshState();
        _ = RefreshTrackAsync();
    }

    private void OnMediaPropertiesChanged(GSMTC.GlobalSystemMediaTransportControlsSession s, GSMTC.MediaPropertiesChangedEventArgs e)
        => Post(() => _ = RefreshTrackAsync());

    private void OnPlaybackInfoChanged(GSMTC.GlobalSystemMediaTransportControlsSession s, GSMTC.PlaybackInfoChangedEventArgs e)
        => Post(() =>
        {
            RefreshState();
            // Fängt Spotify an zu spielen, während etwas anderes angezeigt wird → zu Spotify wechseln
            if (!ReferenceEquals(PickSession(), _session)) Attach();
        });

    private void OnTimelineChanged(GSMTC.GlobalSystemMediaTransportControlsSession s, GSMTC.TimelinePropertiesChangedEventArgs e)
        => Post(RefreshState);

    private int _refreshVersion;

    /// <summary>
    /// Beim Songwechsel schickt Spotify mehrere Meldungen kurz hintereinander (erst Titel, dann Album, Länge,
    /// Cover). Erst wenn 400 ms Ruhe ist, wird der neue Song gemeldet – sonst sucht der Songtext mit halben
    /// Angaben oder der Länge des alten Songs und erwischt eine falsche Fassung.
    /// </summary>
    private async Task RefreshTrackAsync()
    {
        int version = ++_refreshVersion;
        var session = _session;
        if (session == null)
        {
            if (_trackKey != "" || Title != "")
            {
                _trackKey = "";
                Title = Artist = Album = "";
                Cover = null;
                Raise(TrackChanged, "Songwechsel");
            }
            return;
        }
        try
        {
            await Task.Delay(400);
            if (version != _refreshVersion || !ReferenceEquals(session, _session)) return; // neuere Meldung kam
            var props = await session.TryGetMediaPropertiesAsync();
            if (version != _refreshVersion || !ReferenceEquals(session, _session) || props == null) return;
            var key = props.Title + "|" + props.Artist + "|" + props.AlbumTitle;
            if (key == _trackKey) return;
            _trackKey = key;

            Title = props.Title ?? "";
            Artist = string.IsNullOrWhiteSpace(props.Artist) ? props.AlbumArtist ?? "" : props.Artist;
            Album = props.AlbumTitle ?? "";
            var (cover, hash) = await LoadThumbnailAsync(props.Thumbnail);
            if (!ReferenceEquals(session, _session) || key != _trackKey) return;
            Cover = cover;
            _coverHash = hash;
            RefreshState();
            var duration = Duration;
            Raise(TrackChanged, "Songwechsel");

            // Spotify liefert Cover und Länge manchmal erst etwas später nach – dann noch einmal melden
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(1200);
                if (!ReferenceEquals(session, _session) || key != _trackKey) return;
                var later = await session.TryGetMediaPropertiesAsync();
                var (cover2, hash2) = await LoadThumbnailAsync(later?.Thumbnail);
                RefreshState();
                bool newCover = cover2 != null && hash2 != _coverHash;
                bool newLength = Math.Abs((Duration - duration).TotalSeconds) > 2;
                if (key != _trackKey || (!newCover && !newLength)) continue;
                if (newCover)
                {
                    Cover = cover2;
                    _coverHash = hash2;
                }
                duration = Duration;
                Raise(TrackChanged, "Songwechsel (Nachtrag)");
            }
        }
        catch (Exception ex) { Log.Error("Medien-Info", ex); }
    }

    private void RefreshState()
    {
        var session = _session;
        bool playing = false, canSeek = false;
        var predicted = Position;
        if (session != null)
        {
            try
            {
                var info = session.GetPlaybackInfo();
                playing = info?.PlaybackStatus == GSMTC.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                canSeek = info?.Controls?.IsPlaybackPositionEnabled == true;
                _rate = info?.PlaybackRate is double r && r > 0 ? r : 1.0;
                var tl = session.GetTimelineProperties();
                var now = DateTimeOffset.Now;
                bool newReport = tl.LastUpdatedTime != _lastReport || tl.StartTime != _start || tl.EndTime != _end;
                _start = tl.StartTime;
                _end = tl.EndTime;

                if (newReport)
                {
                    // Frische Meldung der App: ihr vertrauen
                    _lastReport = tl.LastUpdatedTime;
                    _anchorPos = tl.Position - tl.StartTime;
                    _anchorTime = tl.LastUpdatedTime > now ? now : tl.LastUpdatedTime;
                }
                else if (playing && !IsPlaying)
                {
                    // Weitergespielt ohne neue Meldung (z. B. Spotify): die Pause nicht mitzählen
                    _anchorTime = now;
                }
                else if (!playing && IsPlaying)
                {
                    // Pausiert ohne neue Meldung: aktuelle Position festhalten
                    _anchorPos = predicted;
                    _anchorTime = now;
                }
            }
            catch { }
        }
        bool changed = playing != IsPlaying || canSeek != CanSeek;
        IsPlaying = playing;
        CanSeek = canSeek;
        if (!changed && Math.Abs((Position - predicted).TotalSeconds) > 1.5) changed = true; // gesprungen
        if (changed) Raise(StateChanged, "Wiedergabe");
    }

    /// <summary>
    /// Holt die App, die gerade spielt, nach vorne – oder öffnet sie (Spotify sitzt oft nur im Infobereich).
    /// </summary>
    public async void OpenSourceApp()
    {
        var aumid = SourceApp;
        try
        {
            // Fenster vorhanden (auch minimiert) → maximiert nach vorne holen
            var window = FindPlayerWindow();
            if (window != IntPtr.Zero && Native.Win32.IsWindowVisible(window))
            {
                ShowMaximized(window);
                return;
            }
            // Nur im Infobereich oder noch nicht gestartet: über die App-ID öffnen (holt eine laufende
            // Instanz nach vorne) und maximieren, sobald das Fenster da ist
            if (aumid.Contains('!')) AppLauncher.Launch(@"shell:AppsFolder\" + aumid, null, null);
            else if (string.IsNullOrEmpty(aumid) && Preferred == MusicApps.AppleMusic)
                AppLauncher.Launch(@"shell:AppsFolder\" + MusicApps.AppleMusicAumid, null, null);
            else if (IsSpotify || string.IsNullOrEmpty(aumid)) AppLauncher.Launch("spotify:", null, null);
            else AppLauncher.Launch(@"shell:AppsFolder\" + aumid, null, null);
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(250);
                window = FindPlayerWindow();
                if (window == IntPtr.Zero || !Native.Win32.IsWindowVisible(window)) continue;
                await Task.Delay(300); // App ihr Fenster fertig aufbauen lassen
                ShowMaximized(window);
                return;
            }
        }
        catch (Exception ex) { Log.Error("Musik-App öffnen", ex); }
    }

    /// <summary>Maximieren (auch aus dem minimierten Zustand) und in den Vordergrund holen.</summary>
    private static void ShowMaximized(IntPtr hwnd)
    {
        Native.Win32.ShowWindow(hwnd, 3 /*SW_MAXIMIZE*/);
        AppLauncher.Activate(hwnd);
    }

    /// <summary>
    /// Hauptfenster der spielenden App – bei Spotify auch, wenn es minimiert oder im Infobereich versteckt ist
    /// (dann taucht es in der normalen Fensterliste nicht auf).
    /// </summary>
    private IntPtr FindPlayerWindow()
    {
        var aumid = SourceApp;
        if (string.IsNullOrEmpty(aumid) && Preferred == MusicApps.AppleMusic) aumid = MusicApps.AppleMusicAumid;
        if (IsSpotify || string.IsNullOrEmpty(aumid))
        {
            var pids = System.Diagnostics.Process.GetProcessesByName("Spotify").Select(p => { using (p) return (uint)p.Id; }).ToHashSet();
            if (pids.Count == 0) return IntPtr.Zero;
            IntPtr best = IntPtr.Zero;
            Native.Win32.EnumWindows((h, _) =>
            {
                Native.Win32.GetWindowThreadProcessId(h, out uint pid);
                if (!pids.Contains(pid) || Native.Win32.GetWindow(h, Native.Win32.GW_OWNER) != IntPtr.Zero) return true;
                if (!Native.Win32.GetClassName(h).StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)) return true;
                if (Native.Win32.GetWindowTitle(h).Length == 0) return true;
                if (best == IntPtr.Zero || (Native.Win32.IsWindowVisible(h) && !Native.Win32.IsWindowVisible(best))) best = h;
                return true;
            }, IntPtr.Zero);
            return best;
        }
        foreach (var w in WindowEnumerator.GetTaskbarWindows())
        {
            var exe = w.ExePath != null ? Path.GetFileName(w.ExePath) : "";
            if (string.Equals(w.Aumid, aumid, StringComparison.OrdinalIgnoreCase) || string.Equals(exe, aumid, StringComparison.OrdinalIgnoreCase))
                return w.Hwnd;
        }
        return IntPtr.Zero;
    }

    public async void PlayPause()
    {
        try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch { }
    }

    public async void Next()
    {
        try { if (_session != null) await _session.TrySkipNextAsync(); } catch { }
    }

    public async void Previous()
    {
        try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch { }
    }

    /// <summary>Schlüssel des laufenden Songs (für gespeicherte Songtext-Verschiebungen).</summary>
    public string TrackKey => (Artist + "|" + Title).ToLowerInvariant();

    public async Task SeekAsync(TimeSpan position)
    {
        var session = _session;
        if (session == null || !CanSeek) return;
        try { await session.TryChangePlaybackPositionAsync((_start + position).Ticks); }
        catch (Exception ex) { Log.Error("Springen im Song", ex); }
        RefreshState();
    }

    private static async Task<(BitmapSource? Image, long Hash)> LoadThumbnailAsync(global::Windows.Storage.Streams.IRandomAccessStreamReference? reference)
    {
        if (reference == null) return (null, 0);
        try
        {
            using var ras = await reference.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            long hash = 1469598103934665603;
            foreach (var b in bytes) hash = (hash ^ b) * 1099511628211;
            ms.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 300;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return (bmp, hash);
        }
        catch { return (null, 0); }
    }
}

/// <summary>Bekannte Musik-Apps: woran man sie in der Mediensteuerung und als Prozess erkennt.</summary>
internal static class MusicApps
{
    public const string Auto = "auto", Spotify = "spotify", AppleMusic = "applemusic";
    /// <summary>App-ID von Apple Music aus dem Microsoft Store.</summary>
    public const string AppleMusicAumid = "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";

    public static readonly (string Id, string Name)[] Choices =
        { (Auto, "Automatisch"), (Spotify, "Spotify"), (AppleMusic, "Apple Music") };

    public static string Normalize(string? id) => id is Spotify or AppleMusic ? id : Auto;

    public static bool IsSpotify(string aumid) => aumid.Contains("spotify", StringComparison.OrdinalIgnoreCase);
    // Store-App ("AppleInc.AppleMusicWin_…!App") oder das alte iTunes
    public static bool IsAppleMusic(string aumid) =>
        aumid.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase) || aumid.Contains("iTunes", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gehört die Wiedergabe zur gewählten Musik-App? Automatisch = irgendeine bekannte.</summary>
    public static bool Matches(string preferred, string aumid) => preferred switch
    {
        Spotify => IsSpotify(aumid),
        AppleMusic => IsAppleMusic(aumid),
        _ => IsSpotify(aumid) || IsAppleMusic(aumid),
    };

    /// <summary>Prozessnamen, die der Equalizer mithören soll – in dieser Reihenfolge versucht.</summary>
    public static (string Process, string Name)[] Processes(string preferred) => preferred switch
    {
        Spotify => new[] { ("Spotify", "Spotify") },
        AppleMusic => new[] { ("AppleMusic", "Apple Music"), ("iTunes", "iTunes") },
        _ => new[] { ("Spotify", "Spotify"), ("AppleMusic", "Apple Music"), ("iTunes", "iTunes") },
    };
}
