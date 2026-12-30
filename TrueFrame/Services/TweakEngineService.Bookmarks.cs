namespace TrueFrame.Services;

/// <summary>A null list means that scope was not recorded or cannot be read here, so restore leaves it alone.</summary>
public sealed record BookmarkInfo(Guid Id, DateTimeOffset Time, string Name,
    IReadOnlyList<string>? MachineIds, IReadOnlyList<string>? PerUserIds);

public sealed record BookmarkList(IReadOnlyList<BookmarkInfo> Bookmarks, IReadOnlyList<string> Errors);

public sealed record BookmarkResult(bool Success, string Message);

/// <summary>Dry run of a restore: what would be reverted and applied, and what would be left alone.</summary>
public sealed record BookmarkPlan(IReadOnlyList<string> Revert, IReadOnlyList<string> Apply, IReadOnlyList<string> Notes);

public sealed record BookmarkRestoreResult(IReadOnlyList<TweakResult> Results, IReadOnlyList<string> Notes);

/// <summary>Named bookmarks cover catalog tweaks only, not NIC, GPU tuning, audio or other service actions.</summary>
public sealed partial class TweakEngineService
{
    public BookmarkList GetBookmarks()
    {
        var errors = new List<string>();
        IReadOnlyList<BookmarkRecord> Read(string store, Func<IReadOnlyList<BookmarkRecord>> read)
        {
            try { return read(); }
            catch (Exception ex)
            {
                errors.Add($"{store}: {ex.Message}");
                return Array.Empty<BookmarkRecord>();
            }
        }
        var system = Read("System bookmarks", _journal.ReadSystemBookmarks);
        var user = Read("User bookmarks", _journal.ReadUserBookmarks);
        var list = system.Concat(user).Select(b => b.Id).Distinct().Select(id =>
        {
            var machine = system.FirstOrDefault(b => b.Id == id);
            var perUser = user.FirstOrDefault(b => b.Id == id);
            var any = machine ?? perUser!;
            return new BookmarkInfo(id, any.Time, any.Name, machine?.TweakIds, perUser?.TweakIds);
        }).OrderByDescending(b => b.Time).ToList();
        return new(list, errors);
    }

    public BookmarkResult SaveBookmark(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 60) return new(false, "Enter a name of 1 to 60 characters.");
        var applied = AppliedIds();
        if (applied is null) return new(false, "The snapshot could not be read, so no bookmark was saved.");
        var known = applied.Where(id => Tweaks.Any(t => t.Id == id)).ToList();
        var machine = known.Where(id => IsMachineWide(Find(id))).ToList();
        try
        {
            _journal.SaveBookmark(Guid.NewGuid(), DateTimeOffset.Now, name, machine, known.Except(machine).ToList());
        }
        catch (Exception ex) { return new(false, "Bookmark not saved: " + ex.Message); }
        if (!_journal.IsElevated)
            return new(true, "Saved per-user tweaks only. Run as Administrator to include machine-wide tweaks.");
        if (!_journal.CanWritePerUser)
            return new(true, "Saved machine-wide tweaks only. Per-user tweaks belong to another account.");
        return new(true, "Bookmark saved.");
    }

    public BookmarkResult DeleteBookmark(Guid id)
    {
        try { _journal.DeleteBookmark(id); }
        catch (Exception ex) { return new(false, "Bookmark not deleted: " + ex.Message); }
        return new(true, _journal.IsElevated ? "Bookmark deleted."
            : "Deleted from your account. A machine-wide part, if any, needs Administrator to delete.");
    }

    public BookmarkPlan PlanBookmark(Guid id)
    {
        var list = GetBookmarks();
        var notes = list.Errors.ToList();
        var revert = new List<string>();
        var apply = new List<string>();
        var mark = list.Bookmarks.FirstOrDefault(b => b.Id == id);
        var applied = AppliedIds();
        if (mark is null || applied is null)
        {
            notes.Add(mark is null ? "Bookmark not found." : "The snapshot could not be read.");
            return new(revert, apply, notes);
        }
        var known = Tweaks.Select(t => t.Id).ToHashSet();
        void Scope(bool machine, IReadOnlyList<string>? saved)
        {
            string label = machine ? "Machine-wide" : "Per-user";
            if (saved is null || (!machine && !_journal.CanWritePerUser))
            {
                notes.Add($"{label} tweaks are left unchanged: not recorded or not writable in this session.");
                return;
            }
            bool InScope(string tweak) => known.Contains(tweak) && IsMachineWide(Find(tweak)) == machine;
            revert.AddRange(applied.Where(t => InScope(t) && !saved.Contains(t)));
            apply.AddRange(saved.Where(t => InScope(t) && !applied.Contains(t)));
            notes.AddRange(saved.Where(t => !known.Contains(t)).Select(t => $"{t} is no longer in the catalog."));
        }
        Scope(true, mark.MachineIds);
        Scope(false, mark.PerUserIds);
        return new(revert, apply, notes);
    }

    /// <summary>Reverts first, then applies through the normal gates. The caller holds the write lock.</summary>
    public async Task<BookmarkRestoreResult> RestoreBookmarkAsync(Guid id)
    {
        var plan = await Task.Run(() => PlanBookmark(id));
        var results = await Task.Run(() => plan.Revert.Select(Revert).ToList());
        if (plan.Apply.Count > 0) results.AddRange((await ApplyAsync(plan.Apply)).Results);
        return new(results, plan.Notes);
    }
}
