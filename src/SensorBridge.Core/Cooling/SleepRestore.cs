namespace SensorBridge.Core.Cooling;

public readonly record struct CoolerSnapshot(bool IsOn, string Preset, int ManualSpeed);

/// <summary>Decides what the cooler should return to after the PC wakes.</summary>
public static class SleepRestore
{
    /// <summary>An OFF this close before sleep is treated as part of going to sleep (e.g. a Home Assistant sleep script).</summary>
    public static readonly TimeSpan OffCountsAsSleepWithin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The state to restore after waking: the state when Windows went to sleep, unless the cooler was
    /// switched off shortly before sleeping, in which case the state from before that OFF.
    /// </summary>
    public static CoolerSnapshot StateBeforeSleep(CoolerSnapshot atSuspend, CoolerSnapshot? beforeLastOff, DateTime? lastOffAt, DateTime suspendAt)
    {
        if (!atSuspend.IsOn && beforeLastOff is { IsOn: true } before && lastOffAt is { } offAt
            && offAt <= suspendAt && suspendAt - offAt <= OffCountsAsSleepWithin)
            return before;
        return atSuspend;
    }

    /// <summary>Restoring must never undo a command that arrived after the PC woke.</summary>
    public static bool ShouldRestore(bool enabled, DateTime resumedAt, DateTime? lastCommandAt) =>
        enabled && !(lastCommandAt > resumedAt);
}
