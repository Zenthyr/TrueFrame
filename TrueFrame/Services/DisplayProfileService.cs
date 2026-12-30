using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Exact timing of one monitor, so a profile can restore the same mode.</summary>
public sealed record DisplaySignal(
    ulong PixelRate, uint HSyncNumerator, uint HSyncDenominator, uint VSyncNumerator, uint VSyncDenominator,
    uint ActiveWidth, uint ActiveHeight, uint TotalWidth, uint TotalHeight, uint VideoStandard, uint ScanLineOrdering);

/// <summary>
/// One active monitor. DevicePath identifies it across reboots (adapter IDs do not). Outputs with the
/// same Group are duplicated screens. The primary display is the one at 0,0.
/// </summary>
public sealed record DisplayOutput(
    string DevicePath, string Name, int Group, int X, int Y, uint Width, uint Height, uint PixelFormat,
    uint RefreshNumerator, uint RefreshDenominator, uint Rotation, uint Scaling, uint ScanLineOrdering,
    uint OutputTechnology, DisplaySignal? Signal, int? DpiPercent = null)
{
    public bool IsPrimary => X == 0 && Y == 0;
    public double RefreshHz => RefreshDenominator == 0 ? 0 : (double)RefreshNumerator / RefreshDenominator;
}

public sealed record DisplayProfile(string Name, IReadOnlyList<DisplayOutput> Outputs);

/// <summary>
/// Captures, stores and compares display layouts in the per-user store. Changes no Windows state;
/// applying is done by DisplayLayoutSwitcher with a snapshot and Confirm-Keep.
/// </summary>
public sealed class DisplayProfileService(string userStoreDirectory, PrivilegeService privileges)
{
    public const int MaxNameLength = 40;
    private string FilePath => Path.Combine(userStoreDirectory, "display-profiles.json");

    /// <summary>The layout in use now. Throws Win32Exception when Windows refuses (e.g. remote sessions).</summary>
    public static DisplayProfile Capture(string name)
    {
        var (paths, modes) = DisplayConfigNative.Query(DisplayConfigNative.OnlyActivePaths);
        var groups = new Dictionary<(uint, int, uint), int>();
        var outputs = new List<DisplayOutput>();
        foreach (var path in paths)
        {
            var source = path.Source;
            var target = path.Target;
            if (source.ModeIndex >= modes.Length ||
                modes[source.ModeIndex].InfoType != DisplayConfigNative.SourceModeType)
                throw new InvalidOperationException("Windows returned an active display without a desktop mode.");
            var desktop = modes[source.ModeIndex].Source;

            DisplaySignal? signal = null;
            if (target.ModeIndex < modes.Length &&
                modes[target.ModeIndex].InfoType == DisplayConfigNative.TargetModeType)
            {
                var v = modes[target.ModeIndex].Target;
                signal = new DisplaySignal(v.PixelRate, v.HSync.Numerator, v.HSync.Denominator,
                    v.VSync.Numerator, v.VSync.Denominator, v.ActiveWidth, v.ActiveHeight,
                    v.TotalWidth, v.TotalHeight, v.VideoStandard, v.ScanLineOrdering);
            }

            var key = (source.AdapterId.Low, source.AdapterId.High, source.Id);
            if (!groups.TryGetValue(key, out int group)) groups[key] = group = groups.Count;

            var info = DisplayConfigNative.TargetName(target.AdapterId, target.Id);
            if (string.IsNullOrEmpty(info.DevicePath))
                throw new InvalidOperationException("A display has no device path, so it cannot be recognised later.");
            var label = string.IsNullOrWhiteSpace(info.FriendlyName) ? "Built-in or unnamed display" : info.FriendlyName;

            outputs.Add(new DisplayOutput(info.DevicePath, label, group, desktop.X, desktop.Y,
                desktop.Width, desktop.Height, desktop.PixelFormat, target.RefreshRate.Numerator,
                target.RefreshRate.Denominator, target.Rotation, target.Scaling, target.ScanLineOrdering,
                target.OutputTechnology, signal, DisplayDpi.Read(source.AdapterId, source.Id)));
        }
        return new DisplayProfile(name.Trim(), outputs);
    }

    /// <summary>Device paths of every monitor plugged in now, active or not.</summary>
    public static IReadOnlySet<string> ConnectedDevicePaths()
    {
        var (paths, _) = DisplayConfigNative.Query(DisplayConfigNative.AllPaths);
        var connected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<(uint, int, uint)>();
        foreach (var path in paths)
        {
            var target = path.Target;
            if (target.Available == 0 || !seen.Add((target.AdapterId.Low, target.AdapterId.High, target.Id)))
                continue;
            var devicePath = DisplayConfigNative.TargetName(target.AdapterId, target.Id).DevicePath;
            if (!string.IsNullOrEmpty(devicePath)) connected.Add(devicePath);
        }
        return connected;
    }

    /// <summary>Names of the profile's monitors that are not plugged in.</summary>
    public static IReadOnlyList<string> Missing(DisplayProfile profile, IReadOnlySet<string> connected) =>
        profile.Outputs.Where(o => !connected.Contains(o.DevicePath)).Select(o => o.Name).ToList();

    /// <summary>Plain-English preview of what applying the profile would change. Empty when it is in use.</summary>
    public static IReadOnlyList<string> Differences(DisplayProfile profile, DisplayProfile current)
    {
        var changes = new List<string>();
        var now = current.Outputs.ToDictionary(o => o.DevicePath, StringComparer.OrdinalIgnoreCase);
        foreach (var wanted in profile.Outputs)
        {
            if (!now.TryGetValue(wanted.DevicePath, out var have))
            {
                changes.Add($"{wanted.Name}: turns on.");
                continue;
            }
            if (have.Width != wanted.Width || have.Height != wanted.Height)
                changes.Add($"{wanted.Name}: {have.Width}×{have.Height} → {wanted.Width}×{wanted.Height}.");
            if (Math.Abs(have.RefreshHz - wanted.RefreshHz) > 0.01)
                changes.Add($"{wanted.Name}: {have.RefreshHz:0.##} Hz → {wanted.RefreshHz:0.##} Hz.");
            if (have.IsPrimary != wanted.IsPrimary)
                changes.Add($"{wanted.Name}: {(wanted.IsPrimary ? "becomes" : "is no longer")} the primary display.");
            else if (have.X != wanted.X || have.Y != wanted.Y)
                changes.Add($"{wanted.Name}: moves to {wanted.X},{wanted.Y}.");
            if (have.Rotation != wanted.Rotation) changes.Add($"{wanted.Name}: rotation changes.");
            if (wanted.DpiPercent is { } scale && have.DpiPercent is { } currentScale && scale != currentScale)
                changes.Add($"{wanted.Name}: scaling {currentScale}% → {scale}%.");
            if (have.Scaling != wanted.Scaling) changes.Add($"{wanted.Name}: image scaling mode changes.");
        }
        foreach (var have in current.Outputs)
            if (!profile.Outputs.Any(o => o.DevicePath.Equals(have.DevicePath, StringComparison.OrdinalIgnoreCase)))
                changes.Add($"{have.Name}: turns off.");
        // Same monitors can still switch between extend and duplicate.
        if (changes.Count == 0 && !Clones(profile).SetEquals(Clones(current)))
            changes.Add("Duplicate / extend arrangement changes.");
        return changes;

        static HashSet<string> Clones(DisplayProfile p) => p.Outputs.GroupBy(o => o.Group)
            .Select(g => string.Join('|', g.Select(o => o.DevicePath.ToUpperInvariant()).Order(StringComparer.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A missing file gives no profiles; error says why when the file is damaged.</summary>
    public IReadOnlyList<DisplayProfile> Load(out string error)
    {
        error = "";
        try
        {
            if (!File.Exists(FilePath)) return [];
            SnapshotPolicy.RejectLinks(userStoreDirectory, FilePath);
            var profiles = JsonSerializer.Deserialize<List<DisplayProfile>>(File.ReadAllText(FilePath)) ?? [];
            if (profiles.Any(p => !IsComplete(p)))
                throw new JsonException("A display profile is incomplete.");
            return profiles;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return [];
        }
    }

    public static bool IsComplete(DisplayProfile? p) =>
        p is not null && !string.IsNullOrWhiteSpace(p.Name) && p.Outputs is { Count: > 0 } &&
        p.Outputs.All(o => o is not null && !string.IsNullOrEmpty(o.DevicePath) && o.Width > 0 && o.Height > 0) &&
        p.Outputs.Select(o => o.DevicePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == p.Outputs.Count;

    /// <summary>Adds the profile or replaces the one with the same name. Returns false with the reason.</summary>
    public bool Save(DisplayProfile profile, out string error)
    {
        var name = profile.Name.Trim();
        if (name.Length is 0 or > MaxNameLength)
        {
            error = $"Use a name of 1 to {MaxNameLength} characters.";
            return false;
        }
        if (profile.Outputs.Count == 0)
        {
            error = "No active display was found.";
            return false;
        }
        return Change(list =>
        {
            list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            list.Add(profile with { Name = name });
        }, out error);
    }

    public bool Delete(string name, out string error) =>
        Change(list => list.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)), out error);

    private bool Change(Action<List<DisplayProfile>> edit, out string error)
    {
        var gate = privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed)
        {
            error = gate.Reason ?? "";
            return false;
        }
        var list = Load(out error).ToList();
        if (error.Length > 0) return false; // never overwrite a file that could not be read
        try
        {
            edit(list);
            Directory.CreateDirectory(userStoreDirectory);
            var temporary = FilePath + ".tmp";
            SnapshotPolicy.RejectLinks(userStoreDirectory);
            if (File.Exists(temporary)) File.Delete(temporary);
            File.WriteAllText(temporary, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }
}
