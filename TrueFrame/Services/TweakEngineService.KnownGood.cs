namespace TrueFrame.Services;

public sealed partial class TweakEngineService
{
    /// <summary>Every setting the list can write. A tweak whose settings cannot be listed here is left out.</summary>
    public IReadOnlyList<KnownGoodTarget> KnownGoodTargets()
    {
        var targets = new List<KnownGoodTarget>();
        foreach (var tweak in Tweaks)
        {
            try { targets.AddRange(Expand(tweak).Select(op => new KnownGoodTarget(tweak.Id, op))); }
            catch (Exception) { } // adapter and tool lookups can fail; the other tweaks still count
        }
        return targets;
    }
}
