using System.Diagnostics;
using System.IO;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>
/// Applies a display profile with a snapshot and a 15s Confirm-Keep. The snapshot holds the layout from
/// before TrueFrame's first apply; an unconfirmed change goes back to the layout just before it.
/// </summary>
public sealed class DisplayLayoutSwitcher : IDisposable
{
    public const string TweakId = "display:layout";
    private readonly RegistryBackupService _backup;
    private readonly PrivilegeService _privileges;
    private readonly AntiCheatGuardService _guard;
    private readonly ConfirmKeep _confirm = new();
    private readonly object _gate = new();
    private DisplayProfile? _applying;

    public DisplayLayoutSwitcher(RegistryBackupService backup, PrivilegeService privileges, AntiCheatGuardService guard)
    {
        _backup = backup;
        _privileges = privileges;
        _guard = guard;
        _confirm.Reverted += OnReverted;
    }

    /// <summary>Raised after a timed revert, or with the reason it failed. Fires on a timer thread.</summary>
    public event Action<string>? Reverted;

    public bool Pending => _confirm.Pending;
    public bool CanRevertToOriginal => _backup.GetEntries().Any(e => e.Type == OperationType.DisplayLayout);
    private string PendingFile => Path.Combine(_backup.UserStoreDirectory, "display-pending.json");

    /// <summary>Returns notes to show next to the Keep button (e.g. scaling to set by hand).</summary>
    public IReadOnlyList<string> Apply(DisplayProfile profile)
    {
        lock (_gate)
        {
            var gate = _privileges.Check(writesMachine: false, writesPerUser: true);
            if (!gate.Allowed) throw new UnauthorizedAccessException(gate.Reason);
            if (_confirm.Pending) throw new InvalidOperationException("Keep or revert the pending change first.");
            var missing = DisplayProfileService.Missing(profile, DisplayProfileService.ConnectedDevicePaths());
            if (missing.Count > 0)
                throw new InvalidOperationException("Not connected: " + string.Join(", ", missing));

            var previous = DisplayProfileService.Capture("previous");
            bool hadSnapshot = CanRevertToOriginal;
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, PendingFile);
            File.WriteAllText(PendingFile, new DisplayLayoutRequest(previous, Persist: true).Serialize());

            _applying = profile;
            _confirm.Run(
                apply: () =>
                {
                    // Once the original is recorded, a failed later apply must not consume that snapshot.
                    if (hadSnapshot) DisplayApplier.Apply(profile, persist: false);
                    else _backup.Apply(Definition(profile), _guard.SafeMode);
                },
                revert: () =>
                {
                    if (hadSnapshot && CanRevertToOriginal) DisplayApplier.Apply(previous, persist: true);
                    else ThrowIfAny(_backup.Revert(TweakId));
                    File.Delete(PendingFile);
                });
            return ScalingNotes(profile, DisplayProfileService.Capture("now"));
        }
    }

    /// <summary>
    /// False when the 15s already ran out. A kept layout joins the Ctrl+Z history; warning says why it
    /// could not, without failing the change.
    /// </summary>
    public bool Keep(out string warning)
    {
        warning = "";
        lock (_gate)
        {
            if (_applying is not { } profile || !_confirm.Keep()) return false;
            DisplayApplier.Apply(profile, persist: true);
            File.Delete(PendingFile);
            try
            {
                var journal = new UndoJournalService(
                    _backup.SystemStoreDirectory, _backup.UserStoreDirectory, _privileges);
                journal.ClearRedo(); // a new change ends the redo chain
                journal.Record(Guid.NewGuid(), DateTimeOffset.Now, [], [TweakId]);
            }
            catch (Exception ex) { warning = "Undo history was not saved: " + ex.Message; }
            return true;
        }
    }

    public bool RevertNow()
    {
        lock (_gate) return _confirm.RevertNow();
    }

    /// <summary>Back to the layout from before the first apply. Returns what failed.</summary>
    public IReadOnlyList<string> RevertToOriginal()
    {
        lock (_gate)
        {
            _confirm.Keep(); // cancels the timer; the original replaces the pending change anyway
            var errors = _backup.Revert(TweakId);
            if (errors.Count == 0) File.Delete(PendingFile);
            return errors;
        }
    }

    /// <summary>Undoes a change that was never confirmed because the app stopped. Returns what to log.</summary>
    public IReadOnlyList<string> RecoverPending()
    {
        lock (_gate)
        {
            if (!File.Exists(PendingFile) || !_privileges.CanWritePerUser) return [];
            SnapshotPolicy.RejectLinks(_backup.UserStoreDirectory, PendingFile);
            // Without a snapshot the layout was already restored (e.g. --restore-all), so nothing to undo.
            bool restore = CanRevertToOriginal;
            if (restore)
                DisplayApplier.Apply(DisplayLayoutRequest.Parse(File.ReadAllText(PendingFile)).Profile, persist: true);
            _confirm.Keep();
            File.Delete(PendingFile);
            return restore ? ["An unconfirmed display layout was reverted."] : [];
        }
    }

    /// <summary>The fallback where scaling cannot be set from here.</summary>
    public static void OpenWindowsDisplaySettings()
    {
        using var process = Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
    }

    private static IReadOnlyList<string> ScalingNotes(DisplayProfile wanted, DisplayProfile now)
    {
        var notes = new List<string>();
        foreach (var output in wanted.Outputs)
        {
            var have = now.Outputs.FirstOrDefault(o =>
                o.DevicePath.Equals(output.DevicePath, StringComparison.OrdinalIgnoreCase));
            if (!DisplayDpi.Supported)
                return ["Scaling is not changed on this Windows build. Check it in Windows display settings."];
            if (output.DpiPercent is { } percent && have?.DpiPercent != percent)
                notes.Add($"{output.Name}: set scaling to {percent}% in Windows display settings.");
        }
        return notes;
    }

    private static TweakDefinition Definition(DisplayProfile profile) => new()
    {
        Id = TweakId, NameKey = TweakId, Category = "Display", Risk = RiskLevel.Safe,
        Domain = TweakDomain.Display, AntiCheatSafe = true, RequiresAdmin = false,
        Operations =
        [
            new TweakOperation
            {
                Type = OperationType.DisplayLayout, Path = "display", Name = "layout",
                Value = System.Text.Json.JsonSerializer.SerializeToElement(
                    new DisplayLayoutRequest(profile, Persist: false).Serialize()),
            },
        ],
    };

    private static void ThrowIfAny(IReadOnlyList<string> errors)
    {
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(" ", errors));
    }

    private void OnReverted(string message) => Reverted?.Invoke(message);

    public void Dispose()
    {
        _confirm.Dispose(); // reverts an unconfirmed change
        _confirm.Reverted -= OnReverted;
    }
}
