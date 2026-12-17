namespace SensorBridge.Core.Platform;

/// <summary>PL1 (sustained) and PL2 (short boost) in watts.</summary>
public readonly record struct CpuLimits(int Pl1, int Pl2)
{
    public override string ToString() => $"PL1 {Pl1} W, PL2 {Pl2} W";
}

/// <summary>
/// One domain's limits: what SensorBridge set, and what is there without it. Each limit is followed on its own, because
/// other software (Omen Gaming Hub) may change only one of them.
/// </summary>
internal sealed class CpuLimitTracker
{
    private CpuLimits? _written;

    /// <summary>The limits to go back to: the last ones that weren't SensorBridge's.</summary>
    public CpuLimits Original { get; private set; }

    /// <summary>Notes the limits in force. Returns true if something else changed them since <see cref="Wrote"/>.</summary>
    public bool Observe(CpuLimits now)
    {
        if (_written is not { } w)
        {
            Original = now;
            return false;
        }
        Original = new CpuLimits(now.Pl1 == w.Pl1 ? Original.Pl1 : now.Pl1, now.Pl2 == w.Pl2 ? Original.Pl2 : now.Pl2);
        return now != w;
    }

    /// <summary>
    /// The limits to set. With <paramref name="pl1IsManaged"/> PL1 is left to the software that keeps setting it, and PL2
    /// alone holds the CPU at the sustained limit, which works even when it is lower than PL1.
    /// </summary>
    public CpuLimits Target(CpuLimits wanted, bool pl1IsManaged) => pl1IsManaged ? new CpuLimits(Original.Pl1, wanted.Pl1) : wanted;

    public void Wrote(CpuLimits kept) => _written = kept;

    /// <summary>The limits to put back, leaving alone what something else has changed since.</summary>
    public CpuLimits Restored(CpuLimits now)
    {
        Observe(now);
        return Original;
    }
}
