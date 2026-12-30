using System.Text.Json;
using Microsoft.Win32;
using TrueFrame.Models;

namespace TrueFrame.Services;

/// <summary>UndoError is set when the flag was written but could not be added to the undo history.</summary>
public sealed record FsoResult(bool Changed, string? UndoError = null);

/// <summary>
/// Turns off fullscreen optimizations for one program, as the Compatibility tab does. Per-user, so it needs no
/// Administrator rights. The previous value is saved by RegistryBackupService before the write. Revert puts that
/// value back, which also drops compatibility flags added for this program afterwards.
/// </summary>
public sealed class FsoService(RegistryBackupService backup, AntiCheatGuardService guard, UndoJournalService journal)
{
    private const string LayersKey = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    public const string OwnerPrefix = "fso:";

    public static string TweakId(string programPath) => OwnerPrefix + programPath.ToLowerInvariant();

    public static bool Owns(string id) => id.StartsWith(OwnerPrefix, StringComparison.Ordinal);

    public bool IsDisabled(string programPath) => FsoFlags.HasDisable(Read(programPath));

    /// <summary>False when the flag was already set, in which case nothing is written or claimed.</summary>
    public FsoResult DisableFor(string programPath)
    {
        var current = Read(programPath);
        if (FsoFlags.HasDisable(current)) return new FsoResult(false);
        backup.Apply(new TweakDefinition
        {
            Id = TweakId(programPath),
            NameKey = "ui.fso.name",
            ImprovesText = "ui.fso.improves",
            TradeOffText = "ui.fso.tradeoff",
            Category = "Display",
            Domain = TweakDomain.Display,
            Evidence = EvidenceTier.Anecdotal,
            RequiresAdmin = false,
            Risk = RiskLevel.Safe,
            // The same per-user switch Windows offers in file Properties; no process or driver is touched (verify).
            AntiCheatSafe = true,
            Operations = [Operation(programPath, FsoFlags.WithDisable(current))]
        }, guard.SafeMode);
        try
        {
            journal.ClearRedo(); // a new change ends the redo chain
            journal.Record(Guid.NewGuid(), DateTimeOffset.Now, [], [TweakId(programPath)]);
            return new FsoResult(true);
        }
        catch (Exception ex)
        {
            return new FsoResult(true, ex.Message);
        }
    }

    /// <summary>Returns what could not be restored.</summary>
    public IReadOnlyList<string> Revert(string programPath) => backup.Revert(TweakId(programPath));

    private string? Read(string programPath)
    {
        if (!FsoFlags.IsLocalProgram(programPath))
            throw new ArgumentException("Choose a .exe on a local drive.", nameof(programPath));
        var entry = backup.ReadCurrent(Operation(programPath, ""));
        if (!entry.ExistedBefore) return null;
        if (entry.ValueKind != RegistryValueKind.String || entry.Value is not { } value)
            throw new InvalidOperationException("The existing compatibility value is not text, so it is left alone.");
        return value.GetString();
    }

    private static TweakOperation Operation(string programPath, string layers) => new()
    {
        Type = OperationType.Registry,
        Path = LayersKey,
        Name = programPath,
        ValueKind = RegistryValueKind.String,
        Value = JsonSerializer.SerializeToElement(layers)
    };
}
