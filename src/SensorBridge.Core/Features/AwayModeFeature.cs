using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>One switch that moves output to a chosen display and audio device and locks those controls.</summary>
public sealed partial class AwayModeFeature(FeatureContext context, DisplayFeature display, AudioFeature audio, AwayLock away)
    : FeatureBase<AwayModeSettings>(context)
{
    private string? _previousDisplay;
    private string? _previousSink;

    public override string Id => "awaymode";
    public override string DisplayName => "Away mode";
    public override string Description => "Switches to the away display and audio output (e.g. for remote streaming) and locks display and audio changes until turned off.";
    public override string Icon => "ShieldLock24";

    [ObservableProperty] public partial bool IsOn { get; private set; }

    protected override AwayModeSettings SelectSettings(AppSettings s) => s.AwayMode;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        Publish("control/away_mode/state", IsOn);
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        away.IsActive = false;
        away.Display = null;
        away.Sink = null;
        IsOn = false;
        return Task.CompletedTask;
    }

    public Task SetAsync(bool on) => RunCommandAsync($"Away mode → {(on ? "on" : "off")}", async () =>
    {
        var s = Settings;
        if (on && !IsOn)
        {
            _previousDisplay = display.ActiveDisplay;
            _previousSink = audio.CurrentSink;
            var sink = AwaySink(Context.Settings.Current);
            away.Display = s.Display;
            away.Sink = sink;
            away.IsActive = true;
            IsOn = true;
            Log.LogInformation("Away mode on: display {Display}, audio {Sink}", s.Display, sink);
            await display.ShowOnlyAsync(s.Display);
            await audio.SelectAsync(sink, ignoreAwayLock: true);
            if (s.MuteAudio) await audio.SetMuteAsync(true, ignoreAwayLock: true);
        }
        else if (!on && IsOn)
        {
            away.IsActive = false;
            away.Display = null;
            away.Sink = null;
            IsOn = false;
            Log.LogInformation("Away mode off");
            if (s.RestoreOnExit)
            {
                if (_previousDisplay is { } d && d != DisplayFeature.Multiple && d != "None") await display.SelectAsync(d);
                if (_previousSink is { } sink) await audio.SelectAsync(sink);
                if (s.MuteAudio) await audio.SetMuteAsync(false);
            }
        }
        Publish("control/away_mode/state", IsOn, immediate: true);
    });

    /// <summary>The away display's own audio output, or the away mode audio setting if the display has none.</summary>
    public static string AwaySink(AppSettings settings)
    {
        var entry = settings.Displays.Displays.FirstOrDefault(d => d.Name.Equals(settings.AwayMode.Display, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrWhiteSpace(entry?.AudioSink) ? settings.AwayMode.AudioSink : entry.AudioSink;
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SwitchEntity("away_mode", "Away Mode", "control/away_mode/set", "control/away_mode/state", SetAsync) { Icon = "mdi:shield-lock" };
    }
}
