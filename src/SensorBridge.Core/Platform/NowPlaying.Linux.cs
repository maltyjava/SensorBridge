namespace SensorBridge.Core.Platform;

/// <summary>What's playing, from the player that MPRIS says is playing (or paused).</summary>
public static class NowPlaying
{
    public static Task<MediaInfo?> CurrentAsync(CancellationToken ct) => Mpris.CurrentAsync(ct);
}
