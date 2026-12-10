namespace SensorBridge.Core.Platform;

/// <summary>Setting the CPU's package power limits is a Linux feature; on Windows there are no domains to set.</summary>
public static class CpuPowerLimit
{
    public static IReadOnlyList<string> Domains() => [];
    public static CpuLimits? Read(string domain) => null;
    public static void Write(string domain, CpuLimits limits) => throw new PlatformNotSupportedException();
    public static bool CanWrite() => true;
}
