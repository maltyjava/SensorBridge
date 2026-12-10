namespace SensorBridge.Core.Platform;

/// <summary>PL1 (sustained) and PL2 (short boost) in watts.</summary>
public readonly record struct CpuLimits(int Pl1, int Pl2)
{
    public override string ToString() => $"PL1 {Pl1} W, PL2 {Pl2} W";
}
