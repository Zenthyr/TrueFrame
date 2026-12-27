using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace TrueFrame.Services;

public enum CheckStatus { Pass, Warn, Fail, Unknown }
public sealed record ReadyCheck(string Name, CheckStatus Status, string Detail);

/// <summary>Read-only pre-game checklist. Pings only the given host, or the local gateway.</summary>
public sealed class MatchReadyService(Func<double?>? hottest = null, string? pingHost = null)
{
    public async Task<IReadOnlyList<ReadyCheck>> RunAsync(CancellationToken cancel = default)
    {
        var ping = PingAsync(cancel);
        var others = Task.Run(() => new[]
        {
            Safe("Power", Power), Safe("Temperature", Temperature), Safe("Windows Update", Update),
            Safe("Bluetooth mic", Headset), Safe("Disk space", Disk)
        }, cancel);
        var results = (await others).ToList();
        results.Insert(1, await ping);
        return results;
    }

    private static ReadyCheck Safe(string name, Func<ReadyCheck> check)
    {
        try { return check(); }
        catch (Exception ex) { return new ReadyCheck(name, CheckStatus.Unknown, ex.Message); }
    }

    private static ReadyCheck Power() => PowerSourceService.OnBattery
        ? new("Power", CheckStatus.Fail, "On battery.")
        : new("Power", CheckStatus.Pass, "Not on battery.");

    /// <summary>Highest live temperature; limit and distance-to-limit sensors are not temperatures.</summary>
    public static double? Hottest(IReadOnlyList<SensorReading> readings) => readings
        .Where(r => r.Type == SensorType.Temperature && r.Value is > 0 and < 150
            && !new[] { "Distance", "Warning", "Critical", "Limit" }
                .Any(word => r.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        .Select(r => (double?)r.Value).Max();

    private ReadyCheck Temperature() => hottest?.Invoke() is not { } t
        ? new("Temperature", CheckStatus.Unknown, "No sensor reading.")
        : new("Temperature", t >= 90 ? CheckStatus.Fail : t >= 80 ? CheckStatus.Warn : CheckStatus.Pass,
            $"Hottest sensor {t:0} °C.");

    public static IPAddress? Gateway() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().GatewayAddresses)
        .Select(g => g.Address)
        .FirstOrDefault(a => !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any));

    public static ReadyCheck Judge(string target, IReadOnlyList<long?> replies)
    {
        var ok = replies.Where(r => r.HasValue).Select(r => r!.Value).ToList();
        if (ok.Count == 0) return new("Ping", CheckStatus.Unknown, $"{target} did not answer (ICMP may be blocked).");
        int loss = (replies.Count - ok.Count) * 100 / replies.Count;
        double average = ok.Average();
        var status = loss >= 20 || average >= 150 ? CheckStatus.Fail
            : loss > 0 || average >= 80 ? CheckStatus.Warn : CheckStatus.Pass;
        return new("Ping", status, $"{target}: {average:0} ms, {loss}% loss (ICMP).");
    }

    private async Task<ReadyCheck> PingAsync(CancellationToken cancel)
    {
        try
        {
            var target = pingHost ?? Gateway()?.ToString();
            if (target is null) return new("Ping", CheckStatus.Unknown, "No gateway or host.");
            var sends = new List<Task<long?>>();
            for (int i = 0; i < 10; i++)
            {
                sends.Add(OnceAsync(target));
                await Task.Delay(150, cancel);
            }
            return Judge(pingHost is null ? "Gateway" : target, await Task.WhenAll(sends));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("Ping", CheckStatus.Unknown, ex.Message);
        }
    }

    public static async Task<long?> OnceAsync(string host)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 1000);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException) { return null; }
    }

    private static ReadyCheck Update()
    {
        const string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\";
        foreach (var path in new[] { @"WindowsUpdate\Auto Update\RebootRequired", @"Component Based Servicing\RebootPending" })
        {
            using var key = Registry.LocalMachine.OpenSubKey(root + path);
            if (key is not null) return new("Windows Update", CheckStatus.Warn, "A restart is pending.");
        }
        return new("Windows Update", CheckStatus.Pass, "No restart pending (downloads are not checked).");
    }

    private static ReadyCheck Disk()
    {
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        double gb = drive.AvailableFreeSpace / 1073741824.0;
        return new("Disk space", gb < 5 ? CheckStatus.Fail : gb < 20 ? CheckStatus.Warn : CheckStatus.Pass,
            $"{gb:0} GB free on the system drive.");
    }

    private static ReadyCheck Headset()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        IMMDevice? device = null;
        IPropertyStore? store = null;
        var value = default(PropVariant);
        try
        {
            // 1 = capture, 2 = communications role.
            if (enumerator.GetDefaultAudioEndpoint(1, 2, out device) != 0)
                return new("Bluetooth mic", CheckStatus.Pass, "No default microphone.");
            Marshal.ThrowExceptionForHR(device.OpenPropertyStore(0, out store));
            var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 24 };
            Marshal.ThrowExceptionForHR(store.GetValue(ref key, out value));
            var bus = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null;
            if (bus is null) return new("Bluetooth mic", CheckStatus.Unknown, "Microphone bus not reported.");
            return bus.Equals("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                ? new("Bluetooth mic", CheckStatus.Warn, "Default mic is Bluetooth hands-free; game audio may drop to mono.")
                : new("Bluetooth mic", CheckStatus.Pass, "Default mic is not Bluetooth hands-free.");
        }
        finally
        {
            PropVariantClear(ref value);
            if (store is not null) Marshal.ReleaseComObject(store);
            if (device is not null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public int Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int state, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, out IntPtr instance);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
