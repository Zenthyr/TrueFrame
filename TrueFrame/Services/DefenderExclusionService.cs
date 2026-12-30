using System.IO;
using System.Text.Json;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Adds one game folder to Defender's exclusions, with the previous state saved first. Never part of a
/// preset or batch, and never turns Defender off.
/// </summary>
public sealed class DefenderExclusionService(RegistryBackupService backup, AntiCheatGuardService guard)
{
    private const string IdPrefix = "defender:";

    /// <summary>Null when the folder is narrow enough to exclude; otherwise why it is refused.</summary>
    public static string? Reject(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal))
            return "Choose a folder on a local drive.";
        if (folder.IndexOfAny(['*', '?', '%']) >= 0) return "Wildcards and variables are not allowed.";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var below = full[(Path.GetPathRoot(full) ?? "").Length..]
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (below.Length < 2) return "This folder is too broad. Choose one game's own folder.";

        static bool Within(string child, string parent) => parent.Length > 0 &&
            (child + Path.DirectorySeparatorChar).StartsWith(
                Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

        var profile = Special(Environment.SpecialFolder.UserProfile);
        string[] neverInside =
        [
            Special(Environment.SpecialFolder.Windows), Path.GetTempPath(),
            profile.Length == 0 ? "" : Path.Combine(profile, "Downloads"),
            Special(Environment.SpecialFolder.DesktopDirectory),
        ];
        if (neverInside.Any(p => Within(full, p))) return "Downloads, Desktop, Temp and Windows stay scanned.";
        Environment.SpecialFolder[] neverWhole =
        [
            Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.MyDocuments,
        ];
        return neverWhole.Any(f => Within(Special(f), full))
            ? "This folder contains system or profile data. Choose one game's own folder." : null;
    }

    /// <summary>Excluded folders that have a saved previous state.</summary>
    public IReadOnlyList<string> List() => backup.GetEntries()
        .Where(e => e.Type == OperationType.DefenderExclusion).Select(e => e.Name)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public void Add(string folder)
    {
        if (Reject(folder) is { } reason) throw new InvalidOperationException(reason);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        // A link would move the exclusion's real contents somewhere the checks above never saw.
        for (var level = full; level is not null; level = Path.GetDirectoryName(level))
            SnapshotPolicy.RejectLinks(level);

        backup.Apply(new TweakDefinition
        {
            Id = Id(full), NameKey = Id(full), Category = "Storage", Risk = RiskLevel.Advanced,
            Domain = TweakDomain.Storage, AntiCheatSafe = true, RequiresAdmin = true,
            Operations =
            [
                new TweakOperation
                {
                    Type = OperationType.DefenderExclusion, Path = "defender", Name = full,
                    Value = JsonSerializer.SerializeToElement(true),
                },
            ],
        }, guard.SafeMode);

        // Tamper protection or a policy can ignore the change without an error.
        if (DefenderExclusionNative.Read(full)) return;
        backup.Revert(Id(full));
        throw new InvalidOperationException("Windows did not accept the exclusion.");
    }

    public IReadOnlyList<string> Remove(string folder) => backup.Revert(Id(folder));

    private static string Id(string folder) => IdPrefix + folder.ToLowerInvariant();
}
