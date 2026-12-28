using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>Prevents the PC from sleeping automatically while turned on.</summary>
public sealed partial class KeepAwakeFeature(FeatureContext context) : FeatureBase<KeepAwakeSettings>(context)
{
    private readonly KeepAwakeLock _lock = new(context.Loggers.CreateLogger<KeepAwakeFeature>());

    public override string Id => "keepawake";
    public override string DisplayName => "Keep awake";
    public override string Description => "Prevents the PC from going to sleep automatically.";
    public override string Icon => "Lightbulb24";

    [ObservableProperty] public partial bool IsOn { get; private set; }

    protected override KeepAwakeSettings SelectSettings(AppSettings s) => s.KeepAwake;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        if (Settings.RestoreOnStartup && Context.Runtime.Read(r => r.KeepAwake))
        {
            try
            {
                _lock.Set(true, Settings.KeepScreenOn);
                IsOn = true;
                Log.LogInformation("Keep awake restored on startup (keep screen on: {Screen})", Settings.KeepScreenOn);
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Could not restore Keep awake on startup");
                IsOn = false;
            }
        }
        Publish("control/keep_awake/state", IsOn);
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        _lock.Set(false, false);
        IsOn = false;
        return Task.CompletedTask;
    }

    public override bool TryApplyLive(AppSettings old, AppSettings now)
    {
        if (old.KeepAwake.KeepScreenOn != now.KeepAwake.KeepScreenOn && IsOn)
            _ = RunCommandAsync($"Keep awake (keep screen on → {(now.KeepAwake.KeepScreenOn ? "on" : "off")})", () =>
            {
                _lock.Set(true, now.KeepAwake.KeepScreenOn);
                return Task.CompletedTask;
            });
        return true;
    }

    public Task SetAsync(bool on) => RunCommandAsync($"Keep awake → {(on ? "on" : "off")}", () =>
    {
        _lock.Set(on, Settings.KeepScreenOn);
        IsOn = on;
        Context.Runtime.Update(r => r.KeepAwake = on);
        Publish("control/keep_awake/state", IsOn, immediate: true);
        return Task.CompletedTask;
    });

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SwitchEntity("keep_awake", "Keep Awake", "control/keep_awake/set", "control/keep_awake/state", SetAsync) { Icon = "mdi:coffee" };
    }
}
