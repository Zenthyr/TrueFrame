using System.IO;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record ProfileLoadResult(IReadOnlyList<GameProfile> Profiles, IReadOnlyList<string> Errors);
public sealed record ProfileSaveResult(bool Success, string Message);
public sealed record LibrarySettings(IReadOnlyList<string> Excluded, IReadOnlyList<string> Folders, string? Problem);

/// <summary>
/// Reads and writes profiles.json in the user store. The file is user-writable, so it is validated on
/// every load; process ownership must still be checked by whoever applies a rule.
/// </summary>
public sealed class ProfileStoreService
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxProfiles = 200;
    private const int MaxRules = 50;
    private const int MaxNameLength = 128;
    private const int MaxExcluded = 500;
    private const int MaxFolders = 20;

    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "svchost", "dwm", "fontdrvhost", "audiodg", "explorer", "MsMpEng", "NisSrv",
        "SecurityHealthService", "TrueFrame",
        "vgc", "vgtray", "vgk", "FACEIT", "FACEITClient", "FACEITService",
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEService_x64"
    };

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _file;
    private readonly Func<CapabilityGate> _canWrite;

    public ProfileStoreService(string userStoreDirectory, PrivilegeService privileges)
        : this(userStoreDirectory, () => privileges.Check(writesMachine: false, writesPerUser: true)) { }

    internal ProfileStoreService(string userStoreDirectory, Func<CapabilityGate> canWrite)
    {
        _directory = userStoreDirectory;
        _file = Path.Combine(userStoreDirectory, "profiles.json");
        _canWrite = canWrite;
    }

    /// <summary>Never throws for a bad file: invalid entries are left out and described in Errors.</summary>
    public ProfileLoadResult Load()
    {
        lock (_gate)
        {
            var errors = new List<string>();
            var valid = new List<GameProfile>();
            var (document, problem) = Read();
            if (problem is not null) errors.Add(problem);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in document.Profiles.Take(MaxProfiles))
            {
                var reason = Validate(profile);
                if (reason is null && !names.Add(profile.ProcessName)) reason = "duplicate game";
                if (reason is null) valid.Add(profile);
                else errors.Add($"Profile '{profile?.ProcessName}' skipped: {reason}.");
            }
            if (document.Profiles.Count > MaxProfiles) errors.Add($"Only the first {MaxProfiles} profiles are read.");
            return new(valid, errors);
        }
    }

    /// <summary>Adds the profile, or replaces the one for the same game.</summary>
    public ProfileSaveResult Save(GameProfile profile)
    {
        if (Validate(profile) is { } reason) return new(false, $"Profile not saved: {reason}.");
        return Change(profiles =>
        {
            profiles.RemoveAll(p => SameGame(p, profile.ProcessName));
            if (profiles.Count >= MaxProfiles) return $"The limit is {MaxProfiles} profiles.";
            profiles.Add(profile);
            return null;
        });
    }

    public ProfileSaveResult Remove(string processName) => Change(profiles =>
        profiles.RemoveAll(p => SameGame(p, processName)) > 0 ? null : "No profile for that game.");

    public LibrarySettings LoadLibrarySettings()
    {
        lock (_gate)
        {
            var (document, problem) = Read();
            return new(
                (document.Excluded ?? new()).Where(n => !string.IsNullOrWhiteSpace(n)).Take(MaxExcluded).ToList(),
                (document.GameFolders ?? new()).Where(IsLocalFolder).Take(MaxFolders).ToList(), problem);
        }
    }

    public ProfileSaveResult SetExcluded(string processName, bool excluded) =>
        string.IsNullOrWhiteSpace(processName) || processName.Length > MaxNameLength
            ? new(false, "Invalid process name.")
            : ChangeDocument(d => EditList(d.Excluded, processName, excluded, MaxExcluded));

    public ProfileSaveResult SetGameFolder(string folder, bool included) =>
        included && !IsLocalFolder(folder)
            ? new(false, "Choose a folder on a local drive.")
            : ChangeDocument(d => EditList(d.GameFolders, folder, included, MaxFolders));

    // Network paths are refused: scanning one would send the user's credentials to another machine.
    private static bool IsLocalFolder(string? folder) =>
        folder is { Length: > 0 and <= 260 } && Path.IsPathFullyQualified(folder) && !folder.StartsWith(@"\\");

    private static string? EditList(List<string> list, string value, bool present, int limit)
    {
        list.RemoveAll(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase));
        if (!present) return null;
        if (list.Count >= limit) return $"The limit is {limit} entries.";
        list.Add(value);
        return null;
    }

    private static bool SameGame(GameProfile? profile, string processName) =>
        string.Equals(profile?.ProcessName, processName, StringComparison.OrdinalIgnoreCase);

    // Edits the raw list, so entries that fail validation are kept and not silently deleted.
    private ProfileSaveResult Change(Func<List<GameProfile>, string?> edit) =>
        ChangeDocument(document => edit(document.Profiles));

    private ProfileSaveResult ChangeDocument(Func<ProfileDocument, string?> edit)
    {
        lock (_gate)
        {
            var gate = _canWrite();
            if (!gate.Allowed) return new(false, gate.Reason!);
            try
            {
                var (document, problem) = Read();
                if (edit(document) is { } refused) return new(false, refused);
                var text = JsonSerializer.Serialize(document, Json);
                if (System.Text.Encoding.UTF8.GetByteCount(text) > MaxFileBytes)
                    return new(false, "profiles.json would be too large.");
                Directory.CreateDirectory(_directory);
                SnapshotPolicy.RejectLinks(_directory, _file, _file + ".tmp", _file + ".bad");
                // Keep an unreadable file for the user instead of overwriting it.
                if (problem is not null && File.Exists(_file)) File.Move(_file, _file + ".bad", true);
                File.WriteAllText(_file + ".tmp", text);
                File.Move(_file + ".tmp", _file, true);
                return new(true, problem is null ? "Saved." : "Saved. The unreadable file was kept as profiles.json.bad.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new(false, ex.Message);
            }
        }
    }

    private (ProfileDocument Document, string? Problem) Read()
    {
        try
        {
            SnapshotPolicy.RejectLinks(_directory, _file);
            var info = new FileInfo(_file);
            if (!info.Exists) return (new(), null);
            if (info.Length > MaxFileBytes) return (new(), "profiles.json is too large and was not read.");
            var document = JsonSerializer.Deserialize<ProfileDocument>(File.ReadAllText(_file), Json);
            if (document?.Profiles is null) return (new(), "profiles.json has no profile list.");
            if (document.Version != ProfileDocument.CurrentVersion)
                return (new(), $"profiles.json version {document.Version} is not supported.");
            return (document, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            return (new(), "profiles.json could not be read: " + ex.Message);
        }
    }

    /// <summary>Null when the profile is acceptable; otherwise what is wrong with it.</summary>
    public static string? Validate(GameProfile? profile)
    {
        if (profile is null) return "empty entry";
        if (ValidateName(profile.ProcessName) is { } name) return name;
        if (profile.DisplayName is null || profile.DisplayName.Length > MaxNameLength) return "invalid display name";
        if (profile.Vibrance != 0 && profile.Vibrance is < 50 or > 100) return "vibrance must be 0 or 50 to 100";
        if (profile.BackgroundRules is null) return "missing background rule list";
        if (profile.BackgroundRules.Count > MaxRules) return $"more than {MaxRules} background rules";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in profile.BackgroundRules)
        {
            if (rule is null) return "empty background rule";
            if (ValidateName(rule.ProcessName) is { } reason) return $"rule '{rule.ProcessName}': {reason}";
            if (rule.ProcessName.Equals(profile.ProcessName, StringComparison.OrdinalIgnoreCase))
                return "a background rule targets the game itself";
            if (!seen.Add(rule.ProcessName)) return $"two rules for '{rule.ProcessName}'";
            if (!Enum.IsDefined(rule.Priority)) return $"rule '{rule.ProcessName}': unknown priority";
            if (rule.AffinityMask < 0) return $"rule '{rule.ProcessName}': invalid affinity mask";
        }
        return null;
    }

    private static string? ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim()) return "process name is empty or padded";
        if (name.Length > MaxNameLength) return "process name is too long";
        if (name.Any(c => c < ' ' || "\\/:*?\"<>|".Contains(c))) return "process name must not contain a path";
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "leave out the .exe extension";
        return Protected.Contains(name) ? "protected system or anti-cheat process" : null;
    }
}
