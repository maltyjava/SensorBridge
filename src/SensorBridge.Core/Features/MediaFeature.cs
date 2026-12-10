using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Audio;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class MediaFeature(FeatureContext context, AudioService audio) : FeatureBase<MediaSettings>(context)
{
    private bool _loggedUnavailable;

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
        var media = s.Detection != MediaDetection.AudioLevel || s.PublishNowPlaying ? await CurrentMediaAsync(ct) : null;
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

    private async Task<MediaInfo?> CurrentMediaAsync(CancellationToken ct)
    {
        try
        {
            return await Platform.NowPlaying.CurrentAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_loggedUnavailable) Log.LogWarning("Now-playing information is unavailable: {Message}", ex.Message);
            _loggedUnavailable = true;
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
