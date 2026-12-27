namespace TrueFrame.Services;

/// <param name="DeltaKHz">Offset already applied to this point.</param>
public sealed record VfPoint(int Index, uint MilliVolts, uint MHz, int DeltaKHz);

/// <summary>Pure undervolt maths, separate from NVAPI.</summary>
public static class VfCurve
{
    public const int MaxRaiseKHz = 250_000;
    public const int MaxLowerKHz = 500_000;

    /// <summary>New delta for the anchor point and every point above it, which flattens the curve there.</summary>
    public static IReadOnlyList<(int Index, int DeltaKHz)> Plan(IReadOnlyList<VfPoint> curve, uint milliVolts, uint targetMHz)
    {
        var anchor = curve.OrderBy(p => p.Index).FirstOrDefault(p => p.MilliVolts >= milliVolts)
            ?? throw new ArgumentOutOfRangeException(nameof(milliVolts));
        long Delta(VfPoint p) => targetMHz * 1000L - (p.MHz * 1000L - p.DeltaKHz);
        long change = Delta(anchor);
        if (change > MaxRaiseKHz)
            throw new ArgumentOutOfRangeException(nameof(targetMHz), "More than +250 MHz at that voltage.");
        if (change < -MaxLowerKHz)
            throw new ArgumentOutOfRangeException(nameof(targetMHz), "More than 500 MHz below stock at that voltage.");
        return curve.Where(p => p.Index >= anchor.Index).Select(p => (p.Index, (int)Delta(p))).ToList();
    }
}
