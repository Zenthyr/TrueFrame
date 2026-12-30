using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>One store's half of a named bookmark: the tweaks of that scope that were applied when it was saved.</summary>
public sealed record BookmarkRecord(Guid Id, DateTimeOffset Time, string Name, List<string> TweakIds);

public sealed partial class UndoJournalService
{
    private const string BookmarkFile = "bookmarks.json";
    public const int MaxBookmarks = 50;

    /// <summary>Writes a half to each store this process may write, even when empty: a missing half means "not recorded".</summary>
    public void SaveBookmark(Guid id, DateTimeOffset time, string name, IReadOnlyList<string> machineIds,
        IReadOnlyList<string> perUserIds)
    {
        lock (_gate)
        {
            // Check both limits before writing either half.
            var system = privileges.IsElevated ? LoadBookmarks(systemDirectory) : null;
            var user = privileges.CanWritePerUser ? LoadBookmarks(userDirectory) : null;
            if (system?.Count >= MaxBookmarks || user?.Count >= MaxBookmarks)
                throw new InvalidOperationException($"Delete a bookmark first; the limit is {MaxBookmarks}.");
            if (system is not null)
            {
                system.Add(new(id, time, name, machineIds.ToList()));
                Save(systemDirectory, BookmarkFile, system);
            }
            if (user is not null)
            {
                user.Add(new(id, time, name, perUserIds.ToList()));
                Save(userDirectory, BookmarkFile, user);
            }
        }
    }

    public void DeleteBookmark(Guid id)
    {
        lock (_gate)
        {
            if (privileges.IsElevated) Remove(systemDirectory, id);
            if (privileges.CanWritePerUser) Remove(userDirectory, id);
        }
    }

    /// <summary>Empty unless this process is elevated.</summary>
    public IReadOnlyList<BookmarkRecord> ReadSystemBookmarks()
    {
        lock (_gate) return privileges.IsElevated ? LoadBookmarks(systemDirectory) : new();
    }

    public IReadOnlyList<BookmarkRecord> ReadUserBookmarks()
    {
        lock (_gate) return LoadBookmarks(userDirectory);
    }

    private static void Remove(string directory, Guid id)
    {
        var items = LoadBookmarks(directory);
        if (items.RemoveAll(b => b.Id == id) > 0) Save(directory, BookmarkFile, items);
    }

    private static List<BookmarkRecord> LoadBookmarks(string directory)
    {
        var file = Path.Combine(directory, BookmarkFile);
        if (!File.Exists(file)) return new();
        SnapshotPolicy.RejectLinks(directory, file);
        var items = JsonSerializer.Deserialize<List<BookmarkRecord>>(File.ReadAllText(file)) ?? new();
        if (items.Any(b => b?.TweakIds is null || b.Name is null))
            throw new InvalidDataException("The bookmark file is damaged.");
        return items;
    }
}
