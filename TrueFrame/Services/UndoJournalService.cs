using System.IO;
using System.Text.Json;

namespace TrueFrame.Services;

/// <summary>Tweaks that one apply newly changed. A batch can be split across the two stores under one Id.</summary>
public sealed record UndoBatch(Guid Id, DateTimeOffset Time, List<string> TweakIds);

/// <summary>
/// Undo and redo history. Machine-wide tweaks are listed in the system store and per-user tweaks in the user store,
/// so an elevated process never takes a machine-wide action from a file a standard user can edit.
/// </summary>
public sealed partial class UndoJournalService(string systemDirectory, string userDirectory, PrivilegeService privileges)
{
    private const string UndoFile = "undo.json";
    private const string RedoFile = "redo.json";
    private const int Keep = 100;
    private readonly object _gate = new();

    public bool IsElevated => privileges.IsElevated;
    public bool CanWritePerUser => privileges.CanWritePerUser;

    /// <summary>Adds the batch and removes these tweaks from older ones, so each is listed only once.</summary>
    public void Record(Guid id, DateTimeOffset time, IReadOnlyList<string> machineIds,
        IReadOnlyList<string> perUserIds) => Write(UndoFile, id, time, machineIds, perUserIds);

    public void RecordRedo(Guid id, DateTimeOffset time, IReadOnlyList<string> machineIds,
        IReadOnlyList<string> perUserIds) => Write(RedoFile, id, time, machineIds, perUserIds);

    /// <summary>Removes these tweaks from the redo history.</summary>
    public void ForgetRedo(IReadOnlySet<string> ids)
    {
        lock (_gate)
        {
            if (privileges.IsElevated) Update(systemDirectory, RedoFile, Guid.Empty, default, Array.Empty<string>(), ids);
            if (privileges.CanWritePerUser) Update(userDirectory, RedoFile, Guid.Empty, default, Array.Empty<string>(), ids);
        }
    }

    public void ClearRedo()
    {
        lock (_gate)
        {
            if (privileges.IsElevated) Delete(systemDirectory, RedoFile);
            if (privileges.CanWritePerUser) Delete(userDirectory, RedoFile);
        }
    }

    /// <summary>Empty unless this process is elevated.</summary>
    public IReadOnlyList<UndoBatch> ReadSystem() => ReadElevated(UndoFile);

    public IReadOnlyList<UndoBatch> ReadUser()
    {
        lock (_gate) return Load(userDirectory, UndoFile);
    }

    /// <summary>Empty unless this process is elevated.</summary>
    public IReadOnlyList<UndoBatch> ReadSystemRedo() => ReadElevated(RedoFile);

    public IReadOnlyList<UndoBatch> ReadUserRedo()
    {
        lock (_gate) return Load(userDirectory, RedoFile);
    }

    private IReadOnlyList<UndoBatch> ReadElevated(string name)
    {
        lock (_gate) return privileges.IsElevated ? Load(systemDirectory, name) : new();
    }

    private void Write(string name, Guid id, DateTimeOffset time, IReadOnlyList<string> machineIds,
        IReadOnlyList<string> perUserIds)
    {
        var all = machineIds.Concat(perUserIds).ToHashSet();
        lock (_gate)
        {
            if (privileges.IsElevated) Update(systemDirectory, name, id, time, machineIds, all);
            if (privileges.CanWritePerUser) Update(userDirectory, name, id, time, perUserIds, all);
        }
    }

    private static void Update(string directory, string name, Guid id, DateTimeOffset time,
        IReadOnlyList<string> add, IReadOnlySet<string> replaced)
    {
        var batches = Load(directory, name);
        int removed = batches.Sum(b => b.TweakIds.RemoveAll(replaced.Contains));
        if (removed == 0 && add.Count == 0) return;
        batches.RemoveAll(b => b.TweakIds.Count == 0);
        if (add.Count > 0) batches.Add(new(id, time, add.ToList()));
        if (batches.Count > Keep) batches.RemoveRange(0, batches.Count - Keep);
        Save(directory, name, batches);
    }

    private static void Save<T>(string directory, string name, List<T> items)
    {
        var file = Path.Combine(directory, name);
        Directory.CreateDirectory(directory);
        SnapshotPolicy.RejectLinks(directory, file, file + ".tmp");
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(items));
        File.Move(file + ".tmp", file, true);
    }

    private static void Delete(string directory, string name)
    {
        var file = Path.Combine(directory, name);
        if (!File.Exists(file)) return;
        SnapshotPolicy.RejectLinks(directory, file);
        File.Delete(file);
    }

    // A corrupt journal throws rather than being overwritten.
    private static List<UndoBatch> Load(string directory, string name)
    {
        var file = Path.Combine(directory, name);
        if (!File.Exists(file)) return new();
        SnapshotPolicy.RejectLinks(directory, file);
        var batches = JsonSerializer.Deserialize<List<UndoBatch>>(File.ReadAllText(file)) ?? new();
        if (batches.Any(b => b?.TweakIds is null)) throw new InvalidDataException("The undo history is damaged.");
        return batches;
    }
}
