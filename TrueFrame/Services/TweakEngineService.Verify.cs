using System.IO;
using TrueFrame.Models;

namespace TrueFrame.Services;

public enum VerifyStatus { Active, Changed, NotChecked, Unavailable, Locked, Failed }

/// <summary>Details name the settings that differ or could not be read.</summary>
public sealed record VerifyResult(string Id, VerifyStatus Status, IReadOnlyList<string> Details);

/// <summary>MachineStoreSkipped means machine-wide changes may exist that this account cannot list.</summary>
public sealed record VerifyReport(IReadOnlyList<VerifyResult> Results, bool MachineStoreSkipped);

public sealed partial class TweakEngineService
{
    /// <summary>
    /// Compares every tweak that has a saved pre-change state with what Windows holds now. Changes nothing.
    /// </summary>
    public Task<VerifyReport> VerifyAsync(CancellationToken token = default) => Task.Run(() => Verify(token), token);

    private VerifyReport Verify(CancellationToken token)
    {
        var owners = _backup.GetEntries().SelectMany(e => e.Owners).Distinct().Order().ToList();
        var results = new List<VerifyResult>();
        foreach (var id in owners)
        {
            token.ThrowIfCancellationRequested();
            results.Add(Tweaks.FirstOrDefault(t => t.Id == id) is { } tweak
                ? VerifyOne(tweak, token)
                : new(id, VerifyStatus.NotChecked, new[] { "Saved by a tool outside the tweak list." }));
        }
        bool skipped = !_privileges.IsElevated && Directory.Exists(_backup.SystemStoreDirectory);
        return new(results, skipped);
    }

    private VerifyResult VerifyOne(TweakDefinition tweak, CancellationToken token)
    {
        var gate = Gate(tweak);
        if (!gate.Allowed) return new(tweak.Id, VerifyStatus.Locked, new[] { gate.Reason ?? "" });
        List<TweakOperation> operations;
        try { operations = Expand(tweak); }
        catch (Exception ex) { return new(tweak.Id, VerifyStatus.Failed, new[] { ex.Message }); }
        if (operations.Count == 0) return new(tweak.Id, VerifyStatus.Unavailable, Array.Empty<string>());

        var changed = new List<string>();
        var unread = new List<string>();
        foreach (var op in operations)
        {
            token.ThrowIfCancellationRequested();
            var label = $"{op.Path} {op.Name}".Trim();
            try
            {
                if (!_backup.Matches(op)) changed.Add(label);
            }
            catch (Exception ex) // registry, COM, native and tool errors must not end the whole check
            {
                unread.Add($"{label}: {ex.Message}");
            }
        }
        // A confirmed difference matters more than a value that could not be read.
        var status = changed.Count > 0 ? VerifyStatus.Changed
            : unread.Count > 0 ? VerifyStatus.Failed : VerifyStatus.Active;
        return new(tweak.Id, status, changed.Concat(unread).ToList());
    }
}
