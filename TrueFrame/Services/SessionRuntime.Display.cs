namespace TrueFrame.Services;

public sealed partial class SessionRuntime
{
    private DisplayLayoutSwitcher? _displayLayouts;

    public DisplayLayoutSwitcher DisplayLayouts => _displayLayouts ??= new(Backup, Privileges, new AntiCheatGuardService());

    public void RecoverDisplayLayout() => TryRun("Display layout recovery", () =>
    {
        foreach (var message in DisplayLayouts.RecoverPending()) Log(message);
    });
}
