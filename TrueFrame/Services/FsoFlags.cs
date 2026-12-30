namespace TrueFrame.Services;

/// <summary>Text rules for the per-program compatibility flags. Pure: reads and writes nothing.</summary>
public static class FsoFlags
{
    public const string Disable = "DISABLEDXMAXIMIZEDWINDOWEDMODE";

    /// <summary>A program on a local drive letter. Network paths and relative names are refused.</summary>
    public static bool IsLocalProgram(string? path) =>
        path is { Length: > 7 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static bool HasDisable(string? layers) => Tokens(layers).Contains(Disable, StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds the flag and keeps every flag already there, including the leading marker.</summary>
    public static string WithDisable(string? layers)
    {
        var tokens = Tokens(layers);
        if (tokens.Count == 0) tokens.Add("~");
        if (!tokens.Contains(Disable, StringComparer.OrdinalIgnoreCase)) tokens.Add(Disable);
        return string.Join(' ', tokens);
    }

    private static List<string> Tokens(string? layers) =>
        (layers ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
}
