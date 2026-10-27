using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>Windows 11 power mode (the slider under Settings → System → Power).</summary>
public sealed partial class PowerProfileFeature(FeatureContext context) : FeatureBase<PowerProfileSettings>(context)
{
    private readonly Dictionary<string, Guid> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private string? _override;
    private DateTime _overrideUntil;

    public override string Id => "powerprofile";
    public override string DisplayName => "Power mode";
    public override string Description => "Windows 11 power mode: best performance, balanced or best power efficiency.";
    public override string Icon => "Flash24";

    [ObservableProperty] public partial string CurrentProfile { get; private set; } = "unknown";
    [ObservableProperty] public partial IReadOnlyList<string> ProfileNames { get; private set; } = [];

    protected override PowerProfileSettings SelectSettings(AppSettings s) => s.PowerProfiles;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        _resolved.Clear();
        ProfileNames = Settings.Profiles.Select(p => p.Name).ToList();
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RefreshAsync(), "Power mode refresh");
        return Task.CompletedTask;
    }

    public Task RefreshAsync(bool immediate = false)
    {
        if (_override is not null && DateTime.UtcNow < _overrideUntil)
        {
            CurrentProfile = _override;
        }
        else
        {
            _override = null;
            var current = Native.GetPowerOverlay();
            CurrentProfile = current is null
                ? "unknown"
                : Settings.Profiles.FirstOrDefault(p => Resolve(p) == current)?.Name ?? current.Value.ToString();
        }
        Publish("control/power_profile/state", CurrentProfile, immediate);
        return Task.CompletedTask;
    }

    public Task SelectAsync(string name) => RunCommandAsync($"Power mode → {name}", async () =>
    {
        var profile = Settings.Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (profile is null || Resolve(profile) is not { } guid)
        {
            Log.LogWarning("Unknown power mode {Name}", name);
            return;
        }
        if (!Native.SetPowerOverlay(guid))
        {
            Log.LogError("Windows refused power mode {Name} ({Guid})", name, guid);
            return;
        }
        Log.LogInformation("Power mode → {Name}", profile.Name);
        // Windows takes a moment to report the new overlay.
        _override = profile.Name;
        _overrideUntil = DateTime.UtcNow.AddSeconds(5);
        await RefreshAsync(immediate: true);
    });

    /// <summary>Full GUIDs are used as-is; a prefix is looked up in the registry (the performance overlay differs per machine).</summary>
    private Guid? Resolve(PowerProfileEntry profile)
    {
        if (_resolved.TryGetValue(profile.Name, out var cached)) return cached;
        Guid? result = Guid.TryParse(profile.Guid, out var full) ? full : FindByPrefix(profile.Guid);
        if (result is { } g) _resolved[profile.Name] = g;
        return result;
    }

    private Guid? FindByPrefix(string prefix)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes");
            var match = key?.GetSubKeyNames().FirstOrDefault(n => n.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase));
            return match is not null && Guid.TryParse(match, out var g) ? g : null;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Could not resolve power mode GUID prefix {Prefix}", prefix);
            return null;
        }
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SelectEntity("power_profile", "Power Profile", Settings.Profiles.Select(p => p.Name).ToList(),
            "control/power_profile/set", "control/power_profile/state", SelectAsync) { Icon = "mdi:lightning-bolt" };
    }
}
