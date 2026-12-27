using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>P5.7.1: read-only audio audit. Needs no elevation and writes no Windows state.</summary>
public sealed partial class AudioAndInputService
{
    public sealed record AudioEndpoint(
        string Id, string Name, bool IsCapture, string Enumerator, Guid ContainerId, uint? FormFactor,
        int? SampleRate, int? Bits, int? Channels, bool? ExclusiveAllowed, bool SysFxDisabled,
        bool? SpatialActive, bool IsDefault, bool IsDefaultComms, string? ReadError)
    {
        public bool IsBluetooth => Enumerator.StartsWith("BTH", StringComparison.OrdinalIgnoreCase);
    }

    public enum AudioSeverity { Info, Warning }

    public sealed record AudioFinding(AudioSeverity Severity, string Code, string Message);

    public sealed record AudioAuditReport(
        IReadOnlyList<AudioEndpoint> Endpoints, IReadOnlyList<AudioFinding> Findings,
        double? AudioDgPeakCpuPercent, IReadOnlyList<string> VoiceApps);

    private static readonly string[] VoiceProcessNames =
    {
        "Discord", "DiscordPTB", "DiscordCanary", "obs64", "voicemeeter", "voicemeeter_x64",
        "voicemeeterpro", "voicemeeterpro_x64", "voicemeeter8", "voicemeeter8x64"
    };

    public Task<AudioAuditReport> RunAudioAuditAsync(CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var findings = new List<AudioFinding>();
            var endpoints = new List<AudioEndpoint>();
            try
            {
                endpoints = EnumerateEndpoints(cancellationToken);
                Evaluate(endpoints, findings);
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
            {
                findings.Add(new(AudioSeverity.Warning, "AUDIO_UNAVAILABLE",
                    $"Audio devices could not be read (is the Windows Audio service running?): {ex.Message}"));
            }

            var apps = FindVoiceApps();
            if (apps.Count > 0)
                findings.Add(new(AudioSeverity.Info, "VOICE_APPS",
                    $"Running: {string.Join(", ", apps)}. TrueFrame cannot read their internal sample rate; set it to match the Windows device."));

            var peak = await SampleAudioDgAsync(findings, cancellationToken).ConfigureAwait(false);
            return new AudioAuditReport(endpoints, findings, peak, apps);
        }, cancellationToken);

    private static void Evaluate(List<AudioEndpoint> endpoints, List<AudioFinding> findings)
    {
        var defaults = endpoints.Where(e => e.IsDefault || e.IsDefaultComms).ToList();
        var rates = defaults.Where(e => e.SampleRate is not null).ToList();
        if (rates.Select(e => e.SampleRate).Distinct().Count() > 1)
            findings.Add(new(AudioSeverity.Warning, "RATE_MISMATCH",
                "Default devices use different sample rates: " +
                string.Join("; ", rates.Select(e => $"{e.Name} {e.SampleRate} Hz"))));

        foreach (var e in defaults.Where(e => e.SampleRate is not null and not 48000 && !e.IsBluetooth))
            findings.Add(new(AudioSeverity.Info, "NOT_48K", $"{e.Name} runs at {e.SampleRate} Hz, not 48000 Hz."));

        // Opening a Bluetooth headset microphone moves the headset to the Hands-Free profile.
        foreach (var mic in defaults.Where(e => e.IsCapture && e.IsBluetooth))
        {
            var sharesOutput = defaults.Any(o => !o.IsCapture && o.ContainerId != Guid.Empty
                                                 && o.ContainerId == mic.ContainerId);
            findings.Add(sharesOutput
                ? new(AudioSeverity.Warning, "BT_HFP_TRAP",
                    $"{mic.Name} is a default microphone on the same Bluetooth headset as your output. Using it can drop playback to mono call quality. Pick a USB or built-in microphone.")
                : new(AudioSeverity.Info, "BT_MIC",
                    $"{mic.Name} is a Bluetooth microphone. Opening it switches that headset to call quality."));
        }

        foreach (var o in defaults.Where(e => !e.IsCapture && e.IsBluetooth && e.SampleRate is <= 16000))
            findings.Add(new(AudioSeverity.Warning, "BT_HFP_ACTIVE",
                $"{o.Name} is set as a default output at {o.SampleRate} Hz (Hands-Free). Select the stereo device."));

        foreach (var e in defaults.Where(e => e.SpatialActive == true))
            findings.Add(new(AudioSeverity.Info, "SPATIAL_ON",
                $"Spatial sound is active on {e.Name}. Do not stack it with a game's own HRTF."));

        foreach (var e in defaults.Where(e => e.ExclusiveAllowed == false))
            findings.Add(new(AudioSeverity.Info, "EXCLUSIVE_OFF", $"Exclusive mode is disabled on {e.Name}."));

        foreach (var e in endpoints.Where(e => e.ReadError is not null))
            findings.Add(new(AudioSeverity.Info, "DEVICE_PARTIAL", $"{e.Name}: {e.ReadError}"));
    }

    private static List<string> FindVoiceApps()
    {
        var found = new List<string>();
        foreach (var name in VoiceProcessNames)
        {
            var processes = Process.GetProcessesByName(name);
            if (processes.Length > 0) found.Add(name);
            foreach (var p in processes) p.Dispose();
        }
        return found;
    }

    // WMI is used because audiodg.exe usually refuses a direct process handle.
    private static async Task<double?> SampleAudioDgAsync(List<AudioFinding> findings, CancellationToken token)
    {
        try
        {
            double? peak = null;
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
                using var searcher = new ManagementObjectSearcher(
                    "SELECT PercentProcessorTime FROM Win32_PerfFormattedData_PerfProc_Process WHERE Name='audiodg'");
                using var results = searcher.Get();
                foreach (ManagementBaseObject row in results)
                    using (row)
                    {
                        var percent = Convert.ToDouble(row["PercentProcessorTime"]) / Environment.ProcessorCount;
                        peak = Math.Max(peak ?? 0, percent);
                    }
            }
            if (peak >= 5)
                findings.Add(new(AudioSeverity.Warning, "AUDIODG_CPU",
                    $"audiodg.exe peaked at {peak:F1}% total CPU in 3 samples. Audio enhancements are a likely cause."));
            return peak;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            findings.Add(new(AudioSeverity.Info, "AUDIODG_UNREADABLE", $"audiodg.exe CPU is unavailable: {ex.Message}"));
            return null;
        }
    }

    private static List<AudioEndpoint> EnumerateEndpoints(CancellationToken token)
    {
        var list = new List<AudioEndpoint>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            foreach (var flow in new[] { 0, 1 }) // eRender, eCapture
            {
                var defaultId = DefaultId(enumerator, flow, 0);
                var commsId = DefaultId(enumerator, flow, 2);
                Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, 1, out var collection));
                try
                {
                    Marshal.ThrowExceptionForHR(collection.GetCount(out var count));
                    for (uint i = 0; i < count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        Marshal.ThrowExceptionForHR(collection.Item(i, out var device));
                        try { list.Add(ReadEndpoint(device, flow == 1, defaultId, commsId)); }
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
        return list;
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow, int role)
    {
        var hr = enumerator.GetDefaultAudioEndpoint(flow, role, out var device);
        if (hr == unchecked((int)0x80070490)) return null; // no device
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            Marshal.ThrowExceptionForHR(device.GetId(out var id));
            return id;
        }
        finally { Marshal.ReleaseComObject(device); }
    }

    private static AudioEndpoint ReadEndpoint(IMMDevice device, bool capture, string? defaultId, string? commsId)
    {
        Marshal.ThrowExceptionForHR(device.GetId(out var id));
        string name = id, enumeratorName = "";
        Guid container = Guid.Empty;
        uint? formFactor = null;
        int? rate = null, bits = null, channels = null;
        bool? exclusive = null, spatial = null;
        var sysFxDisabled = false;
        string? error = null;

        try
        {
            Marshal.ThrowExceptionForHR(device.OpenPropertyStore(0, out var store)); // STGM_READ
            try
            {
                name = ReadString(store, DeviceFmt, 14) ?? id;
                enumeratorName = ReadString(store, DeviceFmt, 24) ?? "";
                container = ReadGuid(store, ContainerFmt, 2) ?? Guid.Empty;
                formFactor = ReadUInt(store, EndpointFmt, 0);
                sysFxDisabled = AudioNative.IsSysFxDisabled(id);
                // An absent value is the Windows default, which allows exclusive mode (verify).
                exclusive = ReadUInt(store, ExclusiveFmt, 3) is not 0u;
                (rate, bits, channels) = ReadDeviceFormat(store);
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch (COMException ex) { error = $"properties unreadable (0x{ex.HResult:X8})"; }

        if (!capture) spatial = ReadSpatial(device);

        return new AudioEndpoint(id, name, capture, enumeratorName, container, formFactor, rate, bits, channels,
            exclusive, sysFxDisabled, spatial,
            string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
            string.Equals(id, commsId, StringComparison.OrdinalIgnoreCase), error);
    }

    // A dynamic object count above zero means a spatial format is turned on (verify).
    private static bool? ReadSpatial(IMMDevice device)
    {
        var iid = typeof(ISpatialAudioClient).GUID;
        if (device.Activate(ref iid, 23, IntPtr.Zero, out var instance) != 0 || instance is null) return null;
        try
        {
            return ((ISpatialAudioClient)instance).GetMaxDynamicObjectCount(out var count) == 0 ? count > 0 : null;
        }
        catch (InvalidCastException) { return null; }
        finally { Marshal.ReleaseComObject(instance); }
    }

    private static readonly Guid DeviceFmt = new("a45c254e-df1c-4efd-8020-67d146a850e0");
    private static readonly Guid ContainerFmt = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c");
    private static readonly Guid EndpointFmt = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e");
    private static readonly Guid ExclusiveFmt = new("b3f8fa53-0004-438e-9003-51a46e139bfc");
    private static readonly Guid FormatFmt = new("f19f064d-082c-4e27-bc73-6882a1bb8e4c");

    private static T ReadProperty<T>(IPropertyStore store, Guid format, uint pid, Func<PropVariant, T> convert)
    {
        var key = new PropertyKey { FormatId = format, PropertyId = pid };
        Marshal.ThrowExceptionForHR(store.GetValue(ref key, out var value));
        try { return convert(value); }
        finally { _ = PropVariantClear(ref value); }
    }

    private static string? ReadString(IPropertyStore s, Guid f, uint p) =>
        ReadProperty(s, f, p, v => v.Type == 31 ? Marshal.PtrToStringUni(v.Pointer) : null);

    private static uint? ReadUInt(IPropertyStore s, Guid f, uint p) =>
        ReadProperty(s, f, p, v => v.Type == 19 ? v.UInt32 : (uint?)null);

    private static Guid? ReadGuid(IPropertyStore s, Guid f, uint p) =>
        ReadProperty(s, f, p, v => v.Type == 72 && v.Pointer != IntPtr.Zero
            ? Marshal.PtrToStructure<Guid>(v.Pointer) : (Guid?)null);

    private static (int?, int?, int?) ReadDeviceFormat(IPropertyStore store) =>
        ReadProperty(store, FormatFmt, 0, v =>
        {
            // VT_BLOB holding WAVEFORMATEX; UInt32 is the blob size.
            if (v.Type != 65 || v.UInt32 < 18 || v.BlobData == IntPtr.Zero) return ((int?)null, (int?)null, (int?)null);
            var tag = (ushort)Marshal.ReadInt16(v.BlobData, 0);
            int channels = Marshal.ReadInt16(v.BlobData, 2);
            var rate = Marshal.ReadInt32(v.BlobData, 4);
            int bits = Marshal.ReadInt16(v.BlobData, 14);
            if (tag == 0xFFFE && v.UInt32 >= 20) bits = Marshal.ReadInt16(v.BlobData, 18);
            return (rate, bits, channels);
        });

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(16)] public IntPtr BlobData;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant value);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsContext, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("BBF8E066-AAAA-49BE-9A4D-FD2A858EA27F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpatialAudioClient
    {
        [PreserveSig] int GetStaticObjectPosition(int type, out float x, out float y, out float z);
        [PreserveSig] int GetNativeStaticObjectTypeMask(out int mask);
        [PreserveSig] int GetMaxDynamicObjectCount(out uint value);
    }
}
