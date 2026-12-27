namespace SensorBridge.Core.Platform;

public enum LaptopFanControlMode { Max = 0, Manual = 1, Auto = 2 }

public sealed record LaptopFanState(LaptopFanControlMode Mode, int Percent, IReadOnlyList<int> Rpm);

/// <summary>Built-in hwmon PWM fan control is Linux-only; on Windows firmware tools manage internal fans.</summary>
public static class LaptopFan
{
    public static string? FindDirectory() => null;
    public static bool IsSupported() => false;
    public static bool CanWrite() => true;
    public static LaptopFanState? Read(string dir) => null;
    public static void SetAuto(string dir) { }
    public static void SetMax(string dir) { }
    public static void SetManualPercent(string dir, int percent) { }
}
