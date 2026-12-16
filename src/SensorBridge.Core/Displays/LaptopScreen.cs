using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Displays;

/// <summary>Keeps the laptop's own screen off whenever another configured display is connected.</summary>
public static class LaptopScreen
{
    /// <summary>
    /// The displays to show instead of the laptop screen, or null when nothing needs to change
    /// (the laptop screen is off, or no other configured display is connected).
    /// If other displays are already on alongside the laptop screen, those are kept: all of them in Multiple mode,
    /// otherwise only the first in the settings.
    /// </summary>
    public static IReadOnlyList<DisplayEntry>? Replacement(IReadOnlyList<DisplayEntry> displays, IReadOnlyList<MonitorInfo> monitors, string laptop, string fallback, bool multiple)
    {
        var screen = displays.FirstOrDefault(d => Is(d, laptop));
        if (screen is null || !monitors.Any(m => m.IsActive && m.Matches(screen.MonitorId))) return null;

        var othersOn = displays.Where(d => d != screen && monitors.Any(m => m.IsActive && m.Matches(d.MonitorId))).ToList();
        if (othersOn.Count > 0) return multiple ? othersOn : [othersOn.FirstOrDefault(d => !Is(d, fallback)) ?? othersOn[0]];
        return Alternative(displays, monitors, laptop, fallback) is { } alternative ? [alternative] : null;
    }

    /// <summary>The display to use instead of the laptop screen: the fallback if it is connected, else any other connected display.</summary>
    public static DisplayEntry? Alternative(IReadOnlyList<DisplayEntry> displays, IReadOnlyList<MonitorInfo> monitors, string laptop, string fallback)
    {
        var connected = displays
            .Where(d => !Is(d, laptop) && monitors.Any(m => m.IsAvailable && m.Matches(d.MonitorId)))
            .ToList();
        return connected.FirstOrDefault(d => Is(d, fallback)) ?? connected.FirstOrDefault();
    }

    private static bool Is(DisplayEntry entry, string name) =>
        !string.IsNullOrWhiteSpace(name) && entry.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase);
}
