using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public enum KnownGoodResetAction { Write, Delete, Blocked }

/// <summary>One preview row. Current and Saved show what changes; Reason says why a row cannot be reset.</summary>
public sealed record KnownGoodResetRow(string Key, KnownGoodItem Item, KnownGoodResetAction Action, string Reason,
    bool NeedsReboot);

public sealed record KnownGoodResetResult(string Key, bool Success, string Message);
public sealed record KnownGoodUndoRow(string Owner, string Label);

/// <summary>
/// Puts selected settings back to the saved baseline. Each reset is saved first under its own owner, so it
/// can be undone alone. A setting another change already holds is left to that change's Revert, because the
/// value from just before this reset could not be restored.
/// </summary>
public sealed class KnownGoodResetService
{
    public const string OwnerPrefix = "knowngood:";
    private const int MaxText = 1024;

    private readonly Func<CancellationToken, KnownGoodReport> _compare;
    private readonly IKnownGoodStore _store;
    private readonly Func<string, TweakDefinition?> _find;
    private readonly Func<bool> _safeMode;

    public KnownGoodResetService(KnownGoodService knownGood, RegistryBackupService backup,
        Func<string, TweakDefinition?> find, AntiCheatGuardService guard, PrivilegeService privileges)
        : this(knownGood.Compare, new BackupStore(backup, privileges), find, () => guard.SafeMode) { }

    internal KnownGoodResetService(Func<CancellationToken, KnownGoodReport> compare, IKnownGoodStore store,
        Func<string, TweakDefinition?> find, Func<bool> safeMode)
    {
        _compare = compare;
        _store = store;
        _find = find;
        _safeMode = safeMode;
    }

    public static string KeyOf(TweakOperation operation) =>
        $"{operation.Type}|{operation.Path}|{operation.Name}".ToUpperInvariant();

    public static string OwnerOf(string key) =>
        OwnerPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];

    /// <summary>The diff to show before resetting. Changes nothing.</summary>
    public IReadOnlyList<KnownGoodResetRow> Preview(CancellationToken token = default) =>
        _compare(token).Items.Where(i => i.Status == KnownGoodStatus.Differs).Select(Plan).ToList();

    /// <summary>Resets only the given preview rows, and only those still matching what the person saw.</summary>
    public IReadOnlyList<KnownGoodResetResult> Reset(IReadOnlyList<KnownGoodResetRow> selected,
        CancellationToken token = default)
    {
        var fresh = Preview(token).ToDictionary(r => r.Key, StringComparer.Ordinal);
        var results = new List<KnownGoodResetResult>();
        foreach (var shown in selected)
        {
            token.ThrowIfCancellationRequested();
            if (!fresh.TryGetValue(shown.Key, out var row) || !SameValue(row.Item.Current, shown.Item.Current)
                || !SameValue(row.Item.Saved, shown.Item.Saved))
            {
                results.Add(new(shown.Key, false, "Changed since the preview. Compare again."));
                continue;
            }
            if (row.Action == KnownGoodResetAction.Blocked)
            {
                results.Add(new(row.Key, false, row.Reason));
                continue;
            }
            try
            {
                var definition = Definition(row);
                if (row.Action == KnownGoodResetAction.Delete) _store.Remove(definition, _safeMode());
                else _store.Apply(definition, _safeMode());
                results.Add(new(row.Key, true, ""));
            }
            catch (Exception ex) // one failed setting must not stop the others
            {
                results.Add(new(row.Key, false, ex.Message));
            }
        }
        return RecordUndo(results, selected);
    }

    /// <summary>One Reset is one Ctrl+Z batch. A journal failure never fails the reset; it is reported on its rows.</summary>
    private List<KnownGoodResetResult> RecordUndo(List<KnownGoodResetResult> results,
        IReadOnlyList<KnownGoodResetRow> selected)
    {
        var done = results.Where(r => r.Success).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        if (done.Count == 0) return results;
        try
        {
            var rows = selected.Where(r => done.Contains(r.Key)).DistinctBy(r => r.Key).ToList();
            var machine = rows.Where(r => !_store.IsPerUser(r.Item.Operation)).Select(r => OwnerOf(r.Key)).ToList();
            var perUser = rows.Where(r => _store.IsPerUser(r.Item.Operation)).Select(r => OwnerOf(r.Key)).ToList();
            _store.Record(machine, perUser);
            return results;
        }
        catch (Exception ex)
        {
            var warning = "Undo history was not saved: " + ex.Message;
            return results.Select(r => r.Success ? r with { Message = warning } : r).ToList();
        }
    }

    /// <summary>Resets that can still be undone, one row for each.</summary>
    public IReadOnlyList<KnownGoodUndoRow> Undoable() => _store.Held()
        .Where(h => h.Owner.StartsWith(OwnerPrefix, StringComparison.Ordinal))
        .DistinctBy(h => h.Owner).Select(h => new KnownGoodUndoRow(h.Owner, h.Label)).ToList();

    /// <summary>Returns what failed; empty means the value from before the reset is back.</summary>
    public IReadOnlyList<string> UndoOwner(string owner) =>
        owner.StartsWith(OwnerPrefix, StringComparison.Ordinal) ? _store.Revert(owner) : [];

    public IReadOnlyList<string> UndoAll() => Undoable().SelectMany(r => _store.Revert(r.Owner)).ToList();

    private KnownGoodResetRow Plan(KnownGoodItem item)
    {
        var operation = item.Operation;
        var key = KeyOf(operation);
        var tweaks = item.TweakIds.Select(_find).ToList();
        bool reboot = tweaks.Any(t => t?.RequiresReboot == true);
        KnownGoodResetRow Blocked(string reason) => new(key, item, KnownGoodResetAction.Blocked, reason, reboot);

        if (item.Saved is not { } saved) return Blocked("Not in the baseline.");
        if (tweaks.Count == 0 || tweaks.Any(t => t is null)) return Blocked("No longer in the tweak list.");
        if (operation.Type == OperationType.FirewallRule) return Blocked("Use the tweak itself for firewall rules.");
        if (_store.Refusal(operation) is { } refusal) return Blocked(refusal);
        if (_safeMode() && tweaks.Any(t => !t!.AntiCheatSafe)) return Blocked("Blocked by Anti-Cheat Safe Mode.");
        if (_store.IsHeld(operation))
            return Blocked("TrueFrame already holds the original of this setting. Revert that change first.");
        if (!saved.Existed)
            return operation.Type is OperationType.Registry
                ? new(key, item, KnownGoodResetAction.Delete, "", reboot)
                : Blocked("The baseline has no value here, and only registry values can be removed.");
        return Valid(operation, saved)
            ? new(key, item, KnownGoodResetAction.Write, "", reboot)
            : Blocked("The saved value does not have the expected form.");
    }

    // known-good.json is user-writable and a reset may run elevated: accept only the form the list itself writes.
    private static bool Valid(TweakOperation operation, KnownGoodValue saved)
    {
        if (saved.Value is not { } value) return false;
        bool Flag() => value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        bool Text(JsonElement e) => e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= MaxText;
        bool Number(long min, long max) => value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var n) && n >= min && n <= max;

        switch (operation.Type)
        {
            case OperationType.Service:
                return Number(2, 4);
            case OperationType.GroupMember or OperationType.UserRight or OperationType.ScheduledTask
                or OperationType.MemoryCompression or OperationType.DefenderExclusion:
                return Flag();
            case OperationType.AudioSetting or OperationType.NetSetting or OperationType.BcdEdit:
                return Text(value);
            case OperationType.PowerSetting:
                return Number(0, uint.MaxValue);
            case OperationType.Registry:
                if (saved.Kind != operation.ValueKind) return false;
                return saved.Kind switch
                {
                    RegistryValueKind.DWord => Number(int.MinValue, uint.MaxValue),
                    RegistryValueKind.QWord => Number(long.MinValue, long.MaxValue),
                    RegistryValueKind.String or RegistryValueKind.ExpandString => Text(value),
                    RegistryValueKind.MultiString => value.ValueKind == JsonValueKind.Array
                        && value.GetArrayLength() <= 128 && value.EnumerateArray().All(Text),
                    RegistryValueKind.Binary => Text(value) && value.TryGetBytesFromBase64(out _),
                    _ => false
                };
            default:
                return false;
        }
    }

    private TweakDefinition Definition(KnownGoodResetRow row)
    {
        var saved = row.Item.Saved!;
        var operation = row.Action == KnownGoodResetAction.Delete
            ? row.Item.Operation
            : row.Item.Operation with { Value = saved.Value!.Value };
        var owner = OwnerOf(row.Key);
        return new TweakDefinition
        {
            Id = owner, NameKey = owner, Category = "KnownGood",
            AntiCheatSafe = row.Item.TweakIds.All(id => _find(id)?.AntiCheatSafe == true),
            RequiresReboot = row.NeedsReboot, Operations = [operation],
        };
    }

    private static bool SameValue(KnownGoodValue? a, KnownGoodValue? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Existed == b.Existed && a.Kind == b.Kind && (a.Value is { } x && b.Value is { } y
                ? JsonElement.DeepEquals(x, y) : a.Value is null && b.Value is null);

    private sealed class BackupStore(RegistryBackupService backup, PrivilegeService privileges) : IKnownGoodStore
    {
        public bool IsPerUser(TweakOperation operation) => backup.IsPerUserOperation(operation);

        public void Record(IReadOnlyList<string> machine, IReadOnlyList<string> perUser)
        {
            var journal = new UndoJournalService(backup.SystemStoreDirectory, backup.UserStoreDirectory, privileges);
            journal.ClearRedo(); // a new change ends the redo chain
            journal.Record(Guid.NewGuid(), DateTimeOffset.Now, machine, perUser);
        }

        public void Apply(TweakDefinition tweak, bool safeMode) => backup.Apply(tweak, safeMode);
        public void Remove(TweakDefinition tweak, bool safeMode) => backup.RemoveValues(tweak, safeMode);
        public IReadOnlyList<string> Revert(string owner) => backup.Revert(owner);
        public IReadOnlyList<(string Owner, string Label)> Held() => backup.GetEntries()
            .SelectMany(e => e.Owners.Select(o => (o, $"{e.Path} {e.Name}".Trim()))).ToList();
        public bool IsHeld(TweakOperation operation) => backup.IsHeld(operation);
        public string? Refusal(TweakOperation operation) => backup.Refusal(operation);
    }
}

internal interface IKnownGoodStore
{
    void Apply(TweakDefinition tweak, bool safeMode);
    void Remove(TweakDefinition tweak, bool safeMode);
    IReadOnlyList<string> Revert(string owner);
    IReadOnlyList<(string Owner, string Label)> Held();
    bool IsHeld(TweakOperation operation);
    string? Refusal(TweakOperation operation);
    bool IsPerUser(TweakOperation operation);
    void Record(IReadOnlyList<string> machine, IReadOnlyList<string> perUser);
}
