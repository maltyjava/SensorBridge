namespace SensorBridge.Core.Cooling;

/// <summary>
/// When standby began, kept until the cooler loop gets to it. Windows can freeze SensorBridge right after the screen goes
/// off, so the loop may only see it after waking. If the PC sleeps again before that, the first time is the one that counts.
/// </summary>
public sealed class StandbyStart
{
    private long _ticks;

    public void Note(DateTime at) => Interlocked.CompareExchange(ref _ticks, at.Ticks, 0);

    public DateTime? Take() => Interlocked.Exchange(ref _ticks, 0) is var ticks and not 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;
}
