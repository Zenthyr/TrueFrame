using System.IO;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>Names maps tweak id to its shown name. Errors are profile files that could not be read.</summary>
public sealed record ProfileComparison(
    ProfileDiffResult Result, IReadOnlyDictionary<string, string> Names, IReadOnlyList<string> Errors);

/// <summary>Read-only .trueframe comparison with this PC. Same rules as the --diff switch.</summary>
public sealed partial class TweakListViewModel
{
    public Task<ProfileComparison> CompareProfileAsync(string path, ProfileStoreService profiles) =>
        LockedAsync(() => Task.Run(() =>
        {
            var file = ReadProfileFile(path);
            var engine = _engine ??= createEngine();
            var catalog = engine.Tweaks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var applied = catalog.Where(engine.HasSnapshot).ToList();
            var errors = new List<string>();

            TweakState StateOf(string id)
            {
                try { return engine.GetState(id); }
                catch (Exception ex) // one unreadable tweak must not end the whole comparison
                {
                    errors.Add($"{id}: {ex.Message}");
                    return TweakState.Locked;
                }
            }

            IReadOnlyList<GameProfile>? local = null;
            if (privileges.CanWritePerUser)
            {
                var loaded = profiles.Load();
                errors.AddRange(loaded.Errors.Select(ProfileDiff.Clean));
                local = loaded.Profiles;
            }

            var result = ProfileDiff.Compare(file, catalog, applied, StateOf, local);
            return new ProfileComparison(result, TweakNames(engine), errors);
        }));

    /// <summary>Two files; nothing about this PC is read apart from tweak names.</summary>
    public Task<ProfileComparison> CompareProfileFilesAsync(string first, string second) =>
        LockedAsync(() => Task.Run(() =>
        {
            var rows = ProfileDiff.CompareFiles(ReadProfileFile(first), ReadProfileFile(second));
            var result = new ProfileDiffResult("",
                rows.Count(r => r.Outcome == ComparisonOutcome.Changed), 0) { Rows = rows };
            return new ProfileComparison(result, TweakNames(_engine ??= createEngine()), []);
        }));

    private IReadOnlyDictionary<string, string> TweakNames(TweakEngineService engine) => engine.Tweaks
        .GroupBy(t => t.Id, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => text[g.First().NameKey], StringComparer.Ordinal);

    private static TrueFrameDocument ReadProfileFile(string path)
    {
        if (new FileInfo(path).Length > TrueFrameFile.MaxBytes)
            throw new InvalidDataException("The file is too large.");
        return TrueFrameFile.Read(File.ReadAllText(path));
    }
}
