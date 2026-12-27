using Microsoft.Win32;

namespace SensorBridge.Core.Platform;

/// <summary>
/// HP OMEN/Victus GPU power on Windows, through OmenMon (which has its own driver access). The Linux version talks to
/// the firmware itself; this one has the same API so the power mode feature works the same on both.
/// </summary>
public static class OmenGpu
{
    /// <summary>The OmenMon.exe path from the settings, or "" to find it.</summary>
    public static string ConfiguredPath { get; set; } = "";

    /// <summary>Where OmenMon was last seen running, for when it isn't running yet.</summary>
    public static string RememberedPath { get; set; } = "";

    /// <summary>Raised with OmenMon's path when it is found somewhere new, so it can be remembered.</summary>
    public static event Action<string>? Found;

    /// <summary>An HP laptop (OmenMon is what sets its GPU power).</summary>
    public static bool IsSupported()
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return (bios?.GetValue("BaseBoardManufacturer") as string)?.Trim() is "HP" or "Hewlett-Packard";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether there is an OmenMon to set it with: the configured one, a running one, or the one last seen.</summary>
    public static bool IsAvailable => IsSupported() && OmenMonCli.FindExecutable(ConfiguredPath, RememberedPath) is not null;

    /// <summary>OmenMon handles its own access, so "Grant access" never has anything to do for GPU power.</summary>
    public static bool NeedsAccess => false;

    public static Task<(GpuPowerState? State, string? Error)> GetAsync() => RunAsync(null);

    public static Task<(GpuPowerState? State, string? Error)> SetAsync(string level) => RunAsync(level);

    /// <summary>Only HP OMEN Linux systems need WMI 0x29 PL1/PL2 actualization.</summary>
    public static Task<string?> ActualizeCpuPowerAsync() => Task.FromResult<string?>(null);

    private static async Task<(GpuPowerState? State, string? Error)> RunAsync(string? level)
    {
        var exe = OmenMonCli.FindExecutable(ConfiguredPath, RememberedPath);
        if (exe is null) return (null, "OmenMon wasn't found. Start it, or set its path in Settings.");
        if (exe != RememberedPath)
        {
            RememberedPath = exe;
            Found?.Invoke(exe);
        }
        try
        {
            if (level is not null) await OmenMonCli.SetGpuPowerAsync(exe, level, CancellationToken.None);
            var now = await OmenMonCli.ReadGpuPowerAsync(exe, CancellationToken.None);
            return (State(now), null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or System.ComponentModel.Win32Exception)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>OmenMon reports a level; null (Dynamic Boost without custom TGP) has no level.</summary>
    private static GpuPowerState State(string? level) =>
        new(level is OmenMon.ExtraPower or OmenMon.ExtraPowerWithBoost, level is null or OmenMon.ExtraPowerWithBoost, 1, 0);
}
