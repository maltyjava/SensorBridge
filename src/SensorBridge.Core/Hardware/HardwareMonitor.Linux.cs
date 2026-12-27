using Microsoft.Extensions.Logging;

namespace SensorBridge.Core.Hardware;

/// <summary>Linux: the kernel's sensors (hwmon, RAPL, DRM) and NVML, read directly.</summary>
public sealed partial class HardwareMonitor
{
    private static string StatusNote => "";

    public bool IsNvidiaAsleep => CoreSource.IsNvidiaAsleep();

    private ISensorSource OpenCore()
    {
        var source = new CoreSource(_settings.Current.Hardware);
        _log.LogInformation("Hardware monitor opened: {Devices}", source.Describe());
        return source;
    }

    private ISensorSource OpenDrives() => new DriveSource(_settings.Current.Hardware, Disks);

    private static void OnStopped() { }
}
