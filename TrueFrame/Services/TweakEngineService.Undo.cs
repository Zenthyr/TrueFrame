using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>Batches that can still be undone, newest first, and the stores that could not be read.</summary>
public sealed record UndoHistory(IReadOnlyList<UndoBatch> Batches, IReadOnlyList<string> Errors);

public sealed record UndoResult(Guid? BatchId, IReadOnlyList<TweakResult> Results, IReadOnlyList<string> Errors);

public sealed partial class TweakEngineService
{
    public const string UndoNotSaved = " Undo history was not saved: ";

    /// <summary>Lists only tweaks that still have a saved pre-change state.</summary>
    public UndoHistory GetUndoHistory()
    {
        var errors = new List<string>();
        var owned = _backup.GetEntries().SelectMany(e => e.Owners).ToHashSet();
        var found = new List<UndoBatch>();
        void Read(string store, Func<IReadOnlyList<UndoBatch>> read, bool perUserOnly)
        {
            try
            {
                foreach (var batch in read())
                {
                    var ids = batch.TweakIds.Where(id => owned.Contains(id)
                        && Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak
                        && !(perUserOnly && IsMachineWide(tweak))).ToList();
                    if (ids.Count > 0) found.Add(batch with { TweakIds = ids });
                }
            }
            catch (Exception ex) { errors.Add($"{store}: {ex.Message}"); }
        }
        Read("System undo history", _journal.ReadSystem, perUserOnly: false);
        Read("User undo history", _journal.ReadUser, perUserOnly: true);
        var batches = found.GroupBy(b => b.Id)
            .Select(g => new UndoBatch(g.Key, g.First().Time, g.SelectMany(b => b.TweakIds).Distinct().ToList()))
            .OrderByDescending(b => b.Time).ToList();
        return new(batches, errors);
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
        return new UndoResult(batch.Id, results, history.Errors);
    });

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
