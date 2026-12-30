using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>Batches that can still be undone, newest first, and the stores that could not be read.</summary>
public sealed record UndoHistory(IReadOnlyList<UndoBatch> Batches, IReadOnlyList<string> Errors);

public sealed record UndoResult(Guid? BatchId, IReadOnlyList<TweakResult> Results, IReadOnlyList<string> Errors);

public sealed partial class TweakEngineService
{
    public const string UndoNotSaved = " Undo history was not saved: ";

    private bool _redoing;

    /// <summary>Lists only tweaks that still have a saved pre-change state.</summary>
    public UndoHistory GetUndoHistory() =>
        ReadHistory("undo", _journal.ReadSystem, _journal.ReadUser, applied: true);

    /// <summary>Lists only undone tweaks that are not applied again.</summary>
    public UndoHistory GetRedoHistory() =>
        ReadHistory("redo", _journal.ReadSystemRedo, _journal.ReadUserRedo, applied: false);

    private UndoHistory ReadHistory(string kind, Func<IReadOnlyList<UndoBatch>> system,
        Func<IReadOnlyList<UndoBatch>> user, bool applied)
    {
        var errors = new List<string>();
        var owned = _backup.GetEntries().SelectMany(e => e.Owners).ToHashSet();
        var machineOwners = _backup.MachineOwners();
        var found = new List<UndoBatch>();
        void Read(string store, Func<IReadOnlyList<UndoBatch>> read, bool perUserOnly)
        {
            try
            {
                foreach (var batch in read())
                {
                    // The display layout is not a catalog tweak: per-user, can be undone but not redone.
                    var ids = batch.TweakIds.Where(id => id == DisplayLayoutSwitcher.TweakId
                        ? applied && owned.Contains(id)
                        // Known-good resets and per-program FSO are not catalog tweaks either: undo only.
                        : IsUndoOnly(id)
                        ? applied && owned.Contains(id) && !(perUserOnly && machineOwners.Contains(id))
                        : owned.Contains(id) == applied
                            && Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak
                            && !(perUserOnly && IsMachineWide(tweak))).ToList();
                    if (ids.Count > 0) found.Add(batch with { TweakIds = ids });
                }
            }
            catch (Exception ex) { errors.Add($"{store}: {ex.Message}"); }
        }
        Read($"System {kind} history", system, perUserOnly: false);
        Read($"User {kind} history", user, perUserOnly: true);
        var batches = found.GroupBy(b => b.Id)
            .Select(g => new UndoBatch(g.Key, g.First().Time, g.SelectMany(b => b.TweakIds).Distinct().ToList()))
            .OrderByDescending(b => b.Time).ToList();
        return new(batches, errors);
    }

    /// <summary>Re-applies the most recently undone batch through the normal gates. The caller holds the write lock.</summary>
    public async Task<UndoResult> RedoAsync()
    {
        var history = await Task.Run(GetRedoHistory);
        var batch = history.Batches.FirstOrDefault();
        if (batch is null) return new UndoResult(null, Array.Empty<TweakResult>(), history.Errors);
        IReadOnlyList<TweakResult> results;
        _redoing = true;
        try { results = (await ApplyAsync(batch.TweakIds)).Results; }
        finally { _redoing = false; }
        var errors = history.Errors.ToList();
        try { _journal.ForgetRedo(results.Where(r => r.Success).Select(r => r.Id).ToHashSet()); }
        catch (Exception ex) { errors.Add("Redo history: " + ex.Message); }
        return new UndoResult(batch.Id, results, errors);
    }

    /// <summary>
    /// Reverts one batch, the newest when none is named. A tweak that fails to revert stays in the history.
    /// The caller holds the write lock.
    /// </summary>
    public Task<UndoResult> UndoAsync(Guid? batchId = null) => Task.Run(() =>
    {
        var history = GetUndoHistory();
        var batch = batchId is null ? history.Batches.FirstOrDefault()
            : history.Batches.FirstOrDefault(b => b.Id == batchId);
        if (batch is null) return new UndoResult(null, Array.Empty<TweakResult>(), history.Errors);
        var results = Enumerable.Reverse(batch.TweakIds).Select(Revert).ToList();
        var errors = history.Errors.ToList();
        var undone = results.Where(r => r.Success).Select(r => r.Id).Reverse().ToList();
        var redoable = undone.Where(id => id != DisplayLayoutSwitcher.TweakId && !IsUndoOnly(id)).ToList();
        if (redoable.Count > 0)
        {
            try
            {
                var machine = redoable.Where(id => IsMachineWide(Find(id))).ToList();
                _journal.RecordRedo(Guid.NewGuid(), DateTimeOffset.Now, machine, redoable.Except(machine).ToList());
            }
            catch (Exception ex) { errors.Add("Redo history was not saved: " + ex.Message); }
        }
        return new UndoResult(batch.Id, results, errors);
    });

    public static bool IsReset(string id) => id.StartsWith(KnownGoodResetService.OwnerPrefix, StringComparison.Ordinal);

    private static bool IsUndoOnly(string id) => IsReset(id) || FsoService.Owns(id);

    /// <summary>The settings a saved owner holds, for owners that are not in the tweak list.</summary>
    public string SettingLabel(string id) => string.Join(", ", _backup.GetEntries()
        .Where(e => e.Owners.Contains(id)).Select(e => $"{e.Path} {e.Name}".Trim()));

    private static bool IsMachineWide(TweakDefinition tweak) => SnapshotPolicy.Scope(tweak.Operations).Item1;

    /// <summary>Null when the snapshot cannot be read, so nothing is recorded as newly applied.</summary>
    private HashSet<string>? AppliedIds()
    {
        try { return _backup.GetEntries().SelectMany(e => e.Owners).ToHashSet(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Undo history: " + ex.Message);
            return null;
        }
    }

    /// <summary>A journal failure never fails the apply; it is added to the message of each affected tweak.</summary>
    private List<TweakResult> RecordUndo(List<TweakResult> results, HashSet<string>? before)
    {
        var added = results.Where(r => r.Success && before?.Contains(r.Id) != true).Select(r => r.Id).ToList();
        if (added.Count == 0) return results;
        // A new apply ends the redo chain; a redo keeps the older entries.
        if (!_redoing)
        {
            try { _journal.ClearRedo(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Redo history: " + ex.Message); }
        }
        string error;
        if (before is null) error = "the snapshot could not be read.";
        else
        {
            try
            {
                var machine = added.Where(id => IsMachineWide(Find(id))).ToList();
                _journal.Record(Guid.NewGuid(), DateTimeOffset.Now, machine, added.Except(machine).ToList());
                return results;
            }
            catch (Exception ex) { error = ex.Message; }
        }
        return results.Select(r => added.Contains(r.Id) ? r with { Message = r.Message + UndoNotSaved + error } : r)
            .ToList();
    }
}
