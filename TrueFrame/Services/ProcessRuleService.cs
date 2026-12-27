using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record ProcessRuleReport(int Changed, IReadOnlyList<string> Messages);

/// <summary>Original values of one changed process. A null field was never changed.</summary>
public sealed record ProcessOriginal
{
    public int Id { get; init; }
    public long StartTicks { get; init; }
    public string Name { get; init; } = "";
    public ProcessPriorityClass? Priority { get; init; }
    public long? AffinityMask { get; init; }
    public EcoState? Eco { get; init; }
}

/// <summary>
/// Lowers background processes while a game runs and puts them back. Originals are saved before each
/// change, so a later run can restore them after a crash.
/// </summary>
public sealed class ProcessRuleService
{
    private const uint ExecutionSpeed = 0x1; // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _file;
    private readonly Func<CapabilityGate> _canWrite;
    private readonly IProcessAccess _processes;

    public ProcessRuleService(string userStoreDirectory, PrivilegeService privileges)
        : this(userStoreDirectory, () => privileges.Check(writesMachine: false, writesPerUser: true),
            new WindowsProcessAccess()) { }

    internal ProcessRuleService(string userStoreDirectory, Func<CapabilityGate> canWrite, IProcessAccess processes)
    {
        _directory = userStoreDirectory;
        _file = Path.Combine(userStoreDirectory, "process_state.json");
        _canWrite = canWrite;
        _processes = processes;
    }

    public ProcessRuleReport Apply(GameProfile profile)
    {
        lock (_gate)
        {
            var messages = new List<string>();
            var gate = _canWrite();
            if (!gate.Allowed) return new(0, new[] { gate.Reason! });
            if (ProfileStoreService.Validate(profile) is { } invalid)
                return new(0, new[] { $"Rules not applied: {invalid}." });

            int changed = 0;
            try
            {
                var originals = Load(messages);
                foreach (var rule in profile.BackgroundRules)
                    foreach (var process in _processes.Find(rule.ProcessName))
                    {
                        if (!process.Eligible)
                        {
                            messages.Add($"Skipped {process.Name}: elevated, or not owned by you.");
                            continue;
                        }
                        if (ApplyOne(rule, process, originals, messages)) changed++;
                    }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing is changed unless its original could be saved.
                messages.Add("Rules stopped: " + ex.Message);
            }
            return new(changed, messages);
        }
    }

    private bool ApplyOne(ProcessRule rule, ProcessInfo process, List<ProcessOriginal> originals,
        List<string> messages)
    {
        ProcessPriorityClass? priority = rule.Priority switch
        {
            RulePriority.Idle => ProcessPriorityClass.Idle,
            RulePriority.BelowNormal => ProcessPriorityClass.BelowNormal,
            _ => null
        };
        // Lower only. Realtime is left alone because it could not be restored without extra rights.
        if (priority is { } wanted &&
            (process.Priority == ProcessPriorityClass.RealTime || Rank(wanted) >= Rank(process.Priority)))
            priority = null;

        long mask = rule.AffinityMask & process.SystemAffinityMask;
        bool affinity = mask != 0 && mask != process.AffinityMask;
        if (!priority.HasValue && !affinity && !rule.EcoQos) return false;

        int index = originals.FindIndex(o => o.Id == process.Id && o.StartTicks == process.StartTicks);
        var saved = index >= 0 ? originals[index]
            : new ProcessOriginal { Id = process.Id, StartTicks = process.StartTicks, Name = process.Name };
        // Keep the first recorded value: a second apply must not save our own change as the original.
        saved = saved with
        {
            Priority = saved.Priority ?? (priority.HasValue ? process.Priority : null),
            AffinityMask = saved.AffinityMask ?? (affinity ? process.AffinityMask : null),
            // Unreadable state is restored to "let Windows decide".
            Eco = saved.Eco ?? (rule.EcoQos ? process.Eco ?? new EcoState(0, 0) : null)
        };
        if (index >= 0) originals[index] = saved;
        else originals.Add(saved);
        Save(originals);

        bool any = false;
        if (priority is { } p)
            any |= Try(process.Name, "priority", messages,
                () => _processes.SetPriority(process.Id, process.StartTicks, p));
        if (affinity)
            any |= Try(process.Name, "affinity", messages,
                () => _processes.SetAffinity(process.Id, process.StartTicks, mask));
        if (rule.EcoQos)
            any |= Try(process.Name, "EcoQoS", messages,
                () => _processes.SetEco(process.Id, process.StartTicks, new EcoState(ExecutionSpeed, ExecutionSpeed)));
        return any;
    }

    /// <summary>Puts every recorded process back. Entries that fail stay on disk for the next attempt.</summary>
    public ProcessRuleReport Restore()
    {
        lock (_gate)
        {
            var messages = new List<string>();
            int restored = 0;
            try
            {
                var originals = Load(messages);
                if (originals.Count == 0) return new(0, messages);
                var gate = _canWrite();
                if (!gate.Allowed) return new(0, new[] { "Skipped background processes: " + gate.Reason });

                var remaining = new List<ProcessOriginal>();
                foreach (var saved in originals)
                {
                    var process = _processes.Get(saved.Id);
                    // Exited or a reused id: there is nothing left to restore.
                    if (process is null || process.StartTicks != saved.StartTicks) continue;
                    // The file is user-writable, so ownership is checked again here.
                    if (!process.Eligible)
                    {
                        messages.Add($"Skipped {process.Name}: elevated, or not owned by you.");
                        continue;
                    }
                    bool ok = true;
                    if (saved.Priority is { } p && Enum.IsDefined(p) && p != ProcessPriorityClass.RealTime)
                        ok &= Try(process.Name, "priority", messages,
                            () => _processes.SetPriority(saved.Id, saved.StartTicks, p));
                    if (saved.AffinityMask is { } m && m != 0 && (m & process.SystemAffinityMask) == m)
                        ok &= Try(process.Name, "affinity", messages,
                            () => _processes.SetAffinity(saved.Id, saved.StartTicks, m));
                    if (saved.Eco is { } eco)
                        ok &= Try(process.Name, "EcoQoS", messages,
                            () => _processes.SetEco(saved.Id, saved.StartTicks, eco));
                    if (ok) restored++;
                    else remaining.Add(saved);
                }
                Save(remaining);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                messages.Add("Restore of background processes failed: " + ex.Message);
            }
            return new(restored, messages);
        }
    }

    private static bool Try(string name, string what, List<string> messages, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
            or NotSupportedException)
        {
            messages.Add($"Could not set {what} for {name}: {ex.Message}");
            return false;
        }
    }

    private static int Rank(ProcessPriorityClass priority) => priority switch
    {
        ProcessPriorityClass.Idle => 0,
        ProcessPriorityClass.BelowNormal => 1,
        ProcessPriorityClass.Normal => 2,
        ProcessPriorityClass.AboveNormal => 3,
        ProcessPriorityClass.High => 4,
        _ => 5
    };

    private List<ProcessOriginal> Load(List<string> messages)
    {
        try
        {
            SnapshotPolicy.RejectLinks(_directory, _file);
            if (!File.Exists(_file)) return new();
            var list = JsonSerializer.Deserialize<List<ProcessOriginal>>(File.ReadAllText(_file), Json);
            return list?.Where(o => o is not null).ToList() ?? new();
        }
        catch (JsonException)
        {
            File.Move(_file, _file + ".bad", true);
            messages.Add("process_state.json was unreadable and was renamed to process_state.json.bad.");
            return new();
        }
        catch (InvalidOperationException ex) // a link in place of the file or folder
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private void Save(List<ProcessOriginal> originals)
    {
        try { SnapshotPolicy.RejectLinks(_directory, _file, _file + ".tmp"); }
        catch (InvalidOperationException ex) { throw new IOException(ex.Message, ex); }
        if (originals.Count == 0) { File.Delete(_file); return; }
        Directory.CreateDirectory(_directory);
        File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(originals, Json));
        File.Move(_file + ".tmp", _file, true);
    }
}
