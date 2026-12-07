namespace SensorBridge.Core.Platform;

/// <summary>
/// OmenMon's GPU power levels, the names the settings use (a settings file can be shared with Windows).
/// On Linux they are applied by <see cref="OmenGpu"/>.
/// </summary>
public static class OmenMon
{
    public const string BasePower = "Base Power";
    public const string ExtraPower = "Extra Power";
    public const string ExtraPowerWithBoost = "Extra Power with Boost";

    public static readonly IReadOnlyList<string> GpuPowerLevels = [BasePower, ExtraPower, ExtraPowerWithBoost];

    internal static bool IsLevel(string level) => GpuPowerLevels.Contains(level);
}
