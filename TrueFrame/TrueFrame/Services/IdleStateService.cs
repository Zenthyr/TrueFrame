using System.IO;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Experimental: stops the CPU from entering idle states while chosen games run. The list of games lives
/// in the admin-only system store, because it causes a machine-wide write (never profiles.json).
/// </summary>
public sealed class IdleStateService(RegistryBackupService backup, PrivilegeService privileges)
{
    private const string TweakId = "cpu:idle-disable";
    private const string ProcessorSubgroup = "54533251-82be-4824-96c1-47b60b740d00";
    private const string IdleDisableSetting = "5d76a2ca-e8c0-402f-a133-2158492d58ad";

    private string ListFile => Path.Combine(backup.SystemStoreDirectory, "idle-games.json");

    public bool IsEnabledFor(string processName) =>
        privileges.IsElevated && LoadList().Contains(processName, StringComparer.OrdinalIgnoreCase);

    /// <summary>Opts one game in or out. Off for every game until called.</summary>
    public void SetEnabled(string processName, bool enabled)
    {
        var gate = privileges.Check(writesMachine: true, writesPerUser: false);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
        var list = LoadList();
        list.RemoveAll(n => n.Equals(processName, StringComparison.OrdinalIgnoreCase));
        if (enabled) list.Add(processName);
        SnapshotPolicy.RejectLinks(backup.SystemStoreDirectory, ListFile);
        File.WriteAllText(ListFile, JsonSerializer.Serialize(list));
    }

    /// <summary>Changes the current plan's AC value. The old value is saved first.</summary>
    public void Disable(bool safeMode)
    {
        var scheme = PowerPlanNative.ActiveScheme();
        backup.Apply(new TweakDefinition
        {
            Id = TweakId,
            NameKey = TweakId,
            Risk = RiskLevel.Experimental,
            AntiCheatSafe = true,
            RequiresAdmin = true,
            Domain = TweakDomain.Cpu,
            Evidence = EvidenceTier.Anecdotal,
            ImprovesText = "Removes CPU idle-state wake-up delay while the game runs.",
            TradeOffText = "Much higher heat and power; boost clocks can drop, which can lower FPS. Task Manager shows 100% CPU.",
            Operations = new[]
            {
                new TweakOperation
                {
                    Type = OperationType.PowerSetting,
                    Path = $@"{scheme}\{ProcessorSubgroup}\{IdleDisableSetting}",
                    Name = "AC", Value = JsonSerializer.SerializeToElement(1u)
                }
            }
        }, safeMode);
    }

    /// <summary>Restores idle states. Does nothing unless this process changed or can see a change.</summary>
    public List<string> Restore() =>
        privileges.IsElevated && backup.GetEntries().Any(e => e.Owners.Contains(TweakId))
            ? backup.Revert(TweakId) : new();

    private List<string> LoadList()
    {
        if (!File.Exists(ListFile)) return new();
        SnapshotPolicy.RejectLinks(backup.SystemStoreDirectory, ListFile);
        try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListFile)) ?? new(); }
        catch (JsonException) { return new(); } // unreadable means no game is opted in
    }
}
