using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Reboot-needed changes, kept per user until Windows restarts. Display only: nothing is applied from it.</summary>
public sealed partial class TweakEngineService
{
    private sealed record RebootQueue(DateTimeOffset Boot, List<string> Ids);

    private string RebootFile => Path.Combine(_backup.UserStoreDirectory, "pending-reboot.json");

    // Fast Startup does not reset the tick count, which matches: it does not reload these settings either.
    private static DateTimeOffset BootTime => DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    public IReadOnlyList<string> LoadRebootQueue()
    {
        try
        {
            if (!File.Exists(RebootFile)) return Array.Empty<string>();
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, RebootFile);
            var saved = JsonSerializer.Deserialize<RebootQueue>(File.ReadAllText(RebootFile));
            return saved?.Ids is null || BootTime - saved.Boot > TimeSpan.FromMinutes(2)
                ? Array.Empty<string>() : saved.Ids;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("Reboot queue not loaded: " + ex.Message);
            return Array.Empty<string>();
        }
    }

    public void SaveRebootQueue(IEnumerable<string> ids)
    {
        if (!_privileges.CanWritePerUser) return; // kept in memory only
        try
        {
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, RebootFile);
            Directory.CreateDirectory(_backup.UserStoreDirectory);
            File.WriteAllText(RebootFile, JsonSerializer.Serialize(new RebootQueue(BootTime, ids.ToList())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine("Reboot queue not saved: " + ex.Message);
        }
    }
}
