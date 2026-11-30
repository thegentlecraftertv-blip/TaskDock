using System.Runtime.InteropServices;
using System.Text;

namespace TaskDock.Services;

public sealed record GpuSample(double Load, double? TempC, double? VramUsedGb, double? VramTotalGb, string? Name);

/// <summary>
/// Grafikkarten-Auslastung. NVIDIA: ueber die Treiber-Schnittstelle NVML (Last, Temperatur, Grafikspeicher).
/// Alle anderen (AMD, Intel): ueber die Windows-Leistungsindikatoren wie im Task-Manager - und zwar nur fuer die
/// staerkste Grafikkarte (die mit dem meisten eigenen Speicher, per DXGI). Sonst wuerden bei einem Ryzen mit
/// eingebauter Grafik die Werte der Prozessor-Grafik und der Grafikkarte zusammengezaehlt. Ausgelastet ist die Karte,
/// wenn ihre am meisten beschaeftigte Engine (3D, Compute, Video ...) ausgelastet ist; der Grafikspeicher kommt
/// aus "GPU Adapter Memory".
/// </summary>
internal static class GpuMonitor
{
    private static readonly object Gate = new();
    private static bool _initialized, _nvml;
    private static IntPtr _device, _pdhQuery, _loadCounter, _memCounter;
    private static string? _name, _luidKey;
    private static double? _vramTotalGb;
    private static GpuSample? _last;
    private static DateTime _lastAt;

    /// <summary>Aktueller Wert (hoechstens alle 0,5 s neu gemessen); null, wenn keine Grafikkarte lesbar ist.</summary>
    public static GpuSample? Read()
    {
        lock (Gate)
        {
            if (_last != null && (DateTime.UtcNow - _lastAt).TotalMilliseconds < 500) return _last;
            if (!_initialized) Init();
            try
            {
                _last = _nvml ? ReadNvml() : _loadCounter != IntPtr.Zero ? ReadPdh() : null;
            }
            catch (Exception ex)
            {
                Log.Error("GPU lesen", ex);
                _last = null;
            }
            _lastAt = DateTime.UtcNow;
            return _last;
        }
    }

    private static void Init()
    {
        _initialized = true;
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _device) == 0)
            {
                _nvml = true;
                var sb = new StringBuilder(96);
                if (nvmlDeviceGetName(_device, sb, (uint)sb.Capacity) == 0) _name = sb.ToString();
                Log.Write($"GPU ueber NVML: {_name}");
                return;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        catch (Exception ex) { Log.Error("NVML", ex); }

        FindMainAdapter();

        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0
                && PdhAddEnglishCounter(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _loadCounter) == 0)
            {
                if (PdhAddEnglishCounter(_pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _memCounter) != 0)
                    _memCounter = IntPtr.Zero;
                PdhCollectQueryData(_pdhQuery); // erster Messpunkt
                Log.Write($"GPU ueber Leistungsindikatoren: {_name ?? "alle Grafikkarten"}"
                          + (_luidKey != null ? $" ({_luidKey}, {_vramTotalGb:0.#} GB)" : ""));
            }
            else _loadCounter = IntPtr.Zero;
        }
        catch (Exception ex) { Log.Error("GPU-Leistungsindikator", ex); _loadCounter = IntPtr.Zero; }
    }

    /// <summary>Die staerkste echte Grafikkarte (meister eigener Speicher) - ihre LUID steht in den Namen der Leistungsindikatoren.</summary>
    private static void FindMainAdapter()
    {
        try
        {
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factoryPtr) != 0 || factoryPtr == IntPtr.Zero) return;
            var factory = (IDXGIFactory1)Marshal.GetObjectForIUnknown(factoryPtr);
            Marshal.Release(factoryPtr);
            ulong best = 0;
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter) == 0; i++)
            {
                try
                {
                    adapter.GetDesc1(out var desc);
                    if ((desc.Flags & 2) != 0 || desc.VendorId == 0x1414) continue; // Software-Adapter
                    ulong memory = desc.DedicatedVideoMemory;
                    if (memory <= best) continue;
                    best = memory;
                    _name = desc.Description;
                    _vramTotalGb = memory / 1024.0 / 1024 / 1024;
                    _luidKey = $"luid_0x{(uint)desc.LuidHigh:x8}_0x{desc.LuidLow:x8}";
                }
                finally { Marshal.ReleaseComObject(adapter); }
            }
            Marshal.ReleaseComObject(factory);
        }
        catch (Exception ex) { Log.Error("DXGI", ex); }
    }

    private static GpuSample ReadNvml()
    {
        double load = nvmlDeviceGetUtilizationRates(_device, out var util) == 0 ? util.gpu / 100.0 : 0;
        double? temp = nvmlDeviceGetTemperature(_device, 0, out uint t) == 0 ? t : null;
        double? used = null, total = null;
        if (nvmlDeviceGetMemoryInfo(_device, out var mem) == 0 && mem.total > 0)
        {
            used = mem.used / 1024.0 / 1024 / 1024;
            total = mem.total / 1024.0 / 1024 / 1024;
        }
        return new GpuSample(Math.Clamp(load, 0, 1), temp, used, total, _name);
    }

    private static GpuSample? ReadPdh()
    {
        if (PdhCollectQueryData(_pdhQuery) != 0) return null;

        // Last: je Engine-Art (3D, Compute, Video ...) alle Prozesse zusammenzaehlen, die beschaeftigtste zaehlt
        var perEngine = new Dictionary<string, double>();
        foreach (var (name, value) in ReadArray(_loadCounter))
        {
            if (_luidKey != null && !name.Contains(_luidKey, StringComparison.OrdinalIgnoreCase)) continue;
            int at = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
            string engine = at >= 0 ? name[(at + 8)..] : "";
            perEngine[engine] = perEngine.GetValueOrDefault(engine) + value;
        }
        double load = perEngine.Count > 0 ? perEngine.Values.Max() / 100.0 : 0;

        // Grafikspeicher dieser Karte
        double? used = null, total = null;
        if (_memCounter != IntPtr.Zero && _luidKey != null && _vramTotalGb is > 0)
        {
            foreach (var (name, value) in ReadArray(_memCounter))
            {
                if (!name.Contains(_luidKey, StringComparison.OrdinalIgnoreCase)) continue;
                used = Math.Min(value / 1024.0 / 1024 / 1024, _vramTotalGb.Value);
                total = _vramTotalGb;
                break;
            }
        }
        return new GpuSample(Math.Clamp(load, 0, 1), null, used, total, _name);
    }

    private static List<(string Name, double Value)> ReadArray(IntPtr counter)
    {
        var result = new List<(string, double)>();
        uint size = 0;
        int status = PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE, ref size, out uint count, IntPtr.Zero);
        if (status != PDH_MORE_DATA || size == 0) return result;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE, ref size, out count, buffer) != 0) return result;
            int itemSize = IntPtr.Size + 16;
            for (int i = 0; i < count; i++)
            {
                var item = buffer + i * itemSize;
                uint cstatus = (uint)Marshal.ReadInt32(item + IntPtr.Size);
                if (cstatus is not (0 or 1)) continue;
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                result.Add((name, BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8))));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result;
    }

    // ------------------------------------------------------------------ DXGI

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    // Die Platzhalter halten nur die Reihenfolge der Methoden (vtable) ein; aufgerufen werden sie nie.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 adapter);
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

    // ------------------------------------------------------------------ NVML

    [StructLayout(LayoutKind.Sequential)] private struct NvmlUtilization { public uint gpu, memory; }
    [StructLayout(LayoutKind.Sequential)] private struct NvmlMemory { public ulong total, free, used; }

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    [DllImport("nvml.dll", CharSet = CharSet.Ansi)] private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    // ------------------------------------------------------------------ PDH

    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const int PDH_MORE_DATA = unchecked((int)0x800007D2);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);
}
