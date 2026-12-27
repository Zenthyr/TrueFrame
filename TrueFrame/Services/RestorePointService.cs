using System.Management;

namespace TrueFrame.Services;

public sealed class RestorePointService
{
    /// <summary>False if Windows made no new point (it allows one per 24 h by default).</summary>
    public Task<bool> CreateAsync(string description) => Task.Run(() =>
    {
        uint before = Latest();
        using var restore = new ManagementClass(@"\\.\root\default", "SystemRestore", null);
        using var args = restore.GetMethodParameters("CreateRestorePoint");
        args["Description"] = description;
        args["RestorePointType"] = 12;  // MODIFY_SETTINGS
        args["EventType"] = 100;        // BEGIN_SYSTEM_CHANGE
        using var result = restore.InvokeMethod("CreateRestorePoint", args, null);
        uint code = Convert.ToUInt32(result["ReturnValue"]);
        if (code != 0)
            throw new InvalidOperationException($"Restore point failed ({code}). Is System Protection on?");
        return Latest() > before;
    });

    private static uint Latest()
    {
        using var search = new ManagementObjectSearcher(@"root\default", "SELECT SequenceNumber FROM SystemRestore");
        using var results = search.Get();
        return results.Cast<ManagementObject>()
            .Select(o => Convert.ToUInt32(o["SequenceNumber"])).DefaultIfEmpty().Max();
    }
}
