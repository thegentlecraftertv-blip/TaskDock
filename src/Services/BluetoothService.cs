using System.Runtime.InteropServices;
using global::Windows.Devices.Bluetooth;
using global::Windows.Devices.Enumeration;
using global::Windows.Devices.Enumeration.Pnp;
using global::Windows.Devices.Radios;

namespace TaskDock.Services;

public sealed class BtDevice
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsLowEnergy { get; init; }
    public bool IsConnected { get; set; }
    /// <summary>audio, headset, mouse, keyboard, gamepad, phone, other</summary>
    public string Kind { get; set; } = "other";
    /// <summary>Kennung des Bluetooth-Audiotreibers – damit lässt sich per Klick verbinden/trennen.</summary>
    public string? AudioFilterId { get; set; }
    public bool CanConnect => AudioFilterId != null;
    /// <summary>Gerät (Container) – darüber findet sich der Akkustand.</summary>
    public string? ContainerId { get; set; }
    /// <summary>Akkustand in Prozent, falls das Gerät ihn meldet (viele Kopfhörer über "Hands-Free").</summary>
    public int? Battery { get; set; }
}

/// <summary>Bluetooth: Funk an/aus, gekoppelte Geräte, Audio-Geräte verbinden/trennen.</summary>
internal static class BluetoothService
{
    // ---------------------------------------------------------------- Funk

    private static Radio? _radio;

    private static async Task<Radio?> GetRadioAsync()
    {
        if (_radio != null) return _radio;
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return null;
            var radios = await Radio.GetRadiosAsync();
            _radio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
        }
        catch (Exception ex) { Log.Error("Bluetooth-Funk", ex); }
        return _radio;
    }

    /// <summary>true = an, false = aus, null = kein Bluetooth vorhanden.</summary>
    public static Task<bool?> GetRadioStateAsync() => Task.Run(GetRadioStateCoreAsync);

    private static async Task<bool?> GetRadioStateCoreAsync()
    {
        var r = await GetRadioAsync();
        return r == null ? null : r.State == RadioState.On;
    }

    public static Task<bool> SetRadioAsync(bool on) => Task.Run(() => SetRadioCoreAsync(on));

    private static async Task<bool> SetRadioCoreAsync(bool on)
    {
        var r = await GetRadioAsync();
        if (r == null) return false;
        try { return await r.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed; }
        catch (Exception ex) { Log.Error("Bluetooth an/aus", ex); return false; }
    }

    // ---------------------------------------------------------------- Geräte

    /// <param name="withAudio">Auch die Audiotreiber suchen (nötig fürs Verbinden; etwas aufwendiger).</param>
    // Die Windows-Abfragen (Verbindungsstatus, Geräteklasse ...) sind synchron und blockieren bei einem schlecht
    // erreichbaren Gerät mehrere Sekunden. Nach jedem await ginge es sonst auf dem UI-Thread weiter und das Dock
    // meldet "reagiert nicht" - deshalb laeuft alles komplett im Thread-Pool.
    public static Task<List<BtDevice>> GetDevicesAsync(bool withAudio = true) => Task.Run(() => GetDevicesCoreAsync(withAudio));

    private static async Task<List<BtDevice>> GetDevicesCoreAsync(bool withAudio)
    {
        var result = new List<BtDevice>();
        try
        {
            var audio = withAudio
                ? await Task.Run(BtAudio.FindFilters) // Name → Audiotreiber
                : new Dictionary<string, string>();
            foreach (var info in await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                         new[] { ContainerKey }))
            {
                var dev = new BtDevice { Id = info.Id, Name = info.Name, ContainerId = ContainerOf(info) };
                try
                {
                    using var bt = await BluetoothDevice.FromIdAsync(info.Id);
                    if (bt != null)
                    {
                        dev.IsConnected = bt.ConnectionStatus == BluetoothConnectionStatus.Connected;
                        dev.Kind = KindOf(bt.ClassOfDevice);
                    }
                }
                catch { }
                if (audio.TryGetValue(info.Name, out var filter)) dev.AudioFilterId = filter;
                if (dev.AudioFilterId != null && dev.Kind == "other") dev.Kind = "audio";
                result.Add(dev);
            }
            foreach (var info in await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                         new[] { ContainerKey }))
            {
                if (result.Any(d => d.Name == info.Name)) continue;
                var dev = new BtDevice { Id = info.Id, Name = info.Name, IsLowEnergy = true, ContainerId = ContainerOf(info) };
                try
                {
                    using var le = await BluetoothLEDevice.FromIdAsync(info.Id);
                    if (le != null)
                    {
                        dev.IsConnected = le.ConnectionStatus == BluetoothConnectionStatus.Connected;
                        dev.Kind = KindOf(le.Appearance.Category);
                    }
                }
                catch { }
                result.Add(dev);
            }
        }
        catch (Exception ex) { Log.Error("Bluetooth-Geräte", ex); }
        if (result.Any(d => d.IsConnected)) await AddBatteryAsync(result);
        return result.OrderByDescending(d => d.IsConnected).ThenByDescending(d => d.CanConnect).ThenBy(d => d.Name).ToList();
    }

    // ---------------------------------------------------------------- Akku

    private const string ContainerKey = "System.Devices.Aep.ContainerId";
    private const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2"; // DEVPKEY_Bluetooth_Battery

    private static string? ContainerOf(DeviceInformation info) =>
        info.Properties.TryGetValue(ContainerKey, out var v) && v is Guid g ? g.ToString() : null;

    /// <summary>
    /// Akkustand der verbundenen Geräte. Windows hängt ihn an einen Unterknoten des Geräts (bei Kopfhörern meist
    /// "… Hands-Free AG"); zugeordnet wird über die Container-Kennung, sonst über den Namensanfang.
    /// </summary>
    private static async Task AddBatteryAsync(List<BtDevice> devices)
    {
        try
        {
            var nodes = await PnpObject.FindAllAsync(PnpObjectType.Device,
                new[] { BatteryKey, "System.Devices.ContainerId", "System.ItemNameDisplay" },
                // "Hands-Free AG"-Knoten der Kopfhörer stehen in der Klasse "System", andere in "Bluetooth"
                "System.Devices.ClassGuid:=\"{4d36e97d-e325-11ce-bfc1-08002be10318}\" OR System.Devices.ClassGuid:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\"");
            foreach (var node in nodes)
            {
                if (!node.Properties.TryGetValue(BatteryKey, out var raw) || raw == null) continue;
                int level;
                try { level = Convert.ToInt32(raw); } catch { continue; }
                if (level is < 0 or > 100) continue;
                string? container = node.Properties.TryGetValue("System.Devices.ContainerId", out var c) && c is Guid g ? g.ToString() : null;
                string name = node.Properties.TryGetValue("System.ItemNameDisplay", out var n) ? n as string ?? "" : "";
                var dev = devices.FirstOrDefault(d => container != null && string.Equals(d.ContainerId, container, StringComparison.OrdinalIgnoreCase))
                          ?? devices.FirstOrDefault(d => d.Name.Length > 2 && name.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase));
                if (dev != null && dev.IsConnected) dev.Battery = level;
            }
        }
        catch (Exception ex) { Log.Error("Bluetooth-Akku", ex); }
    }

    public static Task<bool> IsConnectedAsync(BtDevice device) => Task.Run(() => IsConnectedCoreAsync(device));

    private static async Task<bool> IsConnectedCoreAsync(BtDevice device)
    {
        try
        {
            if (device.IsLowEnergy)
            {
                using var le = await BluetoothLEDevice.FromIdAsync(device.Id);
                return le?.ConnectionStatus == BluetoothConnectionStatus.Connected;
            }
            using var bt = await BluetoothDevice.FromIdAsync(device.Id);
            return bt?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch { return false; }
    }

    /// <summary>Verbindet bzw. trennt ein Bluetooth-Audiogerät (Kopfhörer, Lautsprecher, Headset).</summary>
    public static Task<bool> SetConnectedAsync(BtDevice device, bool connect) =>
        device.AudioFilterId == null ? Task.FromResult(false) : Task.Run(() => BtAudio.Send(device.AudioFilterId, connect));

    private static string KindOf(BluetoothClassOfDevice cod) => cod.MajorClass switch
    {
        BluetoothMajorClass.AudioVideo => cod.MinorClass is BluetoothMinorClass.AudioVideoHeadphones or BluetoothMinorClass.AudioVideoWearableHeadset
            or BluetoothMinorClass.AudioVideoHandsFree ? "headset" : "audio",
        BluetoothMajorClass.Peripheral => cod.MinorClass switch
        {
            BluetoothMinorClass.PeripheralGamepad or BluetoothMinorClass.PeripheralJoystick => "gamepad",
            _ => cod.RawValue is var raw && (raw & 0x40) != 0 ? "keyboard" : "mouse",
        },
        BluetoothMajorClass.Phone => "phone",
        _ => "other",
    };

    private static string KindOf(ushort leCategory) => leCategory switch
    {
        0x03C1 => "keyboard",                  // HID Keyboard
        0x03C2 => "mouse",                     // HID Mouse
        0x03C3 or 0x03C4 => "gamepad",         // Joystick / Gamepad
        0x0040 => "phone",
        0x0941 or 0x0841 => "headset",          // Earbud / Headphones (neuere Kategorien)
        _ => "other",
    };
}

/// <summary>
/// Bluetooth-Audio über die Windows-Audiotreiber verbinden/trennen (KSPROPERTY_ONESHOT_RECONNECT/DISCONNECT).
/// Dasselbe Verfahren nutzt das bekannte Tool "ToothTray".
/// </summary>
internal static class BtAudio
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector? connector);
    }

    [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig] int GetType(out int type);
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IntPtr other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        [PreserveSig] int GetConnectedTo(out IntPtr other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string? id);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY property, uint propertyLength, IntPtr data, uint dataLength, out uint bytesReturned);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public PROPERTYKEY(Guid f, uint p) { fmtid = f; pid = p; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KSPROPERTY
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);

    private static readonly Guid KSPROPSETID_BtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    private const uint KSPROPERTY_ONESHOT_RECONNECT = 0, KSPROPERTY_ONESHOT_DISCONNECT = 1, KSPROPERTY_TYPE_GET = 1;
    private const int eAll = 2, DEVICE_STATEMASK_ALL = 0xF, CLSCTX_ALL = 23;
    private static readonly PROPERTYKEY PKEY_DeviceInterface_FriendlyName = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);

    /// <summary>Gerätename (z. B. "GentlePods") → Kennung des zugehörigen Bluetooth-Audiotreibers.</summary>
    public static Dictionary<string, string> FindFilters()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var enumerator = (IMMDeviceEnumerator)Native.CoreAudio.CreateDeviceEnumerator();
        try
        {
            if (enumerator.EnumAudioEndpoints(eAll, DEVICE_STATEMASK_ALL, out var collection) != 0 || collection == null) return result;
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var endpoint) != 0 || endpoint == null) continue;
                try
                {
                    var filter = ConnectedFilterId(endpoint);
                    if (filter == null || filter.IndexOf("bth", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var name = InterfaceName(endpoint);
                    if (!string.IsNullOrEmpty(name) && !result.ContainsKey(name)) result[name] = filter;
                }
                catch { }
                finally { Marshal.ReleaseComObject(endpoint); }
            }
            Marshal.ReleaseComObject(collection);
        }
        catch (Exception ex) { Log.Error("Bluetooth-Audio suchen", ex); }
        finally { Marshal.ReleaseComObject(enumerator); }
        return result;
    }

    private static string? ConnectedFilterId(IMMDevice endpoint)
    {
        var iid = typeof(IDeviceTopology).GUID;
        if (endpoint.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) != 0 || obj is not IDeviceTopology topology) return null;
        try
        {
            if (topology.GetConnector(0, out var connector) != 0 || connector == null) return null;
            try { return connector.GetDeviceIdConnectedTo(out var id) == 0 ? id : null; }
            finally { Marshal.ReleaseComObject(connector); }
        }
        finally { Marshal.ReleaseComObject(topology); }
    }

    private static string? InterfaceName(IMMDevice endpoint)
    {
        if (endpoint.OpenPropertyStore(0, out var store) != 0 || store == null) return null;
        try
        {
            var key = PKEY_DeviceInterface_FriendlyName;
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == 31 && pv.ptr != IntPtr.Zero ? Marshal.PtrToStringUni(pv.ptr) : null; }
            finally { PropVariantClear(ref pv); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    /// <summary>Schickt dem Bluetooth-Audiotreiber "neu verbinden" bzw. "trennen".</summary>
    public static bool Send(string filterId, bool connect)
    {
        var enumerator = (IMMDeviceEnumerator)Native.CoreAudio.CreateDeviceEnumerator();
        IMMDevice? device = null;
        try
        {
            if (enumerator.GetDevice(filterId, out device) != 0 || device == null) return false;
            var iid = typeof(IKsControl).GUID;
            if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) != 0 || obj is not IKsControl ks) return false;
            try
            {
                var prop = new KSPROPERTY
                {
                    Set = KSPROPSETID_BtAudio,
                    Id = connect ? KSPROPERTY_ONESHOT_RECONNECT : KSPROPERTY_ONESHOT_DISCONNECT,
                    Flags = KSPROPERTY_TYPE_GET,
                };
                int hr = ks.KsProperty(ref prop, (uint)Marshal.SizeOf<KSPROPERTY>(), IntPtr.Zero, 0, out _);
                Log.Write($"Bluetooth {(connect ? "verbinden" : "trennen")}: 0x{hr:X8}");
                return hr == 0;
            }
            finally { Marshal.ReleaseComObject(ks); }
        }
        catch (Exception ex)
        {
            Log.Error("Bluetooth verbinden", ex);
            return false;
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }
}
