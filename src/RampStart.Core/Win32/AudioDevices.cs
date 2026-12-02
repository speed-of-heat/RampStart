using System.Runtime.InteropServices;

namespace RampStart.Core.Win32;

/// <summary>Playback devices (speakers, headphones) and microphones (Windows calls them recording devices).</summary>
public enum AudioFlow { Playback = 0, Microphone = 1 }

/// <summary>Windows' three "default device" roles. nircmd's setdefaultsounddevice 0/1/2 are these.</summary>
public enum AudioRole { Console = 0, Multimedia = 1, Communications = 2 }

public sealed record AudioDevice(string Id, AudioFlow Flow, string Name, string FriendlyName, string Description, string InterfaceName)
{
    /// <summary>Every name the device can be matched by.</summary>
    public IEnumerable<string> Names => new[]
    {
        Name, FriendlyName, Description, InterfaceName, $"{InterfaceName} {Description}",
    }.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Core Audio (MMDevice API) wrapper: list active playback devices and microphones, change the default
/// device per role, and read or set an endpoint's volume and mute. Replaces nircmd's
/// setdefaultsounddevice / setsysvolume.
/// Setting the default uses IPolicyConfig: undocumented, but it's what the Sound control panel itself
/// uses and what nircmd, EarTrumpet and SoundSwitch call; it has been stable since Windows 7.
/// </summary>
public static class AudioDevices
{
    public static IReadOnlyList<AudioDevice> List()
    {
        var result = new List<AudioDevice>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            foreach (var flow in new[] { AudioFlow.Playback, AudioFlow.Microphone })
            {
                enumerator.EnumAudioEndpoints((EDataFlow)flow, DEVICE_STATE_ACTIVE, out var collection);
                try
                {
                    collection.GetCount(out var count);
                    for (var i = 0; i < count; i++)
                    {
                        collection.Item(i, out var device);
                        try { result.Add(Describe(device, flow)); }
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return result;
    }

    /// <summary>
    /// Find one device by name (case-insensitive; * and ? wildcards). Matches the name shown in the
    /// Sound control panel ("Speakers"), the full friendly name ("Speakers (Varjo Headset)"), the
    /// hardware name ("Varjo Headset") or hardware + name ("Varjo Headset Speakers").
    /// </summary>
    public static AudioDevice Find(string name, AudioFlow? flow)
    {
        var all = List().Where(d => flow is null || d.Flow == flow).ToList();
        var exact = all.Where(d => d.Names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))).ToList();
        var hits = exact.Count > 0 ? exact : all.Where(d => d.Names.Any(n => Conditions.Wildcard.IsMatch(n, name))).ToList();
        return hits.Count switch
        {
            1 => hits[0],
            0 => throw new InvalidOperationException(
                $"No active {FlowText(flow)}device called \"{name}\". Active devices: " +
                (all.Count == 0 ? "none" : string.Join("; ", all.Select(d => $"{d.FriendlyName} [{d.Flow.ToString().ToLowerInvariant()}]")))),
            _ => throw new InvalidOperationException(
                $"\"{name}\" matches {hits.Count} devices ({string.Join("; ", hits.Select(d => $"{d.FriendlyName} [{d.Flow.ToString().ToLowerInvariant()}]"))}). " +
                "Use a more exact name, or set \"flow\"."),
        };
    }

    private static string FlowText(AudioFlow? flow) => flow switch
    {
        AudioFlow.Playback => "playback ",
        AudioFlow.Microphone => "microphone ",
        _ => "",
    };

    /// <summary>Id of the current default device for a flow and role, or null if there is none.</summary>
    public static string? GetDefaultId(AudioFlow flow, AudioRole role)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            if (enumerator.GetDefaultAudioEndpoint((EDataFlow)flow, (ERole)role, out var device) != 0 || device is null) return null;
            try { device.GetId(out var id); return id; }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    public static void SetDefault(string deviceId, AudioRole role)
    {
        var policy = (IPolicyConfig)new PolicyConfigComObject();
        try { Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, (ERole)role)); }
        finally { Marshal.ReleaseComObject(policy); }
    }

    /// <summary>Master volume 0–1 and mute state of a device.</summary>
    public static (float Volume, bool Muted) GetVolume(string deviceId) =>
        WithVolume(deviceId, v =>
        {
            Marshal.ThrowExceptionForHR(v.GetMasterVolumeLevelScalar(out var level));
            Marshal.ThrowExceptionForHR(v.GetMute(out var muted));
            return (level, muted);
        });

    public static void SetVolume(string deviceId, float? volume, bool? mute) =>
        WithVolume(deviceId, v =>
        {
            var context = Guid.Empty;
            if (volume is { } level) Marshal.ThrowExceptionForHR(v.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref context));
            if (mute is { } m) Marshal.ThrowExceptionForHR(v.SetMute(m, ref context));
            return 0;
        });

    private static T WithVolume<T>(string deviceId, Func<IAudioEndpointVolume, T> use)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDevice(deviceId, out var device));
            try
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                Marshal.ThrowExceptionForHR(device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var o));
                var volume = (IAudioEndpointVolume)o;
                try { return use(volume); }
                finally { Marshal.ReleaseComObject(volume); }
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private static AudioDevice Describe(IMMDevice device, AudioFlow flow)
    {
        device.GetId(out var id);
        Marshal.ThrowExceptionForHR(device.OpenPropertyStore(STGM_READ, out var store));
        try
        {
            var friendly = ReadString(store, PKEY_Device_FriendlyName);
            var desc = ReadString(store, PKEY_Device_DeviceDesc);
            var iface = ReadString(store, PKEY_DeviceInterface_FriendlyName);
            return new AudioDevice(id, flow, desc.Length > 0 ? desc : friendly, friendly, desc, iface);
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static string ReadString(IPropertyStore store, PROPERTYKEY key)
    {
        var k = key;
        if (store.GetValue(ref k, out var pv) != 0) return "";
        try { return pv.vt == VT_LPWSTR && pv.p != IntPtr.Zero ? Marshal.PtrToStringUni(pv.p) ?? "" : ""; }
        finally { PropVariantClear(ref pv); }
    }

    // ------------------------------------------------------------ COM interop

    private const int DEVICE_STATE_ACTIVE = 0x1;
    private const int STGM_READ = 0;
    private const int CLSCTX_ALL = 0x17;
    private const ushort VT_LPWSTR = 31;

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    private static readonly PROPERTYKEY PKEY_Device_DeviceDesc = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);
    private static readonly PROPERTYKEY PKEY_DeviceInterface_FriendlyName = new(new Guid("026e516e-b814-414b-83cd-856d6fef4822"), 2);

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY(Guid fmtid, int pid)
    {
        public Guid fmtid = fmtid;
        public int pid = pid;
    }

    /// <summary>Enough of PROPVARIANT for string values (24 bytes on x64, 16 on x86).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort reserved1, reserved2, reserved3;
        public IntPtr p;
        public IntPtr p2;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    /// <summary>Windows 7+ IPolicyConfig. Only SetDefaultEndpoint is used; the rest hold vtable slots.</summary>
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int def, IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int def, IntPtr defaultPeriod, IntPtr minPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
