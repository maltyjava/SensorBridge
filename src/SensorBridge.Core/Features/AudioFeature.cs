using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Audio;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class AudioFeature(FeatureContext context, AudioService audio, AwayLock away) : FeatureBase<AudioSettings>(context)
{
    private int _refreshQueued;
    private DateTime _lastAwaySwitchAt;

    public override string Id => "audio";
    public override string DisplayName => "Audio";
    public override string Description => "Default playback device, volume and mute.";
    public override string Icon => "Speaker224";

    public AudioService Service => audio;

    [ObservableProperty] public partial string CurrentSink { get; private set; } = "unknown";
    [ObservableProperty] public partial int Volume { get; private set; }
    [ObservableProperty] public partial bool Muted { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> SinkNames { get; private set; } = [];

    protected override AudioSettings SelectSettings(AppSettings s) => s.Audio;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        SinkNames = Settings.Sinks.Select(s => s.Name).ToList();
        audio.Changed += OnWindowsChanged;
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => CheckAsync()), "Audio refresh");
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        audio.Changed -= OnWindowsChanged;
        return Task.CompletedTask;
    }

    /// <summary>Windows notifications can arrive in bursts; coalesce them into one refresh.</summary>
    private void OnWindowsChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(250);
            Interlocked.Exchange(ref _refreshQueued, 0);
            try { await RunSilentlyAsync(() => CheckAsync(immediate: true)); }
            catch (Exception ex) { Log.LogDebug(ex, "Audio refresh after notification failed"); }
        });
    }

    private async Task CheckAsync(bool immediate = false)
    {
        await KeepAwaySinkAsync();
        await RefreshAsync(immediate);
    }

    /// <summary>
    /// Away mode locks the audio output, but Windows can still change the default by itself (e.g. to a
    /// monitor's speakers when it is switched on). Switch back to the away output when it does.
    /// </summary>
    private async Task KeepAwaySinkAsync()
    {
        if (!away.IsActive || away.Sink is not { } name) return;
        var sink = Settings.Sinks.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (sink is null || string.IsNullOrWhiteSpace(sink.Match)) return;
        if (DateTime.UtcNow - _lastAwaySwitchAt < TimeSpan.FromSeconds(10)) return;

        var current = await audio.GetDefaultAsync();
        if (current is not null && current.Name.Contains(sink.Match, StringComparison.OrdinalIgnoreCase)) return;
        _lastAwaySwitchAt = DateTime.UtcNow;
        Log.LogInformation("Away mode: audio output changed to {Device}; switching back to {Sink}", current?.Name ?? "none", sink.Name);
        await SwitchToAsync(sink);
    }

    public async Task RefreshAsync(bool immediate = false)
    {
        var device = await audio.GetDefaultAsync();
        var (volume, muted) = await audio.GetVolumeAsync();
        CurrentSink = device is null ? "unknown" : NameFor(device.Name);
        Volume = volume;
        Muted = muted;
        Publish("control/audio_sink/state", CurrentSink, immediate);
        Publish("control/audio_device/state", CurrentSink, immediate);
        Bridge.PublishState("control/volume/state", volume, immediate);
        Publish("control/mute/state", muted, immediate);
    }

    private string NameFor(string deviceName) =>
        Settings.Sinks.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Match) && deviceName.Contains(s.Match, StringComparison.OrdinalIgnoreCase))?.Name
        ?? (string.IsNullOrWhiteSpace(deviceName) ? "unknown" : deviceName);

    public Task SelectAsync(string sinkName, bool ignoreAwayLock = false) => RunCommandAsync($"Audio output → {sinkName}", async () =>
    {
        if (!ignoreAwayLock && away.Blocks("audio output change", Log)) return;
        var sink = Settings.Sinks.FirstOrDefault(s => s.Name.Equals(sinkName, StringComparison.OrdinalIgnoreCase));
        if (sink is null)
        {
            Log.LogWarning("Unknown audio output {Sink}", sinkName);
            return;
        }
        await SwitchToAsync(sink);
    });

    private async Task SwitchToAsync(AudioSinkEntry sink)
    {
        var devices = await audio.GetDevicesAsync();
        var matches = devices.Where(d => d.Name.Contains(sink.Match, StringComparison.OrdinalIgnoreCase)).ToList();
        var target = matches.FirstOrDefault(d => d.IsActive) ?? matches.FirstOrDefault();
        if (target is null)
        {
            Log.LogWarning("No playback device matches '{Match}' for {Sink}", sink.Match, sink.Name);
            return;
        }
        await audio.SetDefaultAsync(target.Id);
        Log.LogInformation("Audio output → {Sink} ({Device})", sink.Name, target.Name);
        await RefreshAsync(immediate: true);
    }

    public Task SetVolumeAsync(int percent) => RunCommandAsync($"Volume → {percent}%", async () =>
    {
        if (away.Blocks("volume change", Log)) return;
        await audio.SetVolumeAsync(percent);
        await RefreshAsync(immediate: true);
    });

    public Task SetMuteAsync(bool muted, bool ignoreAwayLock = false) => RunCommandAsync(muted ? "Mute" : "Unmute", async () =>
    {
        if (!ignoreAwayLock && away.Blocks("mute change", Log)) return;
        await audio.SetMuteAsync(muted);
        await RefreshAsync(immediate: true);
    });

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("audio_device", "Audio Device", "control/audio_device/state") { Icon = "mdi:speaker", StateClass = null };
        yield return new SelectEntity("audio_sink", "Audio Output", Settings.Sinks.Select(s => s.Name).ToList(),
            "control/audio_sink/set", "control/audio_sink/state", name => SelectAsync(name)) { Icon = "mdi:speaker" };
        yield return new NumberEntity("volume", "Volume", "control/volume/set", "control/volume/state", v => SetVolumeAsync((int)Math.Round(v)))
            { Min = 0, Max = 100, Step = 1, Unit = "%", Icon = "mdi:volume-high" };
        yield return new SwitchEntity("mute", "Mute", "control/mute/set", "control/mute/state", on => SetMuteAsync(on)) { Icon = "mdi:volume-mute" };
    }
}
