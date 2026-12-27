using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrueFrame.Services;

/// <summary>
/// Backs OperationType.AudioSetting. Path is an endpoint id ("audiodg" for the process), Name is one of
/// format, exclusive, sysfx, loudness, visibility, process. IPolicyConfig is undocumented (verify).
/// </summary>
internal static class AudioNative
{
    private static readonly PropertyKey SysFx = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e", 5);
    private static readonly PropertyKey Exclusive = new("b3f8fa53-0004-438e-9003-51a46e139bfc", 3);
    private static readonly PropertyKey Loudness = new("fc52a749-4be9-4510-896e-966ba6525980", 3);
    private const ushort VtBool = 11, VtUi4 = 19;

    public static string Read(string path, string name) => name switch
    {
        "format" => Convert.ToBase64String(ReadFormat(path)),
        // Absent values read as the Windows default, so a restore writes that default.
        "exclusive" => (ReadValue(path, false, Exclusive, VtUi4) ?? 1).ToString(),
        "sysfx" => (ReadValue(path, true, SysFx, VtUi4) ?? 0).ToString(),
        "loudness" => (ReadValue(path, true, Loudness, VtBool)
            ?? throw new NotSupportedException("This driver does not expose Loudness Equalization.")) != 0 ? "1" : "0",
        "visibility" => DeviceState(path) == 2 ? "0" : "1",
        "process" => ReadProcess(),
        _ => throw new NotSupportedException($"Unknown audio setting '{name}'.")
    };

    public static void Write(string path, string name, string value)
    {
        switch (name)
        {
            case "format": WriteFormat(path, Convert.FromBase64String(value)); break;
            case "exclusive": WriteValue(path, false, Exclusive, VtUi4, uint.Parse(value)); break;
            case "sysfx": WriteValue(path, true, SysFx, VtUi4, uint.Parse(value)); break;
            case "loudness": WriteValue(path, true, Loudness, VtBool, value == "1" ? 0xFFFFu : 0u); break;
            case "visibility": WithPolicy(p => p.SetEndpointVisibility(path, value == "1" ? 1 : 0)); break;
            case "process": WriteProcess(value); break;
            default: throw new NotSupportedException($"Unknown audio setting '{name}'.");
        }
    }

    public static bool IsSysFxDisabled(string id)
    {
        try { return ReadValue(id, true, SysFx, VtUi4) == 1; }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return false; }
    }

    public static bool? IsLoudnessOn(string id)
    {
        try { return ReadValue(id, true, Loudness, VtBool) is uint v ? v != 0 : null; }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return null; }
    }

    /// <summary>48 kHz 24-bit in a layout the driver accepts in exclusive mode (packed, else 24-in-32).</summary>
    public static byte[] Build48k24(string id)
    {
        var current = ReadFormat(id);
        var channels = BitConverter.ToUInt16(current, 2);
        var mask = current.Length >= 40 ? BitConverter.ToUInt32(current, 20) : channels == 1 ? 4u : 3u;
        foreach (ushort container in new ushort[] { 24, 32 })
        {
            var align = (ushort)(channels * container / 8);
            var f = new byte[40];
            BitConverter.GetBytes((ushort)0xFFFE).CopyTo(f, 0);
            BitConverter.GetBytes(channels).CopyTo(f, 2);
            BitConverter.GetBytes(48000).CopyTo(f, 4);
            BitConverter.GetBytes(48000 * align).CopyTo(f, 8);
            BitConverter.GetBytes(align).CopyTo(f, 12);
            BitConverter.GetBytes(container).CopyTo(f, 14);
            BitConverter.GetBytes((ushort)22).CopyTo(f, 16);
            BitConverter.GetBytes((ushort)24).CopyTo(f, 18);
            BitConverter.GetBytes(mask).CopyTo(f, 20);
            new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray().CopyTo(f, 24);
            if (IsSupportedExclusive(id, f)) return f;
        }
        throw new NotSupportedException("The device rejected 24-bit 48000 Hz, or exclusive mode is disabled.");
    }

    private static T WithDevice<T>(string id, Func<IDevice, T> action)
    {
        var enumerator = (IEnumerator2)new EnumeratorCom();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDevice(id, out var device));
            try { return action(device); }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private static uint DeviceState(string id) => WithDevice(id, d =>
    {
        Marshal.ThrowExceptionForHR(d.GetState(out var state));
        return state;
    });

    private static bool IsSupportedExclusive(string id, byte[] format) => WithDevice(id, d =>
    {
        var iid = typeof(IClient).GUID;
        Marshal.ThrowExceptionForHR(d.Activate(ref iid, 23, IntPtr.Zero, out var instance));
        var buffer = Marshal.AllocCoTaskMem(format.Length);
        try
        {
            Marshal.Copy(format, 0, buffer, format.Length);
            return ((IClient)instance!).IsFormatSupported(1, buffer, IntPtr.Zero) == 0;
        }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
            Marshal.ReleaseComObject(instance!);
        }
    });

    private static void WithPolicy(Func<IPolicyConfig, int> action)
    {
        var policy = (IPolicyConfig)new PolicyConfigCom();
        try { Marshal.ThrowExceptionForHR(action(policy)); }
        finally { Marshal.ReleaseComObject(policy); }
    }

    private static byte[] ReadFormat(string id)
    {
        var bytes = Array.Empty<byte>();
        WithPolicy(p =>
        {
            var hr = p.GetDeviceFormat(id, 0, out var pointer);
            if (hr != 0) return hr;
            try
            {
                bytes = new byte[18 + (ushort)Marshal.ReadInt16(pointer, 16)];
                Marshal.Copy(pointer, bytes, 0, bytes.Length);
            }
            finally { Marshal.FreeCoTaskMem(pointer); }
            return 0;
        });
        return bytes;
    }

    private static void WriteFormat(string id, byte[] format)
    {
        var buffer = Marshal.AllocCoTaskMem(format.Length);
        try
        {
            Marshal.Copy(format, 0, buffer, format.Length);
            WithPolicy(p => p.SetDeviceFormat(id, buffer, buffer));
        }
        finally { Marshal.FreeCoTaskMem(buffer); }
        if (!ReadFormat(id).AsSpan().SequenceEqual(format))
            throw new InvalidOperationException("Windows did not keep the new audio format.");
    }

    private static uint? ReadValue(string id, bool effects, PropertyKey key, ushort type)
    {
        uint? result = null;
        WithPolicy(p =>
        {
            var hr = p.GetPropertyValue(id, effects ? 1 : 0, ref key, out var value);
            if (hr == unchecked((int)0x80070490)) return 0; // value not present
            if (hr != 0) return hr;
            if (value.Type == type) result = type == VtBool ? value.UInt32 & 0xFFFF : value.UInt32;
            _ = PropVariantClear(ref value);
            return 0;
        });
        return result;
    }

    private static void WriteValue(string id, bool effects, PropertyKey key, ushort type, uint number)
    {
        var value = new PropVariant { Type = type, UInt32 = number };
        WithPolicy(p => p.SetPropertyValue(id, effects ? 1 : 0, ref key, ref value));
    }

    // audiodg settings last until the process restarts, so the snapshot is tied to its PID.
    private static SafeProcessHandle? OpenAudioDg(int pid)
    {
        var handle = OpenProcess(0x1200, false, pid); // SET_INFORMATION | QUERY_LIMITED_INFORMATION
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        return null;
    }

    private static int? AudioDgPid()
    {
        var processes = System.Diagnostics.Process.GetProcessesByName("audiodg");
        int? pid = processes.Length > 0 ? processes[0].Id : null;
        foreach (var p in processes) p.Dispose();
        return pid;
    }

    private static string ReadProcess()
    {
        var pid = AudioDgPid() ?? throw new NotSupportedException("audiodg.exe is not running.");
        using var handle = OpenAudioDg(pid)
            ?? throw new NotSupportedException("Windows protects audiodg.exe; its priority cannot be changed.");
        var priority = GetPriorityClass(handle);
        if (priority == 0 || !GetProcessAffinityMask(handle, out var affinity, out _)) throw new Win32Exception();
        return $"{pid}|{priority}|{(ulong)affinity}";
    }

    public static string HighPriorityOffCore0()
    {
        var parts = ReadProcess().Split('|');
        ulong affinity = ulong.Parse(parts[2]), target = affinity & ~CoreZeroMask();
        return $"{parts[0]}|{0x80}|{(target == 0 ? affinity : target)}"; // HIGH_PRIORITY_CLASS
    }

    private static void WriteProcess(string value)
    {
        var parts = value.Split('|');
        var pid = int.Parse(parts[0]);
        if (AudioDgPid() != pid) return; // restarted: Windows defaults already apply
        using var handle = OpenAudioDg(pid) ?? throw new Win32Exception();
        if (!SetPriorityClass(handle, uint.Parse(parts[1])) ||
            !SetProcessAffinityMask(handle, (UIntPtr)ulong.Parse(parts[2])))
            throw new Win32Exception();
    }

    private static ulong CoreZeroMask()
    {
        uint length = 0;
        GetLogicalProcessorInformation(IntPtr.Zero, ref length);
        var buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformation(buffer, ref length)) throw new Win32Exception();
            for (var offset = 0; offset + 32 <= length; offset += 32) // x64 structure size
            {
                var mask = (ulong)Marshal.ReadInt64(buffer, offset);
                if (Marshal.ReadInt32(buffer, offset + 8) == 0 && (mask & 1) != 0) return mask;
            }
            return 1;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(SafeProcessHandle process, uint priority);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out UIntPtr mask, out UIntPtr system);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessAffinityMask(SafeProcessHandle process, UIntPtr mask);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint length);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(string format, uint pid) { FormatId = new Guid(format); PropertyId = pid; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint UInt32;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class EnumeratorCom { }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumerator2
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, IntPtr closest);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpoint, IntPtr mix);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out long def, out long min);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int effects,
            ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int effects,
            ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
