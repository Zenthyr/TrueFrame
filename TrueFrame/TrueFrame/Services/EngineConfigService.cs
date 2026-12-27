using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrueFrame.Services;

public sealed record EngineConfigTarget(string Project, string Path);
public sealed record IniChange(string Key, string Value, string? Previous);
public sealed record EngineConfigEntry(string Id, string Project, string Path, bool Existed, bool AddedSection,
    string AppliedHash, IReadOnlyList<IniChange> Changes);

/// <summary>
/// Experimental Unreal Engine.ini edits. Many games ignore or overwrite them, so measure before keeping them.
/// Per-user files only; games that protect their config with anti-cheat are refused.
/// </summary>
public sealed class EngineConfigService(string userStoreDirectory, PrivilegeService privileges)
{
    private const string Section = "[SystemSettings]";
    private static readonly string[] Refused = ["ShooterGame", "VALORANT", "FortniteGame"];
    private static readonly (string Key, string Value)[] Settings =
    [
        ("r.CreateShadersOnLoad", "1"),
        ("s.AsyncLoadingThreadEnabled", "1"),
        ("r.MotionBlurQuality", "0")
    ];

    private readonly string _backups = System.IO.Path.Combine(userStoreDirectory, "EngineConfigs");
    private readonly string _journal = System.IO.Path.Combine(userStoreDirectory, "engine-configs.json");

    private static string LocalData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public IReadOnlyList<EngineConfigTarget> Find()
    {
        var found = new List<EngineConfigTarget>();
        foreach (var project in Directory.EnumerateDirectories(LocalData))
            foreach (var platform in new[] { "Windows", "WindowsNoEditor" })
            {
                var folder = System.IO.Path.Combine(project, "Saved", "Config", platform);
                var name = System.IO.Path.GetFileName(project);
                if (Directory.Exists(folder) && !Refused.Contains(name, StringComparer.OrdinalIgnoreCase))
                    found.Add(new(name, System.IO.Path.Combine(folder, "Engine.ini")));
            }
        return found;
    }

    public IReadOnlyList<EngineConfigEntry> List() => File.Exists(_journal)
        ? JsonSerializer.Deserialize<List<EngineConfigEntry>>(File.ReadAllText(_journal))
          ?? throw new InvalidDataException("The engine config journal is damaged.")
        : [];

    public EngineConfigEntry Apply(EngineConfigTarget target)
    {
        Demand();
        var path = Validate(target.Project, target.Path);
        if (List().Any(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This file is already tuned. Revert it first.");

        bool existed = File.Exists(path);
        if (existed && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            throw new InvalidOperationException("Engine.ini is read-only; it was left unchanged.");
        var (lines, encoding) = Read(path);
        bool addedSection = SectionStart(lines) < 0;
        var changes = new List<IniChange>();
        foreach (var (key, value) in Settings)
        {
            int at = FindKey(lines, key);
            changes.Add(new(key, value, at < 0 ? null : lines[at]));
            if (at >= 0) lines[at] = $"{key}={value}";
            else
            {
                if (SectionStart(lines) < 0) lines.Add(Section);
                lines.Insert(SectionStart(lines) + 1, $"{key}={value}");
            }
        }

        var id = Guid.NewGuid().ToString("N");
        var bytes = Encode(lines, encoding);
        var entry = new EngineConfigEntry(id, target.Project, path, existed, addedSection, Hash(bytes), changes);
        Directory.CreateDirectory(_backups);
        SnapshotPolicy.RejectLinks(userStoreDirectory, _backups, Backup(id));
        if (existed) File.Copy(path, Backup(id), overwrite: false);
        Write(List().Append(entry)); // the original is saved before the file changes
        Replace(path, bytes);
        return entry;
    }

    /// <summary>Restores the exact original if untouched since; otherwise undoes only keys that still hold our values.</summary>
    public void Revert(string id)
    {
        Demand();
        var entry = List().FirstOrDefault(e => e.Id == id);
        if (entry is null) return;
        if (!Guid.TryParseExact(entry.Id, "N", out _)) throw new InvalidDataException("Bad journal entry.");
        var path = Validate(entry.Project, entry.Path);

        if (File.Exists(path))
        {
            if (Hash(File.ReadAllBytes(path)) == entry.AppliedHash)
            {
                if (entry.Existed)
                {
                    SnapshotPolicy.RejectLinks(userStoreDirectory, _backups, Backup(id));
                    Replace(path, File.ReadAllBytes(Backup(id)));
                }
                else File.Delete(path);
            }
            else
            {
                var (lines, encoding) = Read(path);
                foreach (var change in entry.Changes)
                {
                    int at = FindKey(lines, change.Key);
                    if (at < 0 || Value(lines[at]) != change.Value) continue; // changed by the game or the user
                    if (change.Previous is null) lines.RemoveAt(at);
                    else lines[at] = change.Previous;
                }
                int start = SectionStart(lines);
                if (entry.AddedSection && start >= 0
                    && lines.Skip(start + 1).TakeWhile(l => !l.TrimStart().StartsWith('[')).All(string.IsNullOrWhiteSpace))
                    lines.RemoveAt(start);
                Replace(path, Encode(lines, encoding));
            }
        }
        Write(List().Where(e => e.Id != id));
        // The journal no longer references the backup, so a failed delete only leaves a spare file.
        try { File.Delete(Backup(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex.Message); }
    }

    public List<string> RestoreAll()
    {
        var errors = new List<string>();
        foreach (var entry in List())
        {
            try { Revert(entry.Id); }
            catch (Exception ex) { errors.Add($"{entry.Project}: {ex.Message}"); }
        }
        return errors;
    }

    private string Backup(string id) => System.IO.Path.Combine(_backups, id + ".bak");

    private void Demand()
    {
        var gate = privileges.Check(writesMachine: false, writesPerUser: true);
        if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
    }

    // Only <LocalAppData>\<project>\Saved\Config\<platform>\Engine.ini, with no links on the way.
    private static string Validate(string project, string path)
    {
        if (Refused.Contains(project, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{project} is protected by anti-cheat rules; its config is not edited.");
        var full = System.IO.Path.GetFullPath(path);
        bool allowed = project == System.IO.Path.GetFileName(project) && new[] { "Windows", "WindowsNoEditor" }.Any(platform =>
            full.Equals(System.IO.Path.Combine(LocalData, project, "Saved", "Config", platform, "Engine.ini"),
                StringComparison.OrdinalIgnoreCase));
        if (!allowed) throw new InvalidOperationException("Not an Unreal Engine user config path.");
        if (File.Exists(full) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Engine.ini is a link.");
        for (var d = new DirectoryInfo(System.IO.Path.GetDirectoryName(full)!); d is not null; d = d.Parent)
            if (d.Exists && d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"{d.FullName} is a link.");
        if (Process.GetProcesses().Any(p => p.ProcessName.Equals(project, StringComparison.OrdinalIgnoreCase)
                || p.ProcessName.StartsWith(project + "-Win", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Close the game first; it rewrites its config on exit.");
        return full;
    }

    private static (List<string> Lines, Encoding Encoding) Read(string path)
    {
        if (!File.Exists(path)) return ([], new UTF8Encoding(false));
        using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return (lines, reader.CurrentEncoding);
    }

    private static byte[] Encode(List<string> lines, Encoding encoding) =>
        [.. encoding.GetPreamble(), .. encoding.GetBytes(string.Concat(lines.Select(l => l + "\r\n")))];

    private static int SectionStart(List<string> lines) =>
        lines.FindIndex(l => l.Trim().Equals(Section, StringComparison.OrdinalIgnoreCase));

    // Index of the last assignment of the key inside [SystemSettings], which is the one that wins.
    private static int FindKey(List<string> lines, string key)
    {
        int found = -1;
        bool inside = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('[')) inside = line.Equals(Section, StringComparison.OrdinalIgnoreCase);
            else if (inside && line.Split('=')[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) found = i;
        }
        return found;
    }

    private static string Value(string line) => line[(line.IndexOf('=') + 1)..].Trim();

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Replace(string path, byte[] bytes)
    {
        var temp = path + ".tf-tmp";
        if (File.Exists(temp)) File.Delete(temp);
        using (var stream = new FileStream(temp, FileMode.CreateNew)) stream.Write(bytes);
        File.Move(temp, path, overwrite: true);
    }

    private void Write(IEnumerable<EngineConfigEntry> entries)
    {
        var list = entries.ToList();
        Directory.CreateDirectory(userStoreDirectory);
        SnapshotPolicy.RejectLinks(userStoreDirectory, _journal, _journal + ".tmp");
        File.WriteAllText(_journal + ".tmp", JsonSerializer.Serialize(list));
        File.Move(_journal + ".tmp", _journal, overwrite: true);
    }
}
