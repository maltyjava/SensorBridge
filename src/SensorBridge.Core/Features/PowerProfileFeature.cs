using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>The desktop's power mode (power-profiles-daemon), which also sets the laptop firmware's platform profile.</summary>
public sealed partial class PowerProfileFeature(FeatureContext context) : FeatureBase<PowerProfileSettings>(context)
{
    public override string Id => "powerprofile";
    public override string DisplayName => "Power mode";
    public override string Description => "Performance, balanced or power saver, through power-profiles-daemon. OmenMon's GPU power isn't available on Linux.";
    public override string Icon => "Flash24";

    [ObservableProperty] public partial string CurrentProfile { get; private set; } = "unknown";
    [ObservableProperty] public partial IReadOnlyList<string> ProfileNames { get; private set; } = [];

    protected override PowerProfileSettings SelectSettings(AppSettings s) => s.PowerProfiles;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        ProfileNames = Settings.Profiles.Select(p => p.Name).ToList();
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => RefreshAsync()), "Power mode refresh");
        return Task.CompletedTask;
    }

    public async Task RefreshAsync(bool immediate = false)
    {
        var current = await PowerProfiles.GetAsync();
        CurrentProfile = current is null
            ? "unknown"
            : Settings.Profiles.FirstOrDefault(p => PowerProfiles.Resolve(p.Guid) == current)?.Name ?? current;
        Publish("control/power_profile/state", CurrentProfile, immediate);
        if (current is null) SetStatus(FeatureState.Warning, "power-profiles-daemon isn't running.");
        else if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
    }

    public Task SelectAsync(string name) => RunCommandAsync($"Power mode → {name}", async () =>
    {
        var profile = Settings.Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            Log.LogWarning("Unknown power mode {Name}", name);
            return;
        }
        var wanted = PowerProfiles.Resolve(profile.Guid);
        if (await PowerProfiles.SetAsync(wanted) is { } error)
            Log.LogError("Power mode {Name} was refused: {Error}", name, error);
        else if (await SettledAsync(wanted) is { } other)
        {
            // Some laptops (HP's firmware driver) bounce from performance to balanced when power saver is set,
            // and the daemon follows. From balanced it sticks, so setting it once more is enough.
            Log.LogInformation("Power mode went to {Other} instead of {Wanted}; setting it again", other, wanted);
            await PowerProfiles.SetAsync(wanted);
            if (await SettledAsync(wanted) is { } still) Log.LogWarning("Power mode {Name} didn't stick: it is {Other}", name, still);
        }
        await RefreshAsync(immediate: true);
    });

    /// <summary>Null if <paramref name="wanted"/> is still active a moment after setting it, else what is active instead.</summary>
    private static async Task<string?> SettledAsync(string wanted)
    {
        await Task.Delay(500);
        var now = await PowerProfiles.GetAsync();
        return now is null || now == wanted ? null : now;
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SelectEntity("power_profile", "Power Profile", Settings.Profiles.Select(p => p.Name).ToList(),
            "control/power_profile/set", "control/power_profile/state", SelectAsync) { Icon = "mdi:lightning-bolt" };
    }
}
