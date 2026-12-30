using System.ComponentModel;
using System.Text.Json;
using N = TrueFrame.Services.DisplayConfigNative;

namespace TrueFrame.Services;

/// <summary>The value a display snapshot or apply operation carries.</summary>
public sealed record DisplayLayoutRequest(DisplayProfile Profile, bool Persist)
{
    public string Serialize() => JsonSerializer.Serialize(this);

    public static DisplayLayoutRequest Parse(string json)
    {
        var request = JsonSerializer.Deserialize<DisplayLayoutRequest>(json);
        return request is not null && DisplayProfileService.IsComplete(request.Profile)
            ? request : throw new JsonException("The saved display layout is incomplete.");
    }
}

/// <summary>One way Windows can drive a connected monitor.</summary>
public sealed record DisplayCandidate(string DevicePath, uint AdapterLow, int AdapterHigh, uint SourceId, uint TargetId);

/// <summary>Writes a layout with SetDisplayConfig. Only RegistryBackupService and the switcher call Apply.</summary>
public static class DisplayApplier
{
    /// <summary>
    /// Picks one desktop source per duplicate group. Throws when a monitor is missing or the graphics
    /// adapter cannot drive the combination.
    /// </summary>
    public static IReadOnlyList<(DisplayOutput Output, DisplayCandidate Candidate)> Plan(
        DisplayProfile profile, IReadOnlyList<DisplayCandidate> candidates)
    {
        var chosen = new List<(DisplayOutput, DisplayCandidate)>();
        var used = new HashSet<(uint, int, uint)>();
        foreach (var group in profile.Outputs.GroupBy(o => o.Group))
        {
            var options = group.Select(output =>
            {
                var own = candidates.Where(c => c.DevicePath.Equals(output.DevicePath, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return own.Count > 0 ? (Output: output, Own: own)
                    : throw new InvalidOperationException($"{output.Name} is not connected.");
            }).ToList();

            var source = options[0].Own
                .Select(c => (c.AdapterLow, c.AdapterHigh, c.SourceId))
                .Where(key => !used.Contains(key) && options.All(o =>
                    o.Own.Any(c => (c.AdapterLow, c.AdapterHigh, c.SourceId) == key)))
                .Cast<(uint, int, uint)?>()
                .FirstOrDefault()
                ?? throw new InvalidOperationException("Windows cannot drive this monitor combination now.");
            used.Add(source);
            foreach (var (output, own) in options)
                chosen.Add((output, own.First(c => (c.AdapterLow, c.AdapterHigh, c.SourceId) == source)));
        }
        return chosen;
    }

    /// <summary>
    /// Applies the layout. persist saves it in Windows' display database; without it a reboot brings
    /// the saved layout back.
    /// </summary>
    public static void Apply(DisplayProfile profile, bool persist)
    {
        var (all, _) = N.Query(N.AllPaths);
        var candidates = new List<DisplayCandidate>();
        var adapters = new Dictionary<(uint, int), N.Luid>();
        foreach (var path in all)
        {
            var target = path.Target;
            if (target.Available == 0) continue;
            var devicePath = N.TargetName(target.AdapterId, target.Id).DevicePath;
            if (string.IsNullOrEmpty(devicePath)) continue;
            adapters[(target.AdapterId.Low, target.AdapterId.High)] = target.AdapterId;
            candidates.Add(new DisplayCandidate(devicePath, target.AdapterId.Low, target.AdapterId.High,
                path.Source.Id, target.Id));
        }

        var paths = new List<N.Path>();
        var modes = new List<N.ModeInfo>();
        var sourceModes = new Dictionary<int, uint>();
        foreach (var (output, candidate) in Plan(profile, candidates))
        {
            var adapter = adapters[(candidate.AdapterLow, candidate.AdapterHigh)];
            if (!sourceModes.TryGetValue(output.Group, out uint sourceMode))
            {
                sourceMode = sourceModes[output.Group] = (uint)modes.Count;
                modes.Add(new N.ModeInfo
                {
                    InfoType = N.SourceModeType, Id = candidate.SourceId, AdapterId = adapter,
                    Source = new N.SourceMode
                    {
                        Width = output.Width, Height = output.Height, PixelFormat = output.PixelFormat,
                        X = output.X, Y = output.Y,
                    },
                });
            }

            uint targetMode = N.InvalidModeIndex;
            if (output.Signal is { } s)
            {
                targetMode = (uint)modes.Count;
                modes.Add(new N.ModeInfo
                {
                    InfoType = N.TargetModeType, Id = candidate.TargetId, AdapterId = adapter,
                    Target = new N.VideoSignal
                    {
                        PixelRate = s.PixelRate,
                        HSync = new N.Rational { Numerator = s.HSyncNumerator, Denominator = s.HSyncDenominator },
                        VSync = new N.Rational { Numerator = s.VSyncNumerator, Denominator = s.VSyncDenominator },
                        ActiveWidth = s.ActiveWidth, ActiveHeight = s.ActiveHeight,
                        TotalWidth = s.TotalWidth, TotalHeight = s.TotalHeight,
                        VideoStandard = s.VideoStandard, ScanLineOrdering = s.ScanLineOrdering,
                    },
                });
            }

            paths.Add(new N.Path
            {
                Flags = N.PathActive,
                Source = new N.PathSource { AdapterId = adapter, Id = candidate.SourceId, ModeIndex = sourceMode },
                Target = new N.PathTarget
                {
                    AdapterId = adapter, Id = candidate.TargetId, ModeIndex = targetMode,
                    OutputTechnology = output.OutputTechnology, Rotation = output.Rotation, Scaling = output.Scaling,
                    RefreshRate = new N.Rational
                    {
                        Numerator = output.RefreshNumerator, Denominator = output.RefreshDenominator,
                    },
                    ScanLineOrdering = output.ScanLineOrdering, Available = 1,
                },
            });
        }

        var pathArray = paths.ToArray();
        var modeArray = modes.ToArray();
        uint flags = N.UseSuppliedConfig;
        int Set(uint action) => N.SetDisplayConfig((uint)pathArray.Length, pathArray,
            (uint)modeArray.Length, modeArray, flags | action);

        if (Set(N.Validate) != 0)
        {
            flags |= N.AllowChanges; // let Windows adjust timings the driver no longer offers exactly
            int invalid = Set(N.Validate);
            if (invalid != 0) throw new Win32Exception(invalid);
        }
        int result = Set(N.ApplyConfig | (persist ? N.SaveToDatabase : 0));
        if (result != 0) throw new Win32Exception(result);
        ApplyScaling(profile, persist);
    }

    private static void ApplyScaling(DisplayProfile profile, bool restoring)
    {
        if (!DisplayDpi.Supported || profile.Outputs.All(o => o.DpiPercent is null)) return;
        var (active, _) = N.Query(N.OnlyActivePaths);
        var done = new HashSet<int>();
        var failures = new List<string>();
        foreach (var path in active)
        {
            var devicePath = N.TargetName(path.Target.AdapterId, path.Target.Id).DevicePath;
            var output = profile.Outputs.FirstOrDefault(o =>
                o.DevicePath.Equals(devicePath, StringComparison.OrdinalIgnoreCase));
            if (output?.DpiPercent is not { } percent || !done.Add(output.Group)) continue;
            try { DisplayDpi.Write(path.Source.AdapterId, path.Source.Id, percent); }
            catch (Exception ex) { failures.Add($"{output.Name}: {ex.Message}"); }
        }
        // A restore must keep its snapshot when anything failed; a new apply reports it afterwards.
        if (restoring && failures.Count > 0) throw new InvalidOperationException(string.Join(" ", failures));
    }
}
