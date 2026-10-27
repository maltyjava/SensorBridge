using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Audio;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;
using Windows.Media.Control;

namespace SensorBridge.Core.Features;

public sealed partial class MediaFeature(FeatureContext context, AudioService audio) : FeatureBase<MediaSettings>(context)
{
    private GlobalSystemMediaTransportControlsSessionManager? _sessions;
    private bool _sessionsUnavailable;

    public override string Id => "media";
    public override string DisplayName => "Media";
    public override string Description => "Whether anything is playing, plus the current title, artist and app.";
    public override string Icon => "Play24";

    [ObservableProperty] public partial bool IsPlaying { get; private set; }
    [ObservableProperty] public partial string NowPlaying { get; private set; } = "";

    protected override MediaSettings SelectSettings(AppSettings s) => s.Media;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), PollAsync, "Media poll");
        return Task.CompletedTask;
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var s = Settings;
        var audioPlaying = s.Detection != MediaDetection.MediaSession && await audio.MaxSessionPeakAsync() > s.PeakThreshold;
        var media = s.Detection != MediaDetection.AudioLevel || s.PublishNowPlaying ? await CurrentMediaAsync() : null;
        var sessionPlaying = media?.Status == "playing";

        IsPlaying = s.Detection switch
        {
            MediaDetection.AudioLevel => audioPlaying,
            MediaDetection.MediaSession => sessionPlaying,
            _ => audioPlaying || sessionPlaying,
        };
        NowPlaying = media is null ? "" : string.Join(" — ", new[] { media.Title, media.Artist }.Where(x => !string.IsNullOrWhiteSpace(x)));

        Publish("sensors/media_playing", IsPlaying ? "Playing" : "Not Playing");
        if (s.PublishNowPlaying)
            Bridge.PublishJson("sensors/media_attributes", new Dictionary<string, string?>
            {
                ["title"] = media?.Title,
                ["artist"] = media?.Artist,
                ["album"] = media?.Album,
                ["app"] = media?.App,
                ["status"] = media?.Status ?? "none",
            });
    }

    private sealed record MediaInfo(string? Title, string? Artist, string? Album, string? App, string Status);

    private async Task<MediaInfo?> CurrentMediaAsync()
    {
        if (_sessionsUnavailable) return null;
        try
        {
            _sessions ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = _sessions.GetCurrentSession();
            if (session is null) return null;
            var props = await session.TryGetMediaPropertiesAsync();
            var status = session.GetPlaybackInfo().PlaybackStatus.ToString().ToLowerInvariant();
            return new MediaInfo(props?.Title, props?.Artist, props?.AlbumTitle, session.SourceAppUserModelId, status);
        }
        catch (Exception ex)
        {
            // Some Windows builds refuse media sessions to elevated processes; keep working without them.
            _sessionsUnavailable = true;
            Log.LogWarning("Now-playing information is unavailable: {Message}", ex.Message);
            return null;
        }
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("media_playing", "Media Playing", "sensors/media_playing")
        {
            Icon = "mdi:play-circle",
            StateClass = null,
            JsonAttributesTopic = Settings.PublishNowPlaying ? "sensors/media_attributes" : null,
        };
    }
}
