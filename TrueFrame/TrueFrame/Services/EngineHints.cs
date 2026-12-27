namespace TrueFrame.Services;

public sealed record EngineHint(string Game, string Where, string Text, string TradeOff);

/// <summary>Read-only guidance for competitive engines. TrueFrame does not write these files (verify on each patch).</summary>
public static class EngineHints
{
    public static IReadOnlyList<EngineHint> All { get; } =
    [
        new("Counter-Strike 2", "Steam > Properties > Launch Options",
            "Add +exec autoexec to run your own game\\csgo\\cfg\\autoexec.cfg at startup.",
            "No FPS gain by itself. Old launch options from guides are often ignored."),
        new("Counter-Strike 2", "autoexec.cfg",
            "fps_max sets the frame cap; choose a value your PC holds steadily.",
            "A low cap adds latency; no cap can raise heat and frametime variance."),
        new("Apex Legends", @"%USERPROFILE%\Saved Games\Respawn\Apex\local\videoconfig.txt",
            "Change video settings in game. Copy this file first if you edit it by hand.",
            "The game or an update can overwrite edits; unsupported values may break rules or visuals.")
    ];
}
