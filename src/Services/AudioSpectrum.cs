using System.Runtime.InteropServices;

namespace TaskDock.Services;

/// <summary>
/// Hört mit, was der PC gerade abspielt (WASAPI-Loopback, nur lokal, nichts wird gespeichert)
/// und berechnet daraus ein Frequenzspektrum für den Equalizer.
/// </summary>
internal sealed class AudioSpectrum : IDisposable
{
    // ---------- Core Audio ----------
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private static readonly Guid FloatSubType = new("00000003-0000-0010-8000-00aa00389b71");

    // ---------- Puffer & FFT ----------
    private const int FftSize = 2048;
    private readonly float[] _ring = new float[FftSize * 2];
    private readonly object _gate = new();
    private int _ringPos;
    private int _sampleRate = 48000;

    private readonly double[] _re = new double[FftSize];
    private readonly double[] _im = new double[FftSize];
    private readonly double[] _window = new double[FftSize];

    private Thread? _thread;
    private volatile bool _running;

    public AudioSpectrum()
    {
        for (int i = 0; i < FftSize; i++) _window[i] = 0.5 * (1 - Math.Cos(2 * Math.PI * i / (FftSize - 1)));
    }

    private int _users;

    /// <summary>Startet die Aufnahme; mehrere Hintergründe (ein pro Bildschirm) teilen sich eine Aufnahme.</summary>
    public void Start()
    {
        _users++;
        if (_running) return;
        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "TaskDock-Audio" };
        _thread.Start();
    }

    /// <summary>Gibt die Aufnahme frei; sie stoppt erst, wenn kein Hintergrund sie mehr braucht.</summary>
    public void Stop()
    {
        if (_users > 0 && --_users > 0) return;
        StopCore();
    }

    private void StopCore()
    {
        _running = false;
        _thread?.Join(500);
        _thread = null;
        lock (_gate) Array.Clear(_ring);
    }

    public void Dispose()
    {
        _users = 0;
        StopCore();
    }

    private void CaptureLoop()
    {
        while (_running)
        {
            try { CaptureOnce(); }
            catch (Exception ex) { Log.Error("Audio-Aufnahme", ex); }
            // Gerät gewechselt oder Fehler: kurz warten und neu verbinden
            for (int i = 0; i < 20 && _running; i++) Thread.Sleep(100);
        }
    }

    // ---------- Nur bestimmte Programme mithören (Windows 11: "Process Loopback") ----------
    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComVisible(true)]
    private sealed class ActivationDone : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new();
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            Done.Set();
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;      // 1 = Process Loopback
        public uint TargetProcessId;
        public int ProcessLoopbackMode; // 0 = nur dieses Programm (samt Unterprozessen), 1 = alles außer diesem
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT_BLOB
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint cbSize;
        [FieldOffset(16)] public IntPtr pBlobData;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, ref Guid riid,
        IntPtr activationParams, IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation operation);

    [DllImport("kernel32.dll")] private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string? name);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000,
        AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    /// <summary>Was gerade mitgehört wird – fürs Protokoll und die Einstellungen.</summary>
    public string SourceDescription { get; private set; } = "";

    /// <summary>
    /// Läuft die gewählte Musik-App (automatisch: Spotify oder Apple Music), hört der Equalizer nur sie (samt Unterprozessen). Sonst alles außer Discord,
    /// damit Sprachchat und Benachrichtigungen die Balken nicht bewegen.
    /// </summary>
    private static (uint Pid, bool Include, string Name) PickTarget()
    {
        static uint Root(string name)
        {
            var list = System.Diagnostics.Process.GetProcessesByName(name);
            try
            {
                // Der Hauptprozess startet zuerst; die übrigen sind seine Unterprozesse
                return list.Select(p =>
                {
                    try { return (p.Id, Start: p.StartTime); }
                    catch { return (p.Id, Start: DateTime.MaxValue); }
                }).OrderBy(x => x.Start).Select(x => (uint)x.Id).FirstOrDefault();
            }
            finally { foreach (var p in list) p.Dispose(); }
        }
        foreach (var (process, name) in MusicApps.Processes(MediaService.Preferred))
        {
            uint music = Root(process);
            if (music != 0) return (music, true, "nur " + name);
        }
        uint discord = Root("Discord");
        if (discord != 0) return (discord, false, "alles außer Discord");
        return (0, false, "alles");
    }

    /// <summary>Audio-Verbindung, die nur ein Programm (bzw. alles außer einem) mithört.</summary>
    private static IAudioClient? ActivateProcessLoopback(uint pid, bool include)
    {
        var p = new AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType = 1, TargetProcessId = pid, ProcessLoopbackMode = include ? 0 : 1 };
        IntPtr blob = Marshal.AllocHGlobal(Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>());
        IntPtr variant = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT_BLOB>());
        try
        {
            Marshal.StructureToPtr(p, blob, false);
            Marshal.StructureToPtr(new PROPVARIANT_BLOB { vt = 65 /*VT_BLOB*/, cbSize = (uint)Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>(), pBlobData = blob }, variant, false);
            var done = new ActivationDone();
            var iid = typeof(IAudioClient).GUID;
            int hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, variant, done, out var op);
            if (hr != 0) { Log.Write($"Process-Loopback nicht verfügbar: 0x{hr:X8}"); return null; }
            if (!done.Done.Wait(3000)) return null;
            if (op.GetActivateResult(out int result, out var obj) != 0 || result != 0 || obj is not IAudioClient client)
            {
                Log.Write($"Process-Loopback fehlgeschlagen: 0x{result:X8}");
                return null;
            }
            return client;
        }
        catch (Exception ex)
        {
            Log.Error("Process-Loopback", ex);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(blob);
        }
    }

    private bool _processLoopbackBroken;

    private void CaptureOnce()
    {
        var target = PickTarget();
        if (target.Pid != 0 && !_processLoopbackBroken)
        {
            if (CaptureProcess(target)) return;
            _processLoopbackBroken = true; // älteres Windows → wie bisher alles mithören
        }
        CaptureDevice(target);
    }

    /// <summary>Hört nur das Zielprogramm (bzw. alles außer ihm). false = auf diesem Windows nicht möglich.</summary>
    private bool CaptureProcess((uint Pid, bool Include, string Name) target)
    {
        var client = ActivateProcessLoopback(target.Pid, target.Include);
        if (client == null) return false;
        // Feste Ausgabe: 48 kHz, Stereo, 32-Bit-Gleitkomma (Windows rechnet um)
        IntPtr format = Marshal.AllocHGlobal(18);
        IntPtr evt = CreateEvent(IntPtr.Zero, false, false, null);
        IAudioCaptureClient? capture = null;
        try
        {
            Marshal.WriteInt16(format, 0, 3);          // WAVE_FORMAT_IEEE_FLOAT
            Marshal.WriteInt16(format, 2, 2);          // Kanäle
            Marshal.WriteInt32(format, 4, 48000);      // Abtastrate
            Marshal.WriteInt32(format, 8, 48000 * 8);  // Bytes/s
            Marshal.WriteInt16(format, 12, 8);         // Block
            Marshal.WriteInt16(format, 14, 32);        // Bits
            Marshal.WriteInt16(format, 16, 0);
            _sampleRate = 48000;
            int hr = client.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 2_000_000, 0, format, IntPtr.Zero);
            if (hr != 0)
            {
                Log.Write($"Process-Loopback Initialize: 0x{hr:X8}");
                return false;
            }
            client.SetEventHandle(evt);
            var iidCapture = typeof(IAudioCaptureClient).GUID;
            if (client.GetService(ref iidCapture, out var captureObj) != 0 || captureObj == null) return false;
            capture = (IAudioCaptureClient)captureObj;
            client.Start();
            if (SourceDescription != target.Name) Log.Write("Equalizer hört: " + target.Name);
            SourceDescription = target.Name;

            var buf = new float[0];
            var lastCheck = Environment.TickCount64;
            while (_running)
            {
                WaitForSingleObject(evt, 100);
                while (true)
                {
                    if (capture.GetNextPacketSize(out uint packet) != 0) return true;
                    if (packet == 0) break;
                    if (capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out _) != 0) return true;
                    int count = (int)frames * 2;
                    lock (_gate)
                    {
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                            for (int f = 0; f < frames; f++) Push(0);
                        else
                        {
                            if (buf.Length < count) buf = new float[count];
                            Marshal.Copy(data, buf, 0, count);
                            for (int f = 0; f < frames; f++) Push((buf[f * 2] + buf[f * 2 + 1]) / 2);
                        }
                    }
                    capture.ReleaseBuffer(frames);
                }
                // Musik-App gestartet/beendet oder andere gewählt? Dann neu verbinden
                if (Environment.TickCount64 - lastCheck > 3000)
                {
                    lastCheck = Environment.TickCount64;
                    var now = PickTarget();
                    if (now.Pid != target.Pid || now.Include != target.Include) break;
                }
            }
            client.Stop();
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(format);
            if (evt != IntPtr.Zero) CloseHandle(evt);
            if (capture != null) Marshal.ReleaseComObject(capture);
            Marshal.ReleaseComObject(client);
        }
    }

    /// <summary>Hört alles mit, was über den Standard-Lautsprecher läuft (Rückfall für ältere Windows-Versionen).</summary>
    private void CaptureDevice((uint Pid, bool Include, string Name) target)
    {
        var enumerator = (IMMDeviceEnumerator)Native.CoreAudio.CreateDeviceEnumerator();
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        IntPtr format = IntPtr.Zero;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out device) != 0 || device == null) return;
            var iidClient = typeof(IAudioClient).GUID;
            if (device.Activate(ref iidClient, 23, IntPtr.Zero, out var clientObj) != 0 || clientObj == null) return;
            client = (IAudioClient)clientObj;
            if (client.GetMixFormat(out format) != 0) return;
            if (SourceDescription != "alles (Lautsprecher)") Log.Write("Equalizer hört: alles (Lautsprecher)");
            SourceDescription = "alles (Lautsprecher)";

            ushort tag = (ushort)Marshal.ReadInt16(format, 0);
            int channels = Marshal.ReadInt16(format, 2);
            _sampleRate = Marshal.ReadInt32(format, 4);
            int bits = Marshal.ReadInt16(format, 14);
            bool isFloat = tag == 3 || (tag == 0xFFFE && Marshal.PtrToStructure<Guid>(format + 24) == FloatSubType);
            if (!(isFloat && bits == 32) && !(!isFloat && bits == 16))
            {
                Log.Write($"Audioformat wird nicht unterstützt ({bits} Bit)");
                for (int i = 0; i < 300 && _running; i++) Thread.Sleep(100);
                return;
            }

            int hr = client.Initialize(0, AUDCLNT_STREAMFLAGS_LOOPBACK, 2_000_000, 0, format, IntPtr.Zero);
            if (hr != 0) { Log.Write($"Audio-Initialize fehlgeschlagen: 0x{hr:X8}"); return; }
            var iidCapture = typeof(IAudioCaptureClient).GUID;
            if (client.GetService(ref iidCapture, out var captureObj) != 0 || captureObj == null) return;
            capture = (IAudioCaptureClient)captureObj;
            client.Start();

            var floatBuf = new float[0];
            var shortBuf = new short[0];
            while (_running)
            {
                Thread.Sleep(12);
                while (true)
                {
                    hr = capture.GetNextPacketSize(out uint packet);
                    if (hr != 0) return; // Gerät weg → neu verbinden
                    if (packet == 0) break;
                    if (capture.GetBuffer(out var data, out uint frames, out uint flags, out _, out _) != 0) return;
                    int count = (int)frames * channels;
                    bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                    lock (_gate)
                    {
                        if (silent)
                        {
                            for (int f = 0; f < frames; f++) Push(0);
                        }
                        else if (isFloat)
                        {
                            if (floatBuf.Length < count) floatBuf = new float[count];
                            Marshal.Copy(data, floatBuf, 0, count);
                            for (int f = 0; f < frames; f++)
                            {
                                float sum = 0;
                                for (int c = 0; c < channels; c++) sum += floatBuf[f * channels + c];
                                Push(sum / channels);
                            }
                        }
                        else
                        {
                            if (shortBuf.Length < count) shortBuf = new short[count];
                            Marshal.Copy(data, shortBuf, 0, count);
                            for (int f = 0; f < frames; f++)
                            {
                                float sum = 0;
                                for (int c = 0; c < channels; c++) sum += shortBuf[f * channels + c] / 32768f;
                                Push(sum / channels);
                            }
                        }
                    }
                    capture.ReleaseBuffer(frames);
                }
            }
            client.Stop();
        }
        finally
        {
            if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private void Push(float sample)
    {
        _ring[_ringPos] = sample;
        _ringPos = (_ringPos + 1) % _ring.Length;
    }

    private float[] _lastBands = Array.Empty<float>();
    private long _lastBandsAt;

    /// <summary>Füllt <paramref name="bands"/> mit Werten 0…1 (logarithmisch verteilt, 40 Hz – 16 kHz).</summary>
    public void GetBands(float[] bands)
    {
        // Mehrere Hintergründe (ein pro Bildschirm) fragen im selben Bild nach → nur einmal rechnen
        long now = Environment.TickCount64;
        if (now - _lastBandsAt < 10 && _lastBands.Length == bands.Length)
        {
            Array.Copy(_lastBands, bands, bands.Length);
            return;
        }
        GetBandsCore(bands);
        if (_lastBands.Length != bands.Length) _lastBands = new float[bands.Length];
        Array.Copy(bands, _lastBands, bands.Length);
        _lastBandsAt = now;
    }

    private void GetBandsCore(float[] bands)
    {
        lock (_gate)
        {
            int start = (_ringPos - FftSize + _ring.Length) % _ring.Length;
            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = _ring[(start + i) % _ring.Length] * _window[i];
                _im[i] = 0;
            }
        }
        Fft(_re, _im);

        double binHz = (double)_sampleRate / FftSize;
        double lo = 50, hi = Math.Min(12000, _sampleRate / 2.0 - binHz);
        if (_db.Length != bands.Length) _db = new double[bands.Length];
        double frameMax = -120;
        for (int b = 0; b < bands.Length; b++)
        {
            double f0 = lo * Math.Pow(hi / lo, (double)b / bands.Length);
            double f1 = lo * Math.Pow(hi / lo, (double)(b + 1) / bands.Length);
            int i0 = Math.Max(1, (int)(f0 / binHz));
            int i1 = Math.Max(i0 + 1, (int)(f1 / binHz));
            double peak = 0;
            for (int i = i0; i <= i1 && i < FftSize / 2; i++)
                peak = Math.Max(peak, Math.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]));
            double db = 20 * Math.Log10(peak / (FftSize / 4.0) + 1e-9)  // 0 dB = Vollaussteuerung
                        + 5.0 * b / bands.Length;                         // hohe Töne etwas anheben
            _db[b] = db;
            frameMax = Math.Max(frameMax, db);
        }

        // Automatische Aussteuerung: die lauteste Stelle der letzten Sekunden füllt die Balken fast ganz
        _reference = frameMax > _reference ? frameMax : Math.Max(frameMax, _reference - 0.06);
        double top = Math.Max(_reference, -62);
        const double range = 42;
        for (int b = 0; b < bands.Length; b++)
            bands[b] = (float)Math.Clamp((_db[b] - (top - range)) / range * 0.95, 0, 1);
    }

    private double[] _db = Array.Empty<double>();
    private double _reference = -60;

    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = i + k + len / 2;
                    double tr = re[b] * cr - im[b] * ci;
                    double ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
    }
}
