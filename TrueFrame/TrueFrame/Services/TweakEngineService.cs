using System.IO;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public enum TweakState { NotApplied, Applied, Drifted, Unavailable, Locked }
public sealed record TweakResult(string Id, bool Success, string Message);
public sealed record BatchResult(bool RestorePointCreated, IReadOnlyList<TweakResult> Results);

public sealed partial class TweakEngineService
{
    private const string Ccs = @"SYSTEM\CurrentControlSet\";
    private const string NetClass = Ccs + @"Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";
    private readonly RegistryBackupService _backup;
    private readonly UndoJournalService _journal;
    private readonly RestorePointService _restorePoints;
    private readonly AntiCheatGuardService _guard;
    private readonly PrivilegeService _privileges;
    private const string Experimental = "Experimental: locked for normal apply. It needs an Auto-Bisect A/B result first.";
    private readonly List<TweakDefinition> _tweaks;
    public IReadOnlyList<TweakDefinition> Tweaks => _tweaks;

    public TweakEngineService(RegistryBackupService backup, RestorePointService restorePoints,
        AntiCheatGuardService guard, PrivilegeService privileges)
    {
        _privileges = privileges;
        _guard = guard;
        _backup = backup;
        _journal = new(backup.SystemStoreDirectory, backup.UserStoreDirectory, privileges);
        _restorePoints = restorePoints;
        // Embedded, so nobody can edit what the elevated process executes.
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tweaks.json")
            ?? throw new InvalidOperationException("tweaks.json is missing from the build.");
        var loaded = JsonSerializer.Deserialize<List<TweakDefinition>>(stream)!;
        if (loaded.Select(t => t.Id).Distinct().Count() != loaded.Count)
            throw new InvalidDataException("Duplicate tweak id.");
        foreach (var tweak in loaded)
            if (SnapshotPolicy.RejectDefinition(tweak) is { } reason)
                throw new InvalidDataException($"Tweak '{tweak.Id}': {reason}.");
        var favorites = LoadFavorites();
        _tweaks = loaded.Select(t => t with { IsFavorite = favorites.Contains(t.Id) }).ToList();
    }

    private string FavoritesFile => Path.Combine(_backup.UserStoreDirectory, "favorites.json");

    private HashSet<string> LoadFavorites()
    {
        try
        {
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, FavoritesFile);
            return File.Exists(FavoritesFile)
                ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(FavoritesFile)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            // A preference file must never stop the app from starting.
            System.Diagnostics.Debug.WriteLine("Favorites not loaded: " + ex.Message);
            return new();
        }
    }

    /// <summary>Stars or unstars a tweak. Saved per user; no elevation needed.</summary>
    public TweakResult SetFavorite(string id, bool favorite)
    {
        int index = _tweaks.FindIndex(t => t.Id == id);
        if (index < 0) return new(id, false, "Unknown tweak.");
        var gate = _privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed) return new(id, false, gate.Reason!);
        try
        {
            var ids = _tweaks.Where(t => t.IsFavorite && t.Id != id).Select(t => t.Id).ToList();
            if (favorite) ids.Add(id);
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, FavoritesFile);
            File.WriteAllText(FavoritesFile, JsonSerializer.Serialize(ids));
            _tweaks[index] = _tweaks[index] with { IsFavorite = favorite };
            return new(id, true, "Saved.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(id, false, ex.Message);
        }
    }

    public async Task<BatchResult> ApplyAsync(IEnumerable<string> ids)
    {
        var selected = ids.Distinct().Select(Find).ToList();
        if (selected.Count == 0) return new(false, Array.Empty<TweakResult>());
        var gates = selected.ToDictionary(t => t.Id, Gate);
        // Creating a restore point needs elevation; per-user changes are still covered by the snapshot.
        bool created = _privileges.IsElevated && gates.Values.Any(g => g.Allowed)
            && await _restorePoints.CreateAsync("TrueFrame tweak batch");
        bool safeMode = _guard.SafeMode;
        var results = await Task.Run(() =>
        {
            var before = AppliedIds(); // only tweaks this call newly applies can be undone by it
            return RecordUndo(selected.Select(t => gates[t.Id] is { Allowed: false } denied
                ? new TweakResult(t.Id, false, denied.Reason!)
                : ApplyOne(t, safeMode)).ToList(), before);
        });
        return new(created, results);
    }

    /// <summary>Whether this process may change the tweak, with the reason for a locked control.</summary>
    public CapabilityGate Gate(string id) => Gate(Find(id));

    private CapabilityGate Gate(TweakDefinition tweak)
    {
        var (machine, perUser) = SnapshotPolicy.Scope(tweak.Operations);
        return _privileges.Check(machine, perUser);
    }

    private TweakResult ApplyOne(TweakDefinition tweak, bool safeMode)
    {
        try
        {
            if (tweak.Risk == RiskLevel.Experimental) return new(tweak.Id, false, Experimental);
            var ops = Expand(tweak);
            if (ops.Count == 0) return new(tweak.Id, false, "Not available on this PC.");
            _backup.Apply(tweak with { Operations = ops }, safeMode);
            return new(tweak.Id, true, tweak.RequiresReboot ? "Applied; reboot needed." : "Applied.");
        }
        catch (Exception ex) { return new(tweak.Id, false, ex.Message); }
    }

    public TweakResult Revert(string id)
    {
        // All or nothing: never revert only the per-user half of a mixed tweak and report success.
        if (Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak && Gate(tweak) is { Allowed: false } denied)
            return new(id, false, denied.Reason!);
        var errors = _backup.Revert(id);
        return new(id, errors.Count == 0, errors.Count == 0 ? "Reverted." : string.Join("; ", errors));
    }

    public List<string> RevertAll() => _backup.RestoreAll();

    /// <summary>Whether a saved pre-change state exists, so there is something to revert.</summary>
    public bool HasSnapshot(string id) => _backup.GetEntries().Any(e => e.Owners.Contains(id));

    /// <summary>Drift is checked for registry and service values only.</summary>
    public TweakState GetState(string id)
    {
        var tweak = Find(id);
        // Without the right store (or hive) the true state cannot be read.
        if (!Gate(tweak).Allowed) return TweakState.Locked;
        var ops = Expand(tweak);
        if (ops.Count == 0) return TweakState.Unavailable;
        if (!_backup.GetEntries().Any(e => e.Owners.Contains(id))) return TweakState.NotApplied;
        return ops.All(Matches) ? TweakState.Applied : TweakState.Drifted;
    }

    private TweakDefinition Find(string id) => Tweaks.First(t => t.Id == id);

    private static bool Matches(TweakOperation op)
    {
        if (op.Type is OperationType.BcdEdit or OperationType.ScheduledTask) return true;
        if (op.Type == OperationType.UserRight) return UserRightNative.Has(op.Path) == op.Value.GetBoolean();
        if (op.Type == OperationType.GroupMember)
            return GroupMemberNative.IsMember(op.Path, op.Name) == op.Value.GetBoolean();
        if (op.Type == OperationType.AudioSetting)
            return AudioNative.Read(op.Path, op.Name) == op.Value.GetString();
        if (op.Type == OperationType.NetSetting)
            return NetSettingNative.Read(op.Path, op.Name).Equals(op.Value.GetString(), StringComparison.OrdinalIgnoreCase);
        if (op.Type == OperationType.PowerSetting) return PowerPlanNative.ReadAc(op.Path) == op.Value.GetUInt32();
        bool service = op.Type == OperationType.Service;
        var path = service ? @"HKLM\" + Ccs + @"Services\" + op.Path : op.Path;
        var parts = path.Split('\\', 2);
        var hive = parts[0] == "HKCU" ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(parts[1]);
        var actual = key?.GetValue(service ? "Start" : op.Name);
        if (actual is null) return false;
        return actual is int number
            ? number == unchecked((int)op.Value.GetInt64())
            : actual.ToString() == op.Value.ToString();
    }

    private static List<TweakOperation> Expand(TweakDefinition tweak)
    {
        var result = new List<TweakOperation>();
        foreach (var op in tweak.Operations)
        {
            if (op.Type == OperationType.Service)
            {
                using var key = Registry.LocalMachine.OpenSubKey(Ccs + @"Services\" + op.Path);
                if (key is not null) result.Add(op);
            }
            else if (op.Type == OperationType.ScheduledTask)
            {
                if (File.Exists(Path.Combine(Environment.SystemDirectory, "Tasks", op.Path.TrimStart('\\'))))
                    result.Add(op);
            }
            else if (op.Path is "{NIC}" or "{TCPIP}")
                result.AddRange(ExpandAdapters(op));
            else result.Add(op);
        }
        return result;
    }

    private static IEnumerable<TweakOperation> ExpandAdapters(TweakOperation op)
    {
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var adapters = Registry.LocalMachine.OpenSubKey(NetClass)!;
        foreach (var index in adapters.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
        {
            using var key = adapters.OpenSubKey(index)!;
            // 0x4 = physical adapter; skips VPN and virtual switches.
            if (key.GetValue("NetCfgInstanceId") is not string guid || !active.Contains(guid)
                || key.GetValue("Characteristics") is not int flags || (flags & 4) == 0) continue;
            if (op.Path == "{TCPIP}")
            {
                yield return op with { Path = $@"HKLM\{Ccs}Services\Tcpip\Parameters\Interfaces\{guid}" };
                continue;
            }
            using var param = key.OpenSubKey(@"Ndi\params\" + op.Name);
            if (op.OnlyIfPresent && param is null && key.GetValue(op.Name) is null) continue;
            var value = op.Value;
            var wanted = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (wanted == "@max")
            {
                if (param?.GetValue("max") is not string max) continue;
                value = JsonSerializer.SerializeToElement(max);
            }
            else if (wanted == "@min")
            {
                using var choices = param?.OpenSubKey("enum");
                var min = choices?.GetValueNames().Where(n => int.TryParse(n, out _)).MinBy(int.Parse);
                if (min is null) continue;
                value = JsonSerializer.SerializeToElement(min);
            }
            yield return op with { Path = $@"HKLM\{NetClass}\{index}", Value = value };
        }
    }
}
