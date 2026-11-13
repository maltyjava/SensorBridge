using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Displays;

/// <summary>Decides when a display that should be the only one on (away mode) needs switching back to.</summary>
public static class DisplayLock
{
    /// <summary>
    /// True when another configured display is on, or the locked display is off, and the locked display
    /// is connected (switching to a disconnected display would fail and fall back to something else).
    /// </summary>
    public static bool NeedsSwitch(IReadOnlyList<DisplayEntry> displays, IReadOnlyList<MonitorInfo> monitors, DisplayEntry locked)
    {
        if (!monitors.Any(m => m.IsAvailable && m.Matches(locked.MonitorId))) return false;
        var lockedOn = monitors.Any(m => m.IsActive && m.Matches(locked.MonitorId));
        var othersOn = displays.Any(d => d != locked && monitors.Any(m => m.IsActive && m.Matches(d.MonitorId)));
        return !lockedOn || othersOn;
    }
}
