using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

public sealed record SnapshotEntry
{
    public OperationType Type { get; init; }
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public bool ExistedBefore { get; init; }
    public RegistryValueKind ValueKind { get; init; }
    public JsonElement? Value { get; init; }
    public string? ExistingAncestor { get; init; }
    public HashSet<string> Owners { get; init; } = new();
}

public sealed class RegistryBackupService
{
    private const string FileName = "snapshot.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly PrivilegeService _privileges;
    private readonly string _userSid;
    private readonly string _systemFile;
    private readonly string _userFile;

    /// <summary>%ProgramData%\TrueFrame: machine-wide state, Administrators and SYSTEM only.</summary>
    public string SystemStoreDirectory { get; }
    /// <summary>%LocalAppData%\TrueFrame, or TrueFrameData when portable: per-user state. Never trusted for machine-wide writes.</summary>
    public string UserStoreDirectory { get; }

    /// <summary>For recovery markers: an elevated process only trusts the admin-only store.</summary>
    public string RecoveryDirectory => _privileges.IsElevated ? SystemStoreDirectory : UserStoreDirectory;

    public RegistryBackupService(PrivilegeService privileges)
    {
        _privileges = privileges;
        using (var identity = WindowsIdentity.GetCurrent()) _userSid = identity.User!.Value;
        SystemStoreDirectory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TrueFrame");
        UserStoreDirectory = PortableMode.Resolve(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrueFrame")).Directory;
        _systemFile = System.IO.Path.Combine(SystemStoreDirectory, FileName);
        _userFile = System.IO.Path.Combine(UserStoreDirectory, FileName);
        // Standard User Mode must start without any access to the system store.
        if (privileges.IsElevated) SecureDirectory(SystemStoreDirectory);
        Directory.CreateDirectory(UserStoreDirectory);
    }

    private static void SecureDirectory(string path)
    {
        SnapshotPolicy.RejectLinks(path);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(admins);
        foreach (var sid in new[] { admins, system })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) { dir.Create(acl); return; }
        var owner = dir.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (!admins.Equals(owner) && !system.Equals(owner))
            throw new InvalidOperationException($"{path} was created by a non-admin. Delete it and retry.");
        dir.SetAccessControl(acl);
    }

    public void Apply(TweakDefinition tweak, bool antiCheatSafeMode) => Change(tweak, antiCheatSafeMode, remove: false);

    /// <summary>Deletes registry values (never keys), saving each one first so Revert writes it back.</summary>
    public void RemoveValues(TweakDefinition tweak, bool antiCheatSafeMode) => Change(tweak, antiCheatSafeMode, remove: true);

    /// <summary>True when a saved original already exists for this setting.</summary>
    public bool IsHeld(TweakOperation operation)
    {
        var op = Normalize(operation);
        return GetEntries().Any(e => Same(e, op));
    }

    /// <summary>Owners holding at least one machine-wide value.</summary>
    public HashSet<string> MachineOwners() =>
        GetEntries().Where(e => !IsPerUser(e)).SelectMany(e => e.Owners).ToHashSet();

    /// <summary>Why this process may not change the setting, or null when it may.</summary>
    public string? Refusal(TweakOperation operation)
    {
        bool perUser = IsPerUser(Normalize(operation));
        var gate = _privileges.Check(writesMachine: !perUser, writesPerUser: perUser);
        return gate.Allowed ? null : gate.Reason;
    }

    private void Change(TweakDefinition tweak, bool antiCheatSafeMode, bool remove)
    {
        lock (_gate)
        {
            var ops = tweak.Operations.Select(Normalize).ToList();
            if (ops.Any(DriverGuard.IsBlocked))
                throw new InvalidOperationException($"'{tweak.Id}' is blocked: it touches WinRing0 or hidusbf.");
            if (antiCheatSafeMode && (!tweak.AntiCheatSafe || ops.Any(IsForbidden)))
                throw new InvalidOperationException($"'{tweak.Id}' is blocked by Anti-Cheat Safe Mode.");
            if (remove && ops.Any(o => o.Type != OperationType.Registry))
                throw new NotSupportedException($"'{tweak.Id}': only registry values can be removed.");
            bool perUser = ops.Any(IsPerUser);
            var gate = _privileges.Check(writesMachine: !ops.All(IsPerUser), writesPerUser: perUser);
            if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);

            var system = _privileges.IsElevated ? Load(_systemFile) : new();
            var user = perUser ? LoadUser() : new();
            try
            {
                foreach (var op in ops)
                {
                    // A per-user entry recorded by 0.1.0 in the system store holds the true original.
                    bool useSystem = !IsPerUser(op) || system.Exists(s => Same(s, op));
                    var store = useSystem ? system : user;
                    var entry = store.Find(s => Same(s, op));
                    if (entry is null) store.Add(entry = Capture(op));
                    entry.Owners.Add(tweak.Id);
                    if (useSystem) Save(_systemFile, store); else SaveUser(store); // persisted first
                    if (remove) DeleteValue(op.Path, op.Name);
                    else Write(op.Type, op.Path, op.Name, op.ValueKind, op.Value);
                }
            }
            catch (Exception ex)
            {
                var errors = Revert(tweak.Id);
                throw new InvalidOperationException(
                    $"Apply failed: {ex.Message} {string.Join(" ", errors)}", ex);
            }
        }
    }

    public List<string> Revert(string tweakId) => Restore(tweakId);

    /// <summary>Returns everything that failed or was skipped; empty means fully restored.</summary>
    public List<string> RestoreAll() => Restore(null);

    /// <summary>Entries this process can read. The system store is visible only when elevated.</summary>
    public IReadOnlyList<SnapshotEntry> GetEntries()
    {
        lock (_gate)
        {
            var entries = _privileges.IsElevated ? Load(_systemFile) : new();
            entries.AddRange(LoadUser());
            return entries;
        }
    }

    /// <summary>
    /// Whether Windows currently holds the value this operation writes. Read-only; throws if it cannot be read.
    /// A firewall rule is checked for existence only.
    /// </summary>
    public bool Matches(TweakOperation operation)
    {
        lock (_gate)
        {
            var op = Normalize(operation);
            if (op.Type == OperationType.FirewallRule) return FirewallRuleNative.Exists(op.Path);
            var now = Capture(op);
            if (!now.ExistedBefore || now.Value is not { } actual) return false;
            var wanted = op.Value;
            switch (op.Type)
            {
                case OperationType.DisplayLayout:
                    return DisplayProfileService.Differences(DisplayLayoutRequest.Parse(wanted.GetString()!).Profile,
                        DisplayLayoutRequest.Parse(actual.GetString()!).Profile).Count == 0;
                case OperationType.GroupMember or OperationType.UserRight or OperationType.ScheduledTask
                    or OperationType.MemoryCompression or OperationType.DefenderExclusion
                    or OperationType.SystemSoundsMute:
                    return actual.GetBoolean() == wanted.GetBoolean();
                case OperationType.AudioSetting:
                    return actual.GetString() == wanted.GetString();
                case OperationType.NetSetting:
                    return string.Equals(actual.GetString(), wanted.GetString(), StringComparison.OrdinalIgnoreCase);
                case OperationType.PowerSetting:
                    return actual.GetUInt32() == wanted.GetUInt32();
                case OperationType.BcdEdit:
                    return BcdValue(actual.GetString()!) == BcdValue(wanted.GetString()!);
            }
            if (now.ValueKind != op.ValueKind) return false;
            return op.ValueKind switch
            {
                RegistryValueKind.DWord => unchecked((int)actual.GetInt64()) == unchecked((int)wanted.GetInt64()),
                RegistryValueKind.QWord => actual.GetInt64() == wanted.GetInt64(),
                RegistryValueKind.String or RegistryValueKind.ExpandString => actual.GetString() == wanted.GetString(),
                RegistryValueKind.MultiString =>
                    actual.Deserialize<string[]>()!.SequenceEqual(wanted.Deserialize<string[]>()!),
                RegistryValueKind.Binary or RegistryValueKind.None =>
                    actual.GetBytesFromBase64().SequenceEqual(wanted.GetBytesFromBase64()),
                _ => throw new NotSupportedException($"Registry kind {op.ValueKind}")
            };
        }
    }

    /// <summary>What Windows holds now for this operation. Read-only; throws if it cannot be read.</summary>
    public SnapshotEntry ReadCurrent(TweakOperation operation)
    {
        lock (_gate)
        {
            var op = Normalize(operation);
            // Capture refuses an existing firewall rule, so a rule is reported as present or absent.
            if (op.Type == OperationType.FirewallRule)
                return new SnapshotEntry { Type = op.Type, Path = op.Path, Name = op.Name,
                    ExistedBefore = FirewallRuleNative.Exists(op.Path) };
            return Capture(op);
        }
    }

    public bool IsPerUserOperation(TweakOperation operation) => IsPerUser(Normalize(operation));

    // bcdedit prints Yes or No for values that can be set as true/on or false/off.
    private static string BcdValue(string value) => value.ToLowerInvariant() switch
    {
        "true" or "on" or "yes" => "yes",
        "false" or "off" or "no" => "no",
        var other => other
    };

    private List<string> Restore(string? tweakId)
    {
        lock (_gate)
        {
            var errors = new List<string>();
            // User store first: the system store then has the last word on any value in both.
            bool foundInUser = false;
            try { foundInUser = RestoreUserStore(tweakId, errors); }
            catch (Exception ex) { errors.Add("User store: " + ex.Message); }

            if (_privileges.IsElevated)
            {
                try { RestoreSystemStore(tweakId, errors); }
                catch (Exception ex) { errors.Add("System store: " + ex.Message); }
            }
            else if (Directory.Exists(SystemStoreDirectory) && (tweakId is null || !foundInUser))
                errors.Add($"Skipped system store: {PrivilegeService.AdminRequired}.");
            return errors;
        }
    }

    private bool RestoreUserStore(string? tweakId, List<string> errors)
    {
        var snapshot = LoadUser();
        bool found = false;
        foreach (var entry in Enumerable.Reverse(snapshot).ToList())
        {
            var rejected = SnapshotPolicy.RejectUserEntry(entry, _userSid);
            if (rejected is not null)
            {
                errors.Add($"Skipped user-store entry {entry?.Path}: {rejected}.");
                continue;
            }
            if (tweakId is not null && !entry.Owners.Contains(tweakId)) continue;
            found = true;
            var gate = _privileges.Check(writesMachine: false, writesPerUser: true);
            if (!gate.Allowed) { errors.Add($"Skipped {entry.Path} {entry.Name}: {gate.Reason}"); continue; }
            RestoreOne(snapshot, entry, tweakId, errors);
        }
        if (found) SaveUser(snapshot);
        return found;
    }

    private void RestoreSystemStore(string? tweakId, List<string> errors)
    {
        var snapshot = Load(_systemFile);
        bool found = false;
        foreach (var entry in Enumerable.Reverse(snapshot).ToList())
        {
            if (tweakId is not null && !entry.Owners.Contains(tweakId)) continue;
            found = true;
            if (SnapshotPolicy.IsOtherUser(entry.Path, _userSid))
            {
                errors.Add($"Skipped {entry.Path} {entry.Name}: belongs to another user.");
                continue;
            }
            var gate = _privileges.Check(!IsPerUser(entry), IsPerUser(entry));
            if (!gate.Allowed) { errors.Add($"Skipped {entry.Path} {entry.Name}: {gate.Reason}"); continue; }
            RestoreOne(snapshot, entry, tweakId, errors);
        }
        if (found) Save(_systemFile, snapshot);
    }

    private void RestoreOne(List<SnapshotEntry> snapshot, SnapshotEntry entry, string? tweakId, List<string> errors)
    {
        // Another tweak still needs the value: drop this owner only.
        if (tweakId is not null && entry.Owners.Count > 1) { entry.Owners.Remove(tweakId); return; }
        try { RestoreEntry(entry); snapshot.Remove(entry); }
        catch (Exception ex) { errors.Add($"{entry.Path} {entry.Name}: {ex.Message}"); }
    }

    private bool IsPerUser(TweakOperation op) => SnapshotPolicy.IsPerUser(op.Type, op.Path, _userSid);
    private bool IsPerUser(SnapshotEntry e) => SnapshotPolicy.IsPerUser(e.Type, e.Path, _userSid);

    private static TweakOperation Normalize(TweakOperation op) => op.Type switch
    {
        OperationType.Service => op with
        {
            Type = OperationType.Registry, Name = "Start", ValueKind = RegistryValueKind.DWord,
            Path = @"HKLM\SYSTEM\CurrentControlSet\Services\" + op.Path
        },
        // Pin HKCU to this SID so a restore targets the same user's hive.
        OperationType.Registry when op.Path.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) =>
            op with { Path = $@"HKU\{WindowsIdentity.GetCurrent().User!.Value}\{op.Path[5..]}" },
        _ => op
    };

    private static bool IsForbidden(TweakOperation op)
    {
        string[] paths = { @"\DeviceGuard", @"\SecureBoot", @"\Control\CI", @"\TPM", @"\Services\vg" };
        string[] bcd = { "testsigning", "nointegritychecks", "debug", "loadoptions", "hypervisorlaunchtype" };
        return op.Type == OperationType.BcdEdit
            ? bcd.Contains(op.Name, StringComparer.OrdinalIgnoreCase)
            : paths.Any(p => op.Path.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Same(SnapshotEntry e, TweakOperation op) => e.Type == op.Type &&
        e.Path.Equals(op.Path, StringComparison.OrdinalIgnoreCase) &&
        e.Name.Equals(op.Name, StringComparison.OrdinalIgnoreCase);

    private static SnapshotEntry Capture(TweakOperation op)
    {
        var entry = new SnapshotEntry { Type = op.Type, Path = op.Path, Name = op.Name };
        if (op.Type == OperationType.GroupMember)
            return entry with { ExistedBefore = true, Value = ToJson(GroupMemberNative.IsMember(op.Path, op.Name)) };
        if (op.Type == OperationType.AudioSetting)
            return entry with { ExistedBefore = true, Value = ToJson(AudioNative.Read(op.Path, op.Name)) };
        if (op.Type == OperationType.UserRight)
            return entry with { ExistedBefore = true, Value = ToJson(UserRightNative.Has(op.Path)) };
        if (op.Type == OperationType.FirewallRule)
        {
            // A rule with this name that no snapshot records is never overwritten or later deleted.
            if (FirewallRuleNative.Exists(op.Path))
                throw new InvalidOperationException($"Firewall rule '{op.Path}' already exists. Remove it first.");
            return entry;
        }
        if (op.Type == OperationType.NetSetting)
            return entry with { ExistedBefore = true, Value = ToJson(NetSettingNative.Read(op.Path, op.Name)) };
        if (op.Type == OperationType.DefenderExclusion)
            return entry with { ExistedBefore = true, Value = ToJson(DefenderExclusionNative.Read(op.Name)) };
        if (op.Type == OperationType.MemoryCompression)
            return entry with { ExistedBefore = true, Value = ToJson(MemoryCompressionNative.Read()) };
        if (op.Type == OperationType.DisplayLayout)
            return entry with
            {
                ExistedBefore = true,
                Value = ToJson(new DisplayLayoutRequest(DisplayProfileService.Capture("original"), Persist: true).Serialize()),
            };
        if (op.Type == OperationType.SystemSoundsMute)
            return entry with { ExistedBefore = true, Value = ToJson(SystemSoundsNative.Read(op.Path)) };
        if (op.Type == OperationType.PowerSetting)
        {
            var current = PowerPlanNative.ReadAc(op.Path)
                ?? throw new NotSupportedException("This power plan has no such setting.");
            return entry with { ExistedBefore = true, Value = ToJson(current) };
        }
        if (op.Type == OperationType.ScheduledTask)
        {
            var xml = XDocument.Parse(Run("schtasks.exe", "/Query", "/TN", op.Path, "/XML").Trim());
            var ns = xml.Root!.Name.Namespace;
            bool enabled = (string?)xml.Root.Element(ns + "Settings")?.Element(ns + "Enabled") != "false";
            return entry with { ExistedBefore = true, Value = ToJson(enabled) };
        }
        if (op.Type == OperationType.BcdEdit)
        {
            var parts = Run("bcdedit.exe", "/enum", "{current}")
                .Split('\n')
                .Select(l => l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p.Length == 2 && p[0].Equals(op.Name, StringComparison.OrdinalIgnoreCase));
            if (parts is null) return entry;
            var value = parts[1].Trim();
            // bcdedit output is localized; refuse what we could not write back.
            string[] known = { "yes", "no", "default", "legacy", "enhanced", "auto", "off" };
            if (!known.Contains(value.ToLowerInvariant()) && !value.All(char.IsDigit))
                throw new NotSupportedException($"Cannot safely back up BCD value '{value}'.");
            return entry with { ExistedBefore = true, Value = ToJson(value) };
        }
        var (hive, sub) = Split(op.Path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        var ancestor = sub;
        while (ancestor.Length > 0)
        {
            using var probe = root.OpenSubKey(ancestor);
            if (probe is not null) break;
            ancestor = ancestor[..Math.Max(0, ancestor.LastIndexOf('\\'))];
        }
        entry = entry with { ExistingAncestor = ancestor };
        using var key = root.OpenSubKey(sub);
        var raw = key?.GetValue(op.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return raw is null ? entry
            : entry with { ExistedBefore = true, ValueKind = key!.GetValueKind(op.Name), Value = ToJson(raw) };
    }

    private void DeleteValue(string path, string name)
    {
        var (hive, sub) = Split(path);
        GuardUserHive(hive, sub);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(sub, true);
        key?.DeleteValue(name, false);
    }

    private void RestoreEntry(SnapshotEntry e)
    {
        // A deleted power plan has nothing left to restore.
        if (e.Type == OperationType.PowerSetting && PowerPlanNative.ReadAc(e.Path) is null) return;
        if (e.Type == OperationType.FirewallRule) { FirewallRuleNative.Remove(e.Path); return; }
        if (e.ExistedBefore) { Write(e.Type, e.Path, e.Name, e.ValueKind, e.Value!.Value); return; }
        if (e.Type == OperationType.BcdEdit)
        {
            // Skip if the apply never created it.
            if (Run("bcdedit.exe", "/enum", "{current}").Split('\n')
                .Any(l => l.StartsWith(e.Name + " ", StringComparison.OrdinalIgnoreCase)))
                Run("bcdedit.exe", "/deletevalue", "{current}", e.Name);
            return;
        }
        var (hive, sub) = Split(e.Path);
        GuardUserHive(hive, sub);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using (var key = root.OpenSubKey(sub, true)) key?.DeleteValue(e.Name, false);
        while (sub.Length > (e.ExistingAncestor?.Length ?? sub.Length))
        {
            using (var key = root.OpenSubKey(sub))
                if (key is not null && (key.ValueCount > 0 || key.SubKeyCount > 0)) break;
            root.DeleteSubKey(sub, false);
            sub = sub[..Math.Max(0, sub.LastIndexOf('\\'))];
        }
    }

    private void Write(OperationType type, string path, string name, RegistryValueKind kind, JsonElement v)
    {
        if (type == OperationType.GroupMember)
            GroupMemberNative.Set(path, name, v.GetBoolean());
        else if (type == OperationType.AudioSetting)
            AudioNative.Write(path, name, v.GetString()!);
        else if (type == OperationType.UserRight)
            UserRightNative.Set(path, v.GetBoolean());
        else if (type == OperationType.FirewallRule)
            FirewallRuleNative.Add(path, name, v.GetString()!);
        else if (type == OperationType.NetSetting)
            NetSettingNative.Write(path, name, v.GetString()!);
        else if (type == OperationType.DefenderExclusion)
            DefenderExclusionNative.Write(name, v.GetBoolean());
        else if (type == OperationType.DisplayLayout)
        {
            var request = DisplayLayoutRequest.Parse(v.GetString()!);
            DisplayApplier.Apply(request.Profile, request.Persist);
        }
        else if (type == OperationType.SystemSoundsMute)
            SystemSoundsNative.Write(path, v.GetBoolean());
        else if (type == OperationType.MemoryCompression)
            MemoryCompressionNative.Write(v.GetBoolean());
        else if (type == OperationType.PowerSetting)
            PowerPlanNative.WriteAc(path, v.GetUInt32());
        else if (type == OperationType.ScheduledTask)
            Run("schtasks.exe", "/Change", "/TN", path, v.GetBoolean() ? "/ENABLE" : "/DISABLE");
        else if (type == OperationType.BcdEdit)
            Run("bcdedit.exe", "/set", "{current}", name, v.GetString()!);
        else
        {
            object value = kind switch
            {
                // DWORDs may be written as 4294967295 or -1.
                RegistryValueKind.DWord => unchecked((int)v.GetInt64()),
                RegistryValueKind.QWord => v.GetInt64(),
                RegistryValueKind.String or RegistryValueKind.ExpandString => v.GetString()!,
                RegistryValueKind.MultiString => v.Deserialize<string[]>()!,
                RegistryValueKind.Binary or RegistryValueKind.None => v.GetBytesFromBase64(),
                _ => throw new NotSupportedException($"Registry kind {kind}")
            };
            var (hive, sub) = Split(path);
            GuardUserHive(hive, sub);
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.CreateSubKey(sub, true);
            key.SetValue(name, value, kind);
        }
    }

    private void GuardUserHive(RegistryHive hive, string subKey)
    {
        if (_privileges.IsElevated && hive == RegistryHive.Users) RegistryLinkGuard.EnsureNoLinks(subKey);
    }

    private static (RegistryHive, string) Split(string path)
    {
        var p = path.Split('\\', 2);
        var hive = p[0].ToUpperInvariant() switch
        {
            "HKLM" => RegistryHive.LocalMachine,
            "HKU" => RegistryHive.Users,
            _ => throw new ArgumentException($"Unsupported hive: {path}")
        };
        return (hive, p[1]);
    }

    private static JsonElement ToJson(object value) => JsonSerializer.SerializeToElement(value, value.GetType());

    private static string Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, exe))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output
            : throw new InvalidOperationException($"{exe}: {error.Result.Trim()} {output.Trim()}");
    }

    // A corrupt snapshot throws rather than being overwritten.
    private static List<SnapshotEntry> Load(string file) => File.Exists(file)
        ? JsonSerializer.Deserialize<List<SnapshotEntry>>(File.ReadAllText(file), Json)!
        : new();

    private List<SnapshotEntry> LoadUser()
    {
        SnapshotPolicy.RejectLinks(UserStoreDirectory, _userFile);
        return Load(_userFile);
    }

    private void SaveUser(List<SnapshotEntry> entries)
    {
        SnapshotPolicy.RejectLinks(UserStoreDirectory, _userFile, _userFile + ".tmp");
        Save(_userFile, entries);
    }

    private static void Save(string file, List<SnapshotEntry> entries)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(entries, Json));
        File.Move(file + ".tmp", file, true);
    }
}
