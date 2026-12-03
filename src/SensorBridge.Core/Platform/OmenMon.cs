namespace SensorBridge.Core.Platform;

/// <summary>
/// OmenMon's GPU power levels. OmenMon is Windows-only and the kernel's hp-wmi driver has no equivalent, so on
/// Linux the levels are only kept in the settings (which can be shared with Windows) and never applied.
/// </summary>
public static class OmenMon
{
    public const string BasePower = "Base Power";
    public const string ExtraPower = "Extra Power";
    public const string ExtraPowerWithBoost = "Extra Power with Boost";

    public static readonly IReadOnlyList<string> GpuPowerLevels = [BasePower, ExtraPower, ExtraPowerWithBoost];

    internal static bool IsLevel(string level) => GpuPowerLevels.Contains(level);
}
