namespace TrueFrame.Services;

public sealed record AlertReadResult(AlertReadings Readings, IReadOnlyList<string> Errors);

/// <summary>Takes one local reading when asked. No background polling and no network traffic.</summary>
public sealed class AlertReadingSource(Func<IReadOnlyList<GpuHealth>> gpus, Func<IReadOnlyList<RouteRecord>> routes,
    Func<TimeSpan> uptime, Func<IReadOnlyList<(string Volume, double FreeGb)>> disks, Func<DateTime> now)
{
    // An older ping sample says nothing about the line today.
    private static readonly TimeSpan RouteAge = TimeSpan.FromHours(24);

    public AlertReadResult Read()
    {
        var errors = new List<string>();
        T? Try<T>(string name, Func<T> read)
        {
            try { return read(); }
            catch (Exception ex) // a missing sensor or locked drive must not stop the other checks
            {
                errors.Add($"{name}: {ex.Message}");
                return default;
            }
        }

        var health = Try("GPU", gpus) ?? [];
        var loaded = health.Where(g => g.Load >= 80 && g.Delta is not null).MaxBy(g => g.Delta);
        var latest = (Try("Ping history", routes) ?? [])
            .Where(r => now() - r.Time <= RouteAge).MaxBy(r => r.Time);

        return new(new AlertReadings
        {
            GpuTempC = health.Max(g => g.Core),
            HotspotDeltaC = loaded?.Delta,
            GpuLoadPercent = loaded?.Load,
            PingMs = latest?.AvgMs,
            LossPercent = latest?.LossPercent,
            Uptime = Try<TimeSpan?>("Uptime", () => uptime()),
            Disks = Try("Disks", disks) ?? [],
        }, errors);
    }

    public static IReadOnlyList<(string Volume, double FreeGb)> FixedDisks()
    {
        var result = new List<(string, double)>();
        foreach (var drive in System.IO.DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == System.IO.DriveType.Fixed && drive.IsReady)
                    result.Add((drive.Name.TrimEnd('\\'), drive.AvailableFreeSpace / (double)(1L << 30)));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"{drive.Name}: {ex.Message}");
            }
        }
        return result;
    }
}
