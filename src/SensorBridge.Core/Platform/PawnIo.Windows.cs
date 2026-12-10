using Microsoft.Win32;

namespace SensorBridge.Core.Platform;

/// <summary>
/// The PawnIO kernel driver, which LibreHardwareMonitor needs to read CPU temperature, CPU power and some
/// motherboard sensors. It is installed separately (by its own signed setup), and LibreHardwareMonitor only
/// picks it up when the process starts, so installing it while SensorBridge runs needs a restart.
/// </summary>
public static class PawnIo
{
    /// <summary>Older versions use a different interface that LibreHardwareMonitor no longer supports.</summary>
    public static readonly Version MinimumVersion = new(2, 0, 0, 0);

    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO";
    private const string ServiceKey = @"SYSTEM\CurrentControlSet\Services\PawnIO";

    /// <summary>Whether a usable PawnIO was installed when this process started.</summary>
    public static bool UsableAtStartup { get; } = IsUsable;

    /// <summary>The installed version, or null when PawnIO isn't installed.</summary>
    public static Version? InstalledVersion
    {
        get
        {
            try
            {
                using var service = Registry.LocalMachine.OpenSubKey(ServiceKey);
                if (service is null) return null;
                using var uninstall = Registry.LocalMachine.OpenSubKey(UninstallKey);
                // The driver is there even if its uninstall entry isn't; treat the version as unknown but usable.
                return Version.TryParse(uninstall?.GetValue("DisplayVersion") as string, out var v) ? v : MinimumVersion;
            }
            catch
            {
                return null;
            }
        }
    }

    public static bool IsUsable => InstalledVersion is { } v && v >= MinimumVersion;

    public static PawnIoStatus Status => InstalledVersion switch
    {
        null => PawnIoStatus.Missing,
        { } v when v < MinimumVersion => PawnIoStatus.Outdated,
        _ when !UsableAtStartup => PawnIoStatus.NeedsRestart,
        _ => PawnIoStatus.Ready,
    };
}

public enum PawnIoStatus
{
    Ready,
    Missing,
    Outdated,

    /// <summary>Installed after SensorBridge started; CPU sensors work after a restart.</summary>
    NeedsRestart,
}
