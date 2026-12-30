namespace TrueFrame.Services;

public enum DropKind { Unsupported, Program, Profile, CaptureCsv, DiskImage }

public enum DropRefusal { None, Empty, TooMany, Unsupported }

/// <summary>Path and Kind are set only when Refusal is None.</summary>
public sealed record DropDecision(DropRefusal Refusal, DropKind Kind = DropKind.Unsupported, string Path = "");

/// <summary>Decides what a dropped file is from its name alone. Opens nothing, runs nothing and changes nothing;
/// the screen that receives the file validates its content.</summary>
public static class DropRouter
{
    public static DropKind Classify(string? path) =>
        System.IO.Path.GetExtension(path ?? "").ToLowerInvariant() switch
        {
            ".exe" => DropKind.Program,
            ".trueframe" => DropKind.Profile,
            ".csv" => DropKind.CaptureCsv,
            ".iso" => DropKind.DiskImage,
            _ => DropKind.Unsupported
        };

    /// <summary>One file at a time, so a drop never starts several actions.</summary>
    public static DropDecision Route(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0) return new DropDecision(DropRefusal.Empty);
        if (paths.Count > 1) return new DropDecision(DropRefusal.TooMany);
        var kind = Classify(paths[0]);
        return kind == DropKind.Unsupported
            ? new DropDecision(DropRefusal.Unsupported)
            : new DropDecision(DropRefusal.None, kind, paths[0]);
    }
}
