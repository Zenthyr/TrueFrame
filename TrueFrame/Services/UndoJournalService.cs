using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Tweaks that one apply newly changed. A batch can be split across the two stores under one Id.</summary>
public sealed record UndoBatch(Guid Id, DateTimeOffset Time, List<string> TweakIds);

/// <summary>
/// Undo history. Machine-wide tweaks are listed in the system store and per-user tweaks in the user store, so an
/// elevated process never takes a machine-wide action from a file a standard user can edit.
/// </summary>
public sealed class UndoJournalService(string systemDirectory, string userDirectory, PrivilegeService privileges)
{
    private const string FileName = "undo.json";
    private const int Keep = 100;
    private readonly object _gate = new();

    /// <summary>Adds the batch and removes these tweaks from older ones, so each is listed only once.</summary>
    public void Record(Guid id, DateTimeOffset time, IReadOnlyList<string> machineIds,
        IReadOnlyList<string> perUserIds)
    {
        var all = machineIds.Concat(perUserIds).ToHashSet();
        lock (_gate)
        {
            if (privileges.IsElevated) Update(systemDirectory, id, time, machineIds, all);
            if (privileges.CanWritePerUser) Update(userDirectory, id, time, perUserIds, all);
        }
    }

    /// <summary>Empty unless this process is elevated.</summary>
    public IReadOnlyList<UndoBatch> ReadSystem()
    {
        lock (_gate) return privileges.IsElevated ? Load(systemDirectory) : new();
    }

    public IReadOnlyList<UndoBatch> ReadUser()
    {
        lock (_gate) return Load(userDirectory);
    }

    private static void Update(string directory, Guid id, DateTimeOffset time, IReadOnlyList<string> add,
        IReadOnlySet<string> replaced)
    {
        var batches = Load(directory);
        int removed = batches.Sum(b => b.TweakIds.RemoveAll(replaced.Contains));
        if (removed == 0 && add.Count == 0) return;
        batches.RemoveAll(b => b.TweakIds.Count == 0);
        if (add.Count > 0) batches.Add(new(id, time, add.ToList()));
        if (batches.Count > Keep) batches.RemoveRange(0, batches.Count - Keep);
        var file = Path.Combine(directory, FileName);
        Directory.CreateDirectory(directory);
        SnapshotPolicy.RejectLinks(directory, file, file + ".tmp");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(batches));
        File.Move(file + ".tmp", file, true);
    }

    // A corrupt journal throws rather than being overwritten.
    private static List<UndoBatch> Load(string directory)
    {
        var file = Path.Combine(directory, FileName);
        if (!File.Exists(file)) return new();
        SnapshotPolicy.RejectLinks(directory, file);
        var batches = JsonSerializer.Deserialize<List<UndoBatch>>(File.ReadAllText(file)) ?? new();
        if (batches.Any(b => b?.TweakIds is null)) throw new InvalidDataException("The undo history is damaged.");
        return batches;
    }
}
