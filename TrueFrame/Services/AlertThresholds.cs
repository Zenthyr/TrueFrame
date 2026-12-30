namespace TrueFrame.Services;

/// <summary>The person's own limits. The defaults are rules of thumb, not vendor specifications.</summary>
public sealed record AlertThresholds
{
    public int GpuTempC { get; init; } = 90;
    public int HotspotDeltaC { get; init; } = 20;
    public int RamPurgeMb { get; init; } = 2048;
    public int PingMs { get; init; } = 100;
    public int LossPercent { get; init; } = 1;
    public int UptimeDays { get; init; } = 7;
    public int DiskFreeGb { get; init; } = 20;

    /// <summary>settings.json is user-editable, so every value is brought back into range on load.</summary>
    public AlertThresholds Clamp() => new()
    {
        GpuTempC = Math.Clamp(GpuTempC, 60, 105),
        HotspotDeltaC = Math.Clamp(HotspotDeltaC, 10, 40),
        RamPurgeMb = Math.Clamp(RamPurgeMb, 512, 16384),
        PingMs = Math.Clamp(PingMs, 10, 1000),
        LossPercent = Math.Clamp(LossPercent, 1, 50),
        UptimeDays = Math.Clamp(UptimeDays, 1, 60),
        DiskFreeGb = Math.Clamp(DiskFreeGb, 1, 500),
    };
}

/// <summary>Latest measurements. A null or missing value was not measured and raises nothing.</summary>
public sealed record AlertReadings
{
    public double? GpuTempC { get; init; }
    public double? HotspotDeltaC { get; init; }
    public double? GpuLoadPercent { get; init; }
    public double? PingMs { get; init; }
    public double? LossPercent { get; init; }
    public TimeSpan? Uptime { get; init; }
    public IReadOnlyList<(string Volume, double FreeGb)> Disks { get; init; } = [];
}

/// <summary>MessageKey is a localization key; {0} is the reading, {1} the limit, {2} the subject.</summary>
public sealed record Alert(string Id, string MessageKey, double Value, int Limit, string Subject = "");

public static class AlertEvaluator
{
    // The core-to-hotspot gap means little on an idle GPU; same cut-off as GpuHealthService.
    private const double MinimumLoadPercent = 80;

    public static IReadOnlyList<Alert> Evaluate(AlertReadings readings, AlertThresholds thresholds)
    {
        var limits = thresholds.Clamp();
        var alerts = new List<Alert>();

        void Above(string id, double? value, int limit)
        {
            if (value is { } v && double.IsFinite(v) && v >= limit)
                alerts.Add(new(id, "alert." + id, v, limit));
        }

        Above("gpuTemp", readings.GpuTempC, limits.GpuTempC);
        if (readings.GpuLoadPercent >= MinimumLoadPercent)
            Above("hotspotDelta", readings.HotspotDeltaC, limits.HotspotDeltaC);
        Above("ping", readings.PingMs, limits.PingMs);
        Above("loss", readings.LossPercent, limits.LossPercent);
        Above("uptime", readings.Uptime?.TotalDays, limits.UptimeDays);

        foreach (var (volume, free) in readings.Disks)
            if (double.IsFinite(free) && free >= 0 && free < limits.DiskFreeGb)
                alerts.Add(new("disk:" + volume, "alert.disk", free, limits.DiskFreeGb, volume));
        return alerts;
    }
}
