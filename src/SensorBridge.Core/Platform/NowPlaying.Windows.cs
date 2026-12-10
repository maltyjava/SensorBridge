using Windows.Media.Control;

namespace SensorBridge.Core.Platform;

/// <summary>What's playing, from the media session Windows shows in its volume flyout (SMTC).</summary>
public static class NowPlaying
{
    private static GlobalSystemMediaTransportControlsSessionManager? _sessions;

    /// <summary>Throws if Windows won't give out media sessions (some builds refuse them to elevated processes).</summary>
    public static async Task<MediaInfo?> CurrentAsync(CancellationToken ct)
    {
        _sessions ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var session = _sessions.GetCurrentSession();
        if (session is null) return null;
        var props = await session.TryGetMediaPropertiesAsync();
        var status = session.GetPlaybackInfo().PlaybackStatus.ToString().ToLowerInvariant();
        return new MediaInfo(props?.Title, props?.Artist, props?.AlbumTitle, session.SourceAppUserModelId, status);
    }
}
