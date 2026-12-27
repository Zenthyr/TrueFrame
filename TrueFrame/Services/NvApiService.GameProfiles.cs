using System.IO;
using System.Text.Json;
using NvAPIWrapper.DRS;
using NvAPIWrapper.Native.Exceptions;
using NvAPIWrapper.Native.General;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Per-game driver (DRS) settings. Admin only: the snapshot in the system store is written before the driver,
/// so a standard user gets UnauthorizedAccessException and nothing changes.
/// </summary>
public sealed partial class NvApiService
{
    private const uint FrameRateLimit = 0x10835002;
    private const uint PreRenderLimit = 0x007BA09E;
    private const uint UllEnabled = 0x10835000;   // (verify) community ID
    private const uint UllPanelState = 0x0005F543; // (verify) community ID
    private const uint RebarFeature = 0x000F00BA;  // (verify) community ID
    private const uint RebarOptions = 0x000F00BB;  // (verify) community ID
    private const uint RebarSizeLimit = 0x000F00FF; // (verify) community ID, 8-byte binary
    private const uint AnselEnable = 0x1075D972;

    public sealed record SavedSetting(uint? Number, byte[]? Binary);

    public sealed record GameBackup
    {
        public bool CreatedProfile { get; set; }
        /// <summary>A null value means the profile did not set this before.</summary>
        public Dictionary<uint, SavedSetting?> Settings { get; init; } = new();
    }

    private string GameBackupFile => Path.Combine(Path.GetDirectoryName(_drsBackup)!, "nvidia_games.json");

    /// <summary>Writes Frame Rate Limiter V3 for one game, or for all games when processName is null.</summary>
    public int ApplyFrameCap(string? processName, int refreshHz)
    {
        int cap = FrameCap.ForRefreshRate(refreshHz);
        ApplyGameSettings(processName, new() { [FrameRateLimit] = (uint)cap });
        return cap;
    }

    public void RevertFrameCap(string? processName) => RevertGameSettings(processName, FrameRateLimit);

    /// <summary>
    /// Sets driver Low Latency Mode to Off only when Reflex is confirmed on. "Off" or "Unknown" undoes an
    /// earlier guard and otherwise leaves the driver alone. Returns true when the guard is active.
    /// </summary>
    public bool ApplyReflexGuard(GameProfile game)
    {
        if (game.Reflex != ReflexState.On)
        {
            RevertGameSettings(game.ProcessName, UllEnabled, UllPanelState, PreRenderLimit);
            return false;
        }
        ApplyGameSettings(game.ProcessName, new() { [UllEnabled] = 0u, [UllPanelState] = 0u, [PreRenderLimit] = 0u });
        return true;
    }

    /// <summary>
    /// Experimental: forces Resizable BAR for one game. It needs ReBAR enabled in the BIOS, and some games
    /// lose frame rate or stutter with it, so compare before keeping it.
    /// </summary>
    public void ApplyRebar(string processName, ulong sizeLimitBytes = 1UL << 30)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        if (sizeLimitBytes is < (1UL << 28) or > (1UL << 36))
            throw new ArgumentOutOfRangeException(nameof(sizeLimitBytes));
        ApplyGameSettings(processName, new()
        {
            [RebarFeature] = 1u, [RebarOptions] = 1u, [RebarSizeLimit] = BitConverter.GetBytes(sizeLimitBytes)
        });
    }

    public void RevertRebar(string processName) => RevertGameSettings(processName, RebarFeature, RebarOptions, RebarSizeLimit);

    /// <summary>Trade-off: turning Ansel off removes NVIDIA photo mode in that game.</summary>
    public void DisableAnsel(string processName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processName);
        ApplyGameSettings(processName, new() { [AnselEnable] = 0u });
    }

    public void RevertAnsel(string processName) => RevertGameSettings(processName, AnselEnable);

    /// <summary>Restores every per-game driver setting. Used by --restore-all.</summary>
    public void RevertGameProfiles()
    {
        var errors = new List<Exception>();
        foreach (var (key, backup) in LoadGameBackups())
        {
            try { RevertGameSettings(key.Length == 0 ? null : key, backup.Settings.Keys.ToArray()); }
            catch (Exception e) { errors.Add(new InvalidOperationException($"{key}: {e.Message}", e)); }
        }
        if (errors.Count > 0) throw new AggregateException("Some game driver profiles were not restored.", errors);
    }

    // "" is the global profile.
    private static string Executable(string? processName)
    {
        if (processName is null) return "";
        if (string.IsNullOrWhiteSpace(processName) || Path.GetFileName(processName) != processName
            || processName.IndexOfAny(new[] { '\\', '/' }) >= 0)
            throw new ArgumentException("Give a process name, not a path.", nameof(processName));
        var name = processName.ToLowerInvariant();
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name : name + ".exe";
    }

    private static string OwnProfileName(string exe) => "TrueFrame - " + exe;

    private static DriverSettingsProfile? FindProfile(DriverSettingsSession session, string exe)
    {
        if (exe.Length == 0) return session.CurrentGlobalProfile;
        try { return session.FindApplicationProfile(exe); }
        catch (NVIDIAApiException e) when (e.Status == Status.ExecutableNotFound) { return null; }
    }

    private static SavedSetting? Read(DriverSettingsProfile profile, uint id) =>
        profile.Settings.FirstOrDefault(s => s.SettingId == id)?.CurrentValue switch
        {
            null => null,
            uint number => new SavedSetting(number, null),
            byte[] binary => new SavedSetting(null, binary),
            var other => throw new NotSupportedException($"Setting 0x{id:X8} has unsupported type {other.GetType().Name}.")
        };

    private static void Write(DriverSettingsProfile profile, uint id, object value)
    {
        if (value is byte[] binary) profile.SetSetting(id, binary);
        else profile.SetSetting(id, (uint)value);
    }

    private static bool Same(SavedSetting? a, SavedSetting b) =>
        a is not null && a.Number == b.Number && (a.Binary ?? []).SequenceEqual(b.Binary ?? []);

    private void ApplyGameSettings(string? processName, Dictionary<uint, object> values)
    {
        var exe = Executable(processName);
        var backups = LoadGameBackups();
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = FindProfile(session, exe);
        if (!backups.TryGetValue(exe, out var backup)) backups[exe] = backup = new GameBackup();
        if (profile is null) backup.CreatedProfile = true;
        foreach (var id in values.Keys) // keep the first, original value
            if (!backup.Settings.ContainsKey(id)) backup.Settings[id] = profile is null ? null : Read(profile, id);
        SaveGameBackups(backups);
        if (profile is null)
        {
            profile = DriverSettingsProfile.CreateProfile(session, OwnProfileName(exe));
            ProfileApplication.CreateApplication(profile, exe);
        }
        foreach (var (id, value) in values) Write(profile, id, value);
        session.Save();
    }

    private void RevertGameSettings(string? processName, params uint[] ids)
    {
        var exe = Executable(processName);
        var backups = LoadGameBackups();
        if (!backups.TryGetValue(exe, out var backup)) return;
        var saved = ids.Where(backup.Settings.ContainsKey).ToList();
        if (saved.Count == 0) return;
        using var session = DriverSettingsSession.CreateAndLoad();
        var profile = FindProfile(session, exe);
        bool last = saved.Count == backup.Settings.Count;
        if (profile is not null)
        {
            if (last && backup.CreatedProfile && profile.Name == OwnProfileName(exe)) profile.Delete();
            else
                foreach (var id in saved)
                {
                    bool present = profile.Settings.Any(s => s.SettingId == id);
                    if (backup.Settings[id] is not { } original)
                    {
                        if (present) profile.DeleteSetting(id);
                        continue;
                    }
                    // Prefer the NVIDIA default when that is what was there; otherwise write the old value.
                    try { profile.RestoreSettingToDefault(id); }
                    catch (NVIDIAApiException) { /* no default for this setting; written below */ }
                    if (!Same(Read(profile, id), original))
                        Write(profile, id, (object?)original.Binary ?? original.Number!.Value);
                }
            session.Save();
        }
        foreach (var id in saved) backup.Settings.Remove(id);
        if (backup.Settings.Count == 0) backups.Remove(exe);
        SaveGameBackups(backups);
    }

    private Dictionary<string, GameBackup> LoadGameBackups()
    {
        var file = GameBackupFile;
        SnapshotPolicy.RejectLinks(Path.GetDirectoryName(file)!, file);
        return File.Exists(file)
            ? JsonSerializer.Deserialize<Dictionary<string, GameBackup>>(File.ReadAllText(file))
              ?? throw new InvalidDataException("nvidia_games.json is empty.")
            : new();
    }

    private void SaveGameBackups(Dictionary<string, GameBackup> backups)
    {
        var file = GameBackupFile;
        SnapshotPolicy.RejectLinks(Path.GetDirectoryName(file)!, file, file + ".tmp");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(backups));
        File.Move(file + ".tmp", file, overwrite: true);
    }
}
