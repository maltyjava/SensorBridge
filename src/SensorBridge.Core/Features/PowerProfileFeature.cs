using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>Windows 11 power mode (the slider under Settings → System → Power), and the OmenMon GPU power that goes with each mode.</summary>
public sealed partial class PowerProfileFeature(FeatureContext context) : FeatureBase<PowerProfileSettings>(context)
{
    private readonly Dictionary<string, Guid> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private string? _override;
    private DateTime _overrideUntil;
    private GpuPowerSync? _gpuPower;
    private string? _loggedGpuError;

    public override string Id => "powerprofile";
    public override string DisplayName => "Power mode";
    public override string Description => "Windows 11 power mode: best performance, balanced or best power efficiency. Can also set OmenMon's GPU power for each mode.";
    public override string Icon => "Flash24";

    [ObservableProperty] public partial string CurrentProfile { get; private set; } = "unknown";
    [ObservableProperty] public partial IReadOnlyList<string> ProfileNames { get; private set; } = [];

    protected override PowerProfileSettings SelectSettings(AppSettings s) => s.PowerProfiles;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        _resolved.Clear();
        ProfileNames = Settings.Profiles.Select(p => p.Name).ToList();
        _gpuPower = new GpuPowerSync(SetGpuPowerAsync);
        _loggedGpuError = null;
        Context.Power.Resumed += OnResumed;
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => RefreshAsync()), "Power mode refresh");
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        Context.Power.Resumed -= OnResumed;
        return Task.CompletedTask;
    }

    private void OnResumed() => _gpuPower?.Invalidate(DateTime.UtcNow.AddSeconds(5));

    public async Task RefreshAsync(bool immediate = false)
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
        await SyncGpuPowerAsync();
    }

    private async Task SyncGpuPowerAsync()
    {
        var profile = Settings.Profiles.FirstOrDefault(p => p.Name == CurrentProfile);
        if (profile is null || _gpuPower is null) return;

        await _gpuPower.SyncAsync(profile.Name, profile.GpuPower, DateTime.UtcNow);

        if (_gpuPower.Error is { } error)
        {
            if (error != _loggedGpuError) Log.LogWarning("GPU power for {Mode} not set: {Error}", profile.Name, error);
            SetStatus(FeatureState.Warning, $"GPU power not set: {error}");
        }
        else if (State == FeatureState.Warning)
        {
            SetStatus(FeatureState.Running, "");
        }
        _loggedGpuError = _gpuPower.Error;
    }

    private async Task SetGpuPowerAsync(string level)
    {
        var remembered = Context.Runtime.Read(r => r.OmenMonPath);
        var exe = OmenMon.FindExecutable(Settings.OmenMonPath, remembered)
                  ?? throw new FileNotFoundException("OmenMon wasn't found. Start it, or set its path in Settings.");
        if (exe != remembered) Context.Runtime.Update(r => r.OmenMonPath = exe);

        if (await OmenMon.SetGpuPowerAsync(exe, level, Stopping))
            Log.LogInformation("GPU power → {Level}", level);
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

/// <summary>
/// Decides when a power mode's GPU power gets sent: when the mode changes, whoever changed it, and after startup
/// or sleep. Nothing is sent in between, so a level chosen by hand in OmenMon stays until the next change.
/// </summary>
internal sealed class GpuPowerSync(Func<string, Task> apply)
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);

    private string? _syncedMode;
    private string? _failedMode;
    private DateTime _retryAt;
    private DateTime _waitUntil;

    public string? Error { get; private set; }

    /// <summary>Sends the current mode's level again, no sooner than <paramref name="notBefore"/>.</summary>
    public void Invalidate(DateTime notBefore)
    {
        _syncedMode = null;
        _failedMode = null;
        _waitUntil = notBefore;
    }

    public async Task SyncAsync(string mode, string level, DateTime now)
    {
        if (mode == _syncedMode || now < _waitUntil || (mode == _failedMode && now < _retryAt)) return;

        if (!string.IsNullOrWhiteSpace(level))
        {
            try
            {
                await apply(level);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failedMode = mode;
                _retryAt = now + RetryAfter;
                Error = ex.Message;
                return;
            }
        }
        _syncedMode = mode;
        _failedMode = null;
        Error = null;
    }
}
