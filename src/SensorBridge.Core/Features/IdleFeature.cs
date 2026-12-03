using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class IdleFeature(FeatureContext context) : FeatureBase<IdleSettings>(context)
{
    public override string Id => "idle";
    public override string DisplayName => "Idle detection";
    public override string Description => "Active/Idle state from keyboard and mouse input, and when you were last active.";
    public override string Icon => "Person24";

    private IdleMonitor? _idle;

    [ObservableProperty] public partial bool IsActive { get; private set; }
    [ObservableProperty] public partial DateTimeOffset LastActive { get; private set; } = DateTimeOffset.UtcNow;

    protected override IdleSettings SelectSettings(AppSettings s) => s.Idle;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        _idle = new IdleMonitor(Log);
        RunEvery(TimeSpan.FromSeconds(1), async token =>
        {
            if (await _idle.IdleTimeAsync(token) is not { } idle)
            {
                SetStatus(FeatureState.Warning, "This desktop doesn't report idle time (on X11, install xprintidle).");
                return;
            }
            if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
            IsActive = idle.TotalSeconds < Settings.ActiveThresholdSeconds;
            var last = DateTimeOffset.UtcNow - idle;
            LastActive = new DateTimeOffset(last.Ticks - last.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
            Publish("sensors/idle_state", IsActive ? "Active" : "Idle");
            Publish("sensors/last_active", LastActive.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
        }, "Idle check");
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        _idle?.Dispose();
        _idle = null;
        return Task.CompletedTask;
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("idle_state", "Idle Status", "sensors/idle_state") { Icon = "mdi:desktop-classic", StateClass = null };
        yield return new SensorEntity("last_active", "Last Active", "sensors/last_active") { DeviceClass = "timestamp", StateClass = null };
    }
}
