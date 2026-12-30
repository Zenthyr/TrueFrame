using System.IO;
using System.Reflection;
using System.Text.Json;
using TrueFrame.Models;
using TrueFrame.Services;

namespace TrueFrame.ViewModels;

/// <summary>.trueframe export, and import with a preview. Import only adds: nothing is reverted or replaced.</summary>
public sealed partial class TweakListViewModel
{
    /// <summary>Called after an import saved game profiles, so the watcher can read them.</summary>
    public Action ProfilesImported { get; set; } = () => { };

    public Task ExportProfileAsync(string path, ProfileStoreService profiles) => RunBatchAsync(async () =>
    {
        var (count, games) = await LockedAsync(() => Task.Run(() =>
        {
            var engine = _engine ??= createEngine();
            var applied = engine.Tweaks.Where(t => engine.HasSnapshot(t.Id)).Select(t => t.Id).ToList();
            var saved = profiles.Load().Profiles;
            var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
            var content = TrueFrameFile.Write(applied, saved, version, Environment.UserName, Environment.MachineName);
            File.WriteAllText(path, content);
            return (applied.Count, TrueFrameFile.Read(content).GameProfiles.Count);
        }));
        BatchStatus = string.Format(text["ui.profile.exported"], count, games);
        if (!privileges.IsElevated) BatchStatus += " " + text["ui.profile.export.limited"];
    });

    public Task ImportProfileAsync(string path, ProfileStoreService profiles) => RunBatchAsync(async () =>
    {
        var (engine, document, apply, games, notes) = await LockedAsync(() => Task.Run(() =>
        {
            if (new FileInfo(path).Length > TrueFrameFile.MaxBytes)
                throw new InvalidDataException("The file is too large.");
            var file = TrueFrameFile.Read(File.ReadAllText(path));
            var current = _engine ??= createEngine();
            var skipped = new List<string>();
            var wanted = new List<TweakDefinition>();
            foreach (var id in file.Tweaks.Distinct())
            {
                if (current.Tweaks.FirstOrDefault(t => t.Id == id) is not { } tweak)
                    skipped.Add(text["ui.profile.unknown"] + " " + id);
                else if (!current.HasSnapshot(id)) wanted.Add(tweak);
            }
            int extra = current.Tweaks.Count(t => current.HasSnapshot(t.Id) && !file.Tweaks.Contains(t.Id));
            if (extra > 0) skipped.Add($"{text["ui.profile.kept"]} {extra}");
            var existing = profiles.Load().Profiles.Select(p => p.ProcessName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            skipped.AddRange(file.GameProfiles.Where(p => existing.Contains(p.ProcessName))
                .Select(p => text["ui.profile.existing"] + " " + p.ProcessName));
            var added = file.GameProfiles.Where(p => !existing.Contains(p.ProcessName)).ToList();
            return (current, file, wanted, added, skipped);
        }));
        if (apply.Count + games.Count == 0)
        {
            BatchStatus = string.Join(Environment.NewLine, notes.Prepend(text["ui.profile.nothing"]));
            return;
        }
        var items = apply.Select(t => new BatchItem(t.Id, text[t.NameKey], text[t.TradeOffText],
                Describe(t, "").Operations))
            .Concat(games.Select(p => new BatchItem(p.ProcessName, p.ProcessName, text["ui.profile.game"],
                JsonSerializer.Serialize(p, new JsonSerializerOptions { WriteIndented = true }))))
            .ToList();
        if (!ConfirmBatch(new(text["ui.profile.import"], items, string.Join(Environment.NewLine, notes),
                text["ui.profile.note"], $"{text["ui.profile.import"]} ({items.Count})", text["ui.batch.cancel"])))
        {
            BatchStatus = "";
            return;
        }
        BatchStatus = text["ui.bookmark.working"];
        var results = apply.Count == 0 ? Array.Empty<TweakResult>()
            : (await LockedAsync(() => engine.ApplyAsync(apply.Select(t => t.Id)))).Results;
        var problems = new List<string>();
        int stored = 0;
        foreach (var profile in games)
        {
            var saved = profiles.Save(profile); // validates names and rules
            if (saved.Success) stored++;
            else problems.Add($"{profile.ProcessName}: {saved.Message}");
        }
        if (stored > 0) ProfilesImported();
        ShowResults(engine, "ui.profile.done", results,
            problems.Prepend($"{text["ui.profile.games"]} {stored}/{games.Count}").ToList());
    });
}
