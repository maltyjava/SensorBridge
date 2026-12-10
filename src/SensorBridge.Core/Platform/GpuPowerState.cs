namespace SensorBridge.Core.Platform;

/// <summary>What the firmware reports for the GPU: custom TGP and Dynamic Boost on or off.</summary>
public sealed record GpuPowerState(bool CustomTgp, bool DynamicBoost, int DState, int SlowdownTemp)
{
    /// <summary>The OmenMon level these match, or null for a mix no level uses (Dynamic Boost without custom TGP).</summary>
    public string? Level => (CustomTgp, DynamicBoost) switch
    {
        (false, false) => OmenMon.BasePower,
        (true, false) => OmenMon.ExtraPower,
        (true, true) => OmenMon.ExtraPowerWithBoost,
        _ => null,
    };
}
