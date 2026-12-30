using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record KnownGoodTarget(string TweakId, TweakOperation Operation);
public sealed record KnownGoodValue(string Key, bool Existed, RegistryValueKind Kind, JsonElement? Value);
public sealed record KnownGoodBaseline(DateTimeOffset SavedAt, int Build, string Edition, IReadOnlyList<KnownGoodValue> Values);
public sealed record KnownGoodSaveResult(bool Success, int Saved, IReadOnlyList<string> Unread, string Message);

public enum KnownGoodStatus { Same, Differs, NotInBaseline, NotRead }

public sealed record KnownGoodItem(IReadOnlyList<string> TweakIds, TweakOperation Operation, KnownGoodStatus Status,
    KnownGoodValue? Saved, KnownGoodValue? Current, bool PolicyValue, string Detail);

public sealed record KnownGoodReport(KnownGoodBaseline? Baseline, bool BuildChanged, bool EditionChanged,
    IReadOnlyList<KnownGoodItem> Items, string? Problem);

/// <summary>
/// The user's own "known good" values for the settings in the tweak list, and what differs from them now.
/// Read-only towards Windows. The file is user-writable, so its keys are only looked up against the current
/// list and never used as a path to read or write.
/// </summary>
public sealed class KnownGoodService
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _file;
    private readonly Func<IReadOnlyList<KnownGoodTarget>> _targets;
    private readonly Func<TweakOperation, SnapshotEntry> _read;
    private readonly Func<TweakOperation, bool> _isPerUser;
    private readonly Func<bool> _canUsePerUser;
    private readonly Func<(int Build, string Edition)> _windows;

    public KnownGoodService(string userStoreDirectory, PrivilegeService privileges, RegistryBackupService backup,
        Func<IReadOnlyList<KnownGoodTarget>> targets)
        : this(userStoreDirectory, targets, backup.ReadCurrent, backup.IsPerUserOperation,
            () => privileges.CanWritePerUser, ReadWindows) { }

    internal KnownGoodService(string userStoreDirectory, Func<IReadOnlyList<KnownGoodTarget>> targets,
        Func<TweakOperation, SnapshotEntry> read, Func<TweakOperation, bool> isPerUser,
        Func<bool> canUsePerUser, Func<(int Build, string Edition)> windows)
    {
        _file = Path.Combine(userStoreDirectory, "known-good.json");
        _targets = targets;
        _read = read;
        _isPerUser = isPerUser;
        _canUsePerUser = canUsePerUser;
        _windows = windows;
    }

    /// <summary>Replaces the saved baseline with what Windows holds now. Unreadable settings are left out.</summary>
    public KnownGoodSaveResult Save(CancellationToken token = default)
    {
        lock (_gate)
        {
            if (!_canUsePerUser())
                return new(false, 0, [], "Run TrueFrame as the signed-in desktop user to save a baseline.");
            var values = new List<KnownGoodValue>();
            var unread = new List<string>();
            try
            {
                foreach (var (key, operation, _) in Distinct())
                {
                    token.ThrowIfCancellationRequested();
                    try { values.Add(Read(key, operation)); }
                    catch (Exception ex) { unread.Add($"{Label(operation)}: {ex.Message}"); }
                }
                if (values.Count == 0) return new(false, 0, unread, "No setting could be read, so nothing was saved.");

                var (build, edition) = _windows();
                var text = JsonSerializer.Serialize(new KnownGoodBaseline(DateTimeOffset.Now, build, edition, values), Json);
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var temporary = _file + ".tmp";
                File.WriteAllText(temporary, text);
                File.Move(temporary, _file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(false, 0, unread, "The baseline was not saved: " + ex.Message);
            }
            return new(true, values.Count, unread, "");
        }
    }

    /// <summary>With no usable baseline there are no items and therefore no verdict.</summary>
    public KnownGoodReport Compare(CancellationToken token = default)
    {
        lock (_gate)
        {
            var (baseline, problem) = Load();
            if (baseline is null) return new(null, false, false, [], problem);

            var saved = new Dictionary<string, KnownGoodValue>(StringComparer.Ordinal);
            foreach (var value in baseline.Values)
                if (value?.Key is { } key) saved[key] = value;

            var items = new List<KnownGoodItem>();
            foreach (var (key, operation, ids) in Distinct())
            {
                token.ThrowIfCancellationRequested();
                saved.TryGetValue(key, out var before);
                bool policy = operation.Path.Contains(@"\Policies\", StringComparison.OrdinalIgnoreCase);
                if (_isPerUser(operation) && !_canUsePerUser())
                {
                    items.Add(new(ids, operation, KnownGoodStatus.NotRead, before, null, policy,
                        "Belongs to the desktop user, not this account."));
                    continue;
                }
                try
                {
                    var now = Read(key, operation);
                    var status = before is null ? KnownGoodStatus.NotInBaseline
                        : Equal(operation.Type, before, now) ? KnownGoodStatus.Same : KnownGoodStatus.Differs;
                    items.Add(new(ids, operation, status, before, now, policy, ""));
                }
                catch (Exception ex) // one unreadable setting must not end the comparison
                {
                    items.Add(new(ids, operation, KnownGoodStatus.NotRead, before, null, policy, ex.Message));
                }
            }
            var (build, edition) = _windows();
            return new(baseline, baseline.Build != build,
                !string.Equals(baseline.Edition, edition, StringComparison.OrdinalIgnoreCase), items, null);
        }
    }

    private (KnownGoodBaseline? Baseline, string? Problem) Load()
    {
        try
        {
            var info = new FileInfo(_file);
            if (!info.Exists) return (null, null);
            if (info.Length > MaxFileBytes) return (null, "known-good.json is too large and was ignored.");
            var baseline = JsonSerializer.Deserialize<KnownGoodBaseline>(File.ReadAllText(_file), Json);
            return baseline?.Values is null
                ? (null, "known-good.json is incomplete and was ignored.")
                : (baseline, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, "known-good.json could not be read: " + ex.Message);
        }
    }

    // Display layouts and the in-game mute are session state with their own restore, not drift.
    private IEnumerable<(string Key, TweakOperation Operation, IReadOnlyList<string> TweakIds)> Distinct() =>
        _targets()
            .Where(t => t.Operation.Type is not (OperationType.DisplayLayout or OperationType.SystemSoundsMute))
            .GroupBy(t => KnownGoodResetService.KeyOf(t.Operation), StringComparer.Ordinal)
            .Select(g => (g.Key, g.First().Operation,
                (IReadOnlyList<string>)g.Select(t => t.TweakId).Distinct().ToList()));

    private KnownGoodValue Read(string key, TweakOperation operation)
    {
        if (_isPerUser(operation) && !_canUsePerUser())
            throw new UnauthorizedAccessException("Belongs to the desktop user, not this account.");
        var entry = _read(operation);
        return new(key, entry.ExistedBefore, entry.ValueKind, entry.Value);
    }

    private static bool Equal(OperationType type, KnownGoodValue a, KnownGoodValue b)
    {
        if (a.Existed != b.Existed) return false;
        if (!a.Existed) return true;
        if (a.Kind != b.Kind) return false;
        if (a.Value is not { } x || b.Value is not { } y) return a.Value is null && b.Value is null;
        if (type == OperationType.NetSetting && x.ValueKind == JsonValueKind.String && y.ValueKind == JsonValueKind.String)
            return string.Equals(x.GetString(), y.GetString(), StringComparison.OrdinalIgnoreCase);
        return JsonElement.DeepEquals(x, y);
    }

    private static string Label(TweakOperation operation) => $"{operation.Type} {operation.Path} {operation.Name}".Trim();

    private static (int, string) ReadWindows()
    {
        string edition = "";
        try
        {
            edition = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
                "EditionID", null) as string ?? "";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { }
        return (Environment.OSVersion.Version.Build, edition);
    }
}
