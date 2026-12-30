using System.Runtime.InteropServices;

namespace TrueFrame.Services;

/// <summary>
/// Mute state of the "System Sounds" session on one playback device, through the documented Core Audio
/// session API. Backs OperationType.SystemSoundsMute. Per-user; needs no elevation.
/// </summary>
internal static class SystemSoundsNative
{
    private const int Render = 0, Console = 0, AllContexts = 23;

    /// <summary>Id of the default playback device. Throws when there is none.</summary>
    public static string DefaultDeviceId()
    {
        var enumerator = (IDeviceEnumerator)new DeviceEnumerator();
        try
        {
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(Render, Console, out var device));
            try
            {
                Marshal.ThrowExceptionForHR(device.GetId(out var id));
                return id;
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    public static bool Read(string deviceId)
    {
        bool muted = false;
        WithSystemSounds(deviceId, volume =>
        {
            Marshal.ThrowExceptionForHR(volume.GetMute(out muted));
        });
        return muted;
    }

    public static void Write(string deviceId, bool muted) => WithSystemSounds(deviceId, volume =>
    {
        var context = Guid.Empty;
        Marshal.ThrowExceptionForHR(volume.SetMute(muted, ref context));
    });

    private static void WithSystemSounds(string deviceId, Action<ISimpleAudioVolume> action)
    {
        var owned = new List<object>();
        T Own<T>(T instance) where T : class
        {
            owned.Add(instance);
            return instance;
        }
        try
        {
            var enumerator = Own((IDeviceEnumerator)new DeviceEnumerator());
            Marshal.ThrowExceptionForHR(enumerator.GetDevice(deviceId, out var device));
            Own(device);
            var iid = typeof(ISessionManager).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, AllContexts, IntPtr.Zero, out var activated));
            var manager = (ISessionManager)Own(activated);
            Marshal.ThrowExceptionForHR(manager.GetSessionEnumerator(out var sessions));
            Own(sessions);
            Marshal.ThrowExceptionForHR(sessions.GetCount(out int count));
            for (int i = 0; i < count; i++)
            {
                Marshal.ThrowExceptionForHR(sessions.GetSession(i, out var session));
                Own(session);
                // S_OK means this is the system sounds session; S_FALSE means it is not.
                if (session is ISessionControl control && control.IsSystemSoundsSession() == 0)
                {
                    action((ISimpleAudioVolume)session);
                    return;
                }
            }
            throw new InvalidOperationException("This playback device has no System Sounds session.");
        }
        finally
        {
            // A cast returns the same wrapper, so release each wrapper once.
            foreach (var instance in owned.Distinct()) Marshal.ReleaseComObject(instance);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int states, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionManager
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr session, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr session, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out ISessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    // IAudioSessionControl2: the first nine slots belong to IAudioSessionControl.
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid grouping);
        [PreserveSig] int SetGroupingParam(IntPtr grouping, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
