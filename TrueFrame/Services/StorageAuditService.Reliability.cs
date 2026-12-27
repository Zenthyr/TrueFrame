using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace TrueFrame.Services;

public sealed partial class StorageAuditService
{
    /// <summary>Windows storage reliability counters (Admin). Fields a drive does not report stay null.</summary>
    private static ReliabilityData? ReadReliability(int diskNumber, List<string> notes)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage",
                $"SELECT * FROM MSFT_PhysicalDisk WHERE DeviceId='{diskNumber.ToString(CultureInfo.InvariantCulture)}'");
            using var disks = searcher.Get();
            foreach (ManagementObject disk in disks)
            {
                using (disk)
                {
                    using var related = disk.GetRelated("MSFT_StorageReliabilityCounter");
                    foreach (ManagementObject counter in related)
                    {
                        using (counter)
                        {
                            ulong? Read(string name) => counter[name] is { } value
                                ? Convert.ToUInt64(value, CultureInfo.InvariantCulture)
                                : null;
                            var temperature = Read("Temperature");
                            var wear = Read("Wear");
                            return new ReliabilityData(
                                temperature is > 0 and < 200 ? (int)temperature.Value : null,
                                wear is <= 255 ? (int)wear.Value : null,
                                Read("PowerOnHours"), Read("ReadErrorsUncorrected"), Read("WriteErrorsUncorrected"));
                        }
                    }
                }
            }
        }
        catch (ManagementException error) { notes.Add($"Disk {diskNumber}: health counters failed: {error.Message}"); }
        catch (COMException error) { notes.Add($"Disk {diskNumber}: health counters failed: {error.Message}"); }
        catch (UnauthorizedAccessException) { notes.Add($"Disk {diskNumber}: health counters denied."); }
        return null;
    }
}
