namespace SensorBridge.Core.Displays;

public sealed class DisplayException(string message) : Exception(message);

/// <summary>A monitor. Key is its connector on Linux (e.g. "DP-3"), its adapter and target on Windows.</summary>
public sealed record MonitorInfo(
    string Key,
    string MonitorId,
    string FriendlyName,
    string DevicePath,
    bool IsActive,
    bool IsAvailable)
{
    public bool Matches(string fragment) =>
        !string.IsNullOrWhiteSpace(fragment) &&
        (MonitorId.Equals(fragment.Trim(), StringComparison.OrdinalIgnoreCase)
         || DevicePath.Contains(fragment.Trim(), StringComparison.OrdinalIgnoreCase));
}
