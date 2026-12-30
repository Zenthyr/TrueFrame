using System.ComponentModel;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>The part of the Windows Connecting and Configuring Displays (CCD) API. Needs no elevation.</summary>
internal static class DisplayConfigNative
{
    public const uint AllPaths = 0x1, OnlyActivePaths = 0x2;
    public const uint SourceModeType = 1, TargetModeType = 2;
    public const uint PathActive = 0x1, InvalidModeIndex = 0xFFFFFFFF;
    private const int InsufficientBuffer = 122;
    private const uint GetTargetName = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rational { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathSource { public Luid AdapterId; public uint Id; public uint ModeIndex; public uint StatusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    public struct PathTarget
    {
        public Luid AdapterId;
        public uint Id;
        public uint ModeIndex;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public Rational RefreshRate;
        public uint ScanLineOrdering;
        public int Available; // Win32 BOOL
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Path { public PathSource Source; public PathTarget Target; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SourceMode { public uint Width; public uint Height; public uint PixelFormat; public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoSignal
    {
        public ulong PixelRate;
        public Rational HSync;
        public Rational VSync;
        public uint ActiveWidth;
        public uint ActiveHeight;
        public uint TotalWidth;
        public uint TotalHeight;
        public uint VideoStandard;
        public uint ScanLineOrdering;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    public struct ModeInfo
    {
        [FieldOffset(0)] public uint InfoType;
        [FieldOffset(4)] public uint Id;
        [FieldOffset(8)] public Luid AdapterId;
        [FieldOffset(16)] public VideoSignal Target; // union with Source
        [FieldOffset(16)] public SourceMode Source;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInfoHeader { public uint Type; public uint Size; public Luid AdapterId; public uint Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TargetDeviceName
    {
        public DeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    public const uint UseSuppliedConfig = 0x20, Validate = 0x40, ApplyConfig = 0x80,
        SaveToDatabase = 0x200, AllowChanges = 0x400;

    // Undocumented DisplayConfig types for per-monitor scaling; used only on tested builds.
    private const uint GetDpiScaleType = unchecked((uint)-3), SetDpiScaleType = unchecked((uint)-4);

    [StructLayout(LayoutKind.Sequential)]
    public struct DpiScaleGet { public DeviceInfoHeader Header; public int Minimum; public int Current; public int Maximum; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DpiScaleSet { public DeviceInfoHeader Header; public int Relative; }

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern int SetDisplayConfig(uint pathCount, [In] Path[] paths, uint modeCount,
        [In] ModeInfo[] modes, uint flags);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true)]
    private static extern int GetDpi(ref DpiScaleGet request);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigSetDeviceInfo(ref DpiScaleSet request);

    public static int GetDpiScale(Luid adapter, uint sourceId, out DpiScaleGet scale)
    {
        scale = new DpiScaleGet
        {
            Header = new DeviceInfoHeader
            {
                Type = GetDpiScaleType, Size = (uint)Marshal.SizeOf<DpiScaleGet>(), AdapterId = adapter, Id = sourceId,
            },
        };
        return GetDpi(ref scale);
    }

    public static int SetDpiScale(Luid adapter, uint sourceId, int relative)
    {
        var request = new DpiScaleSet
        {
            Header = new DeviceInfoHeader
            {
                Type = SetDpiScaleType, Size = (uint)Marshal.SizeOf<DpiScaleSet>(), AdapterId = adapter, Id = sourceId,
            },
            Relative = relative,
        };
        return DisplayConfigSetDeviceInfo(ref request);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] Path[] paths,
        ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topologyId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);

    public static (Path[] Paths, ModeInfo[] Modes) Query(uint flags)
    {
        // The topology can change between sizing and querying, so retry a few times.
        for (int attempt = 0; ; attempt++)
        {
            int result = GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount);
            if (result != 0) throw new Win32Exception(result);
            var paths = new Path[pathCount];
            var modes = new ModeInfo[modeCount];
            result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == InsufficientBuffer && attempt < 3) continue;
            if (result != 0) throw new Win32Exception(result);
            Array.Resize(ref paths, (int)pathCount);
            Array.Resize(ref modes, (int)modeCount);
            return (paths, modes);
        }
    }

    public static TargetDeviceName TargetName(Luid adapter, uint targetId)
    {
        var request = new TargetDeviceName
        {
            Header = new DeviceInfoHeader
            {
                Type = GetTargetName, Size = (uint)Marshal.SizeOf<TargetDeviceName>(),
                AdapterId = adapter, Id = targetId,
            },
        };
        int result = DisplayConfigGetDeviceInfo(ref request);
        if (result != 0) throw new Win32Exception(result);
        return request;
    }
}
