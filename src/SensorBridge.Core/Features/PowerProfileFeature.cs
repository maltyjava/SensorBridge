using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>
/// The power mode: power-profiles-daemon on Linux (which also sets the laptop firmware's platform profile), Windows 11's
/// power mode on Windows. On HP
/// OMEN laptops it also sets the GPU power with each mode (or keeps a chosen one), and on Intel CPUs it can hold the
/// CPU package power limits.
/// </summary>
public sealed partial class PowerProfileFeature(FeatureContext context) : FeatureBase<PowerProfileSettings>(context)
{
    private const int MinWatts = 5, MaxWatts = 300;

    /// <summary>The power-profiles-daemon profile GPU power was last applied for; null to apply it on the next poll.</summary>
    private string? _gpuAppliedFor;
    private bool _resyncProfile;
    private string? _gpuProblem;
    private DateTime _gpuFailedAt;
    private string? _cpuProblem;
    /// <summary>Per domain, while the CPU limit is on.</summary>
    private readonly Dictionary<string, CpuLimitTracker> _cpuLimits = [];

    public override string Id => "powerprofile";
    public override string DisplayName => "Power mode";
    public override string Description => OperatingSystem.IsWindows()
        ? "Windows 11 power mode: best performance, balanced or best power efficiency. Also GPU power on HP OMEN laptops (through OmenMon), and a CPU power limit (PL1/PL2) on Intel CPUs."
        : "Performance, balanced or power saver, through power-profiles-daemon. Also GPU power on HP OMEN laptops, and a CPU power limit (PL1/PL2) on Intel CPUs.";
    public override string Icon => "Flash24";

    [ObservableProperty] public partial string CurrentProfile { get; private set; } = "unknown";
    [ObservableProperty] public partial IReadOnlyList<string> ProfileNames { get; private set; } = [];

    /// <summary>An HP laptop whose GPU power can be set; on Windows only while OmenMon is found.</summary>
    [ObservableProperty] public partial bool HasGpuPower { get; private set; }
    /// <summary>The level the firmware reports, or "" before it's known.</summary>
    [ObservableProperty] public partial string GpuPower { get; private set; } = "";
    [ObservableProperty] public partial bool GpuFollowsMode { get; private set; }

    /// <summary>An Intel CPU with package power limits.</summary>
    [ObservableProperty] public partial bool HasCpuLimit { get; private set; }
    [ObservableProperty] public partial bool CpuLimitOn { get; private set; }
    [ObservableProperty] public partial int CpuPl1 { get; private set; }
    [ObservableProperty] public partial int CpuPl2 { get; private set; }
    /// <summary>Omen Gaming Hub manages PL1, so there is one limit to set instead of two.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CpuPl1Label))]
    public partial bool HasOneCpuLimit { get; private set; }
    public string CpuPl1Label => HasOneCpuLimit ? "CPU limit (W)" : "PL1 sustained (W)";
    /// <summary>The limits the CPU has now, e.g. "PL1 80 W, PL2 80 W".</summary>
    [ObservableProperty] public partial string CpuLimitsNow { get; private set; } = "";

    public IReadOnlyList<string> GpuPowerLevels => OmenMon.GpuPowerLevels;

    protected override PowerProfileSettings SelectSettings(AppSettings s) => s.PowerProfiles;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        ProfileNames = Settings.Profiles.Select(p => p.Name).ToList();
#if WINDOWS
        OmenGpu.ConfiguredPath = Settings.OmenMonPath;
        OmenGpu.RememberedPath = Context.Runtime.Read(r => r.OmenMonPath);
        OmenGpu.Found -= RememberOmenMon;
        OmenGpu.Found += RememberOmenMon;
#endif
        HasGpuPower = OmenGpu.IsAvailable;
        HasCpuLimit = CpuPowerLimit.Domains().Count > 0;
        HasOneCpuLimit = HasCpuLimit && CpuPowerLimit.Pl1IsManaged;
        _gpuAppliedFor = null;
        _resyncProfile = PowerProfiles.NeedsEcResync;
        _gpuProblem = _cpuProblem = null;
        ShowSettings();
        Context.Power.Resumed += OnResumed;
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => RefreshAsync()), "Power mode refresh");
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        Context.Power.Resumed -= OnResumed;
        RestoreCpuLimits();
        return Task.CompletedTask;
    }

#if WINDOWS
    private void RememberOmenMon(string path) => Context.Runtime.Update(r => r.OmenMonPath = path);
#endif

    /// <summary>The firmware may reset GPU power and EC thermal policy while asleep, so both are re-applied on the next poll.</summary>
    private void OnResumed()
    {
        _gpuAppliedFor = null;
        _resyncProfile = PowerProfiles.NeedsEcResync;
    }

    /// <summary>GPU and CPU power settings change without a restart: they are applied on the spot.</summary>
    public override bool TryApplyLive(AppSettings old, AppSettings now)
    {
        static PowerProfileSettings WithoutLimits(PowerProfileSettings s)
        {
            var c = Json.Clone(s);
            c.GpuFollowsPowerMode = default;
            c.ManualGpuPower = "";
            c.CpuLimitEnabled = default;
            c.CpuPl1Watts = c.CpuPl2Watts = 0;
            foreach (var p in c.Profiles) p.GpuPower = "";
            return c;
        }
        if (!IsRunning || !Json.SameContent(WithoutLimits(old.PowerProfiles), WithoutLimits(now.PowerProfiles))) return false;
        ShowSettings();
        _gpuAppliedFor = null;
        _ = RunCommandAsync("Applying GPU and CPU power settings", () => RefreshAsync(immediate: true));
        return true;
    }

    private void ShowSettings()
    {
        GpuFollowsMode = Settings.GpuFollowsPowerMode;
        CpuLimitOn = Settings.CpuLimitEnabled;
        CpuPl1 = Settings.CpuPl1Watts;
        CpuPl2 = Settings.CpuPl2Watts;
        Publish("control/gpu_power_follows_mode/state", GpuFollowsMode);
        Publish("control/cpu_power_limit/state", CpuLimitOn);
        Publish("control/cpu_pl1/state", CpuPl1.ToString());
        Publish("control/cpu_pl2/state", CpuPl2.ToString());
    }

    public async Task RefreshAsync(bool immediate = false)
    {
        var current = await PowerProfiles.GetAsync();
        if (current is not null && _resyncProfile)
        {
            _resyncProfile = false;
            if (current == "performance")
            {
                Log.LogInformation("Re-syncing HP firmware thermal policy for performance mode");
                if (await PowerProfiles.ResyncAsync(current) is { } resyncError)
                    Log.LogWarning("Could not re-sync power mode: {Error}", resyncError);
                if (await OmenGpu.ActualizeCpuPowerAsync() is { } actError)
                    Log.LogDebug("CPU PL1/PL2 actualization skipped: {Error}", actError);
                current = await PowerProfiles.GetAsync() ?? current;
                _gpuAppliedFor = null;
            }
        }
        CurrentProfile = current is null
            ? "unknown"
            : Settings.Profiles.FirstOrDefault(p => PowerProfiles.Resolve(p.Guid) == current)?.Name ?? current;
        Publish("control/power_profile/state", CurrentProfile, immediate);

        CheckGpuPowerAvailable();

        // After a failure (e.g. before access was granted) it's tried again once a minute.
        if (current is not null && (current != _gpuAppliedFor || _gpuProblem is not null && DateTime.UtcNow - _gpuFailedAt > TimeSpan.FromMinutes(1)))
        {
            await ApplyGpuPowerAsync(current, immediate);
            _gpuAppliedFor = current;
        }
        ApplyCpuLimits();

        if (current is null) SetStatus(FeatureState.Warning, PowerProfiles.Unavailable);
        else if ((_gpuProblem ?? _cpuProblem) is { } problem) SetStatus(FeatureState.Warning, problem);
        else if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
    }

    /// <summary>GPU power comes and goes with OmenMon on Windows: without it there is nothing to show or set.</summary>
    private void CheckGpuPowerAvailable()
    {
        var available = OmenGpu.IsAvailable;
        if (available == HasGpuPower) return;
        HasGpuPower = available;
        _gpuAppliedFor = null;
        _gpuProblem = null;
        Log.LogInformation("GPU power is {State}", available ? "available" : "hidden: OmenMon wasn't found");
        RegisterEntities();
    }

    /// <summary>The level for <paramref name="profile"/> (a power-profiles-daemon name), or null to leave GPU power alone.</summary>
    internal static string? WantedGpuPower(PowerProfileSettings settings, string profile)
    {
        var level = settings.GpuFollowsPowerMode
            ? settings.Profiles.FirstOrDefault(p => PowerProfiles.Resolve(p.Guid) == profile)?.GpuPower
            : settings.ManualGpuPower;
        return string.IsNullOrWhiteSpace(level) ? null : level;
    }

    private async Task ApplyGpuPowerAsync(string profile, bool immediate)
    {
        if (!HasGpuPower || WantedGpuPower(Settings, profile) is not { } wanted) return;
        var (state, error) = await OmenGpu.SetAsync(wanted);
        if (state is null)
        {
            if (error != _gpuProblem) Log.LogWarning("GPU power {Level}: {Error}", wanted, error);
            _gpuProblem = error;
            _gpuFailedAt = DateTime.UtcNow;
            return;
        }
        _gpuProblem = null;
        GpuPower = state.Level ?? "";
        Publish("control/gpu_power/state", GpuPower, immediate);
        if (state.Level == wanted) Log.LogInformation("GPU power is {Level}", wanted);
        else Log.LogWarning("GPU power {Level} didn't stick: custom TGP {Tgp}, Dynamic Boost {Boost}", wanted, state.CustomTgp, state.DynamicBoost);
    }

    /// <summary>Called every poll: puts the limits back if the firmware changed them (HP's does on each mode change).</summary>
    private void ApplyCpuLimits()
    {
        if (!HasCpuLimit)
        {
            _cpuProblem = Settings.CpuLimitEnabled ? CpuPowerLimit.Unavailable : null;
            return;
        }
        HasOneCpuLimit = CpuPowerLimit.Pl1IsManaged;
        var domains = CpuPowerLimit.Domains();
        if (!Settings.CpuLimitEnabled)
        {
            RestoreCpuLimits();
            _cpuProblem = null;
        }
        else
        {
            string? problem = null;
            foreach (var domain in domains)
            {
                if (CpuPowerLimit.Read(domain) is not { } now) continue;
                if (!_cpuLimits.TryGetValue(domain, out var tracker)) _cpuLimits[domain] = tracker = new CpuLimitTracker();
                var changed = tracker.Observe(now);
                var wanted = tracker.Target(new CpuLimits(Settings.CpuPl1Watts, Settings.CpuPl2Watts), HasOneCpuLimit);
                if (now == wanted)
                {
                    tracker.Wrote(now);
                    continue;
                }
                try
                {
                    CpuPowerLimit.Write(domain, wanted);
                    tracker.Wrote(CpuPowerLimit.Read(domain) ?? wanted); // The CPU may round or clamp it.
                    if (changed) Log.LogInformation("CPU power limit on {Domain} was changed to {Now}; set to {Wanted} again", Path.GetFileName(domain), now, wanted);
                    else Log.LogInformation("CPU power limit on {Domain} set to {Wanted} (was {Now})", Path.GetFileName(domain), wanted, now);
                }
                catch (UnauthorizedAccessException) { problem = "The CPU power limit needs access: use Grant access on the dashboard."; }
                catch (IOException ex)
                {
                    if (CpuPowerLimit.Read(domain) is { } after && after != now) tracker.Wrote(after);
                    problem = $"The CPU power limit couldn't be set: {ex.Message}";
                }
            }
            if (problem is not null && problem != _cpuProblem) Log.LogWarning("{Problem}", problem);
            _cpuProblem = problem;
        }

        var readings = domains.Select(CpuPowerLimit.Read).OfType<CpuLimits>().ToList();
        CpuLimitsNow = EffectiveLimits(readings) is { } limits ? DescribeCpuLimits(limits, HasOneCpuLimit) : "";
    }

    /// <summary>Intel enforces the lower of MSR and MMIO RAPL, so report the effective minimum across domains.</summary>
    internal static CpuLimits? EffectiveLimits(IReadOnlyList<CpuLimits> readings) => readings.Count == 0
        ? null
        : new CpuLimits(readings.Min(l => l.Pl1), readings.Min(l => l.Pl2));

    internal static string DescribeCpuLimits(CpuLimits now, bool pl1IsManaged) => !pl1IsManaged
        ? $"Now {now}"
        : now.Pl2 < now.Pl1
            ? $"Now {now.Pl2} W. Omen Gaming Hub allows up to {now.Pl1} W."
            : $"Now {now}, set by Omen Gaming Hub.";

    private void RestoreCpuLimits()
    {
        foreach (var (domain, tracker) in _cpuLimits)
        {
            if (CpuPowerLimit.Read(domain) is not { } now || tracker.Restored(now) is var limits && limits == now) continue;
            try
            {
                CpuPowerLimit.Write(domain, limits);
                Log.LogInformation("CPU power limit on {Domain} back to {Limits}", Path.GetFileName(domain), limits);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.LogWarning("CPU power limit on {Domain} couldn't be put back: {Error}", Path.GetFileName(domain), ex.Message); }
        }
        _cpuLimits.Clear();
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
        _resyncProfile = false;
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
        if (wanted == "performance" && await OmenGpu.ActualizeCpuPowerAsync() is { } actError)
            Log.LogDebug("CPU PL1/PL2 actualization skipped: {Error}", actError);
        await RefreshAsync(immediate: true);
    });

    /// <summary>Choosing a GPU power level by hand stops it following the power mode.</summary>
    public Task SetGpuPowerAsync(string level)
    {
        level = OmenMon.GpuPowerLevels.FirstOrDefault(l => l.Equals(level.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";
        if (level == "")
        {
            Log.LogWarning("Unknown GPU power level");
            return Task.CompletedTask;
        }
        return SaveAsync($"GPU power → {level}", s => { s.ManualGpuPower = level; s.GpuFollowsPowerMode = false; });
    }

    public Task SetGpuFollowsModeAsync(bool on) =>
        SaveAsync($"GPU power follows the power mode → {(on ? "on" : "off")}", s => s.GpuFollowsPowerMode = on);

    public Task SetCpuLimitAsync(bool on) => SaveAsync($"CPU power limit → {(on ? "on" : "off")}", s => s.CpuLimitEnabled = on);

    /// <summary>Keeps PL2 at least PL1, moving the other one if needed. With one limit, either of them sets both.</summary>
    public Task SetCpuWattsAsync(int? pl1, int? pl2) => SaveAsync($"CPU power limit → PL1 {pl1}, PL2 {pl2}", s =>
    {
        if (HasOneCpuLimit) pl1 = pl2 = pl1 ?? pl2;
        if (pl1 is { } a) s.CpuPl1Watts = Math.Clamp(a, MinWatts, MaxWatts);
        if (pl2 is { } b) s.CpuPl2Watts = Math.Clamp(b, MinWatts, MaxWatts);
        if (s.CpuPl2Watts < s.CpuPl1Watts)
        {
            if (pl2 is null) s.CpuPl2Watts = s.CpuPl1Watts;
            else s.CpuPl1Watts = s.CpuPl2Watts;
        }
    });

    /// <summary>Saved like any other setting; <see cref="TryApplyLive"/> then applies it.</summary>
    private Task SaveAsync(string what, Action<PowerProfileSettings> change)
    {
        Log.LogInformation("{Action}", what);
        var errors = Context.Settings.Update(s => change(s.PowerProfiles));
        foreach (var e in errors) Log.LogWarning("{Action} wasn't saved: {Error}", what, e);
        return Task.CompletedTask;
    }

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
        if (HasGpuPower)
        {
            yield return new SelectEntity("gpu_power", "GPU Power", OmenMon.GpuPowerLevels,
                "control/gpu_power/set", "control/gpu_power/state", SetGpuPowerAsync) { Icon = "mdi:expansion-card" };
            yield return new SwitchEntity("gpu_power_follows_mode", "GPU Power Follows Power Mode",
                "control/gpu_power_follows_mode/set", "control/gpu_power_follows_mode/state", SetGpuFollowsModeAsync) { Icon = "mdi:link-variant" };
        }
        if (HasCpuLimit)
        {
            yield return new SwitchEntity("cpu_power_limit", "CPU Power Limit",
                "control/cpu_power_limit/set", "control/cpu_power_limit/state", SetCpuLimitAsync) { Icon = "mdi:speedometer-slow" };
            yield return new NumberEntity("cpu_pl1", "CPU PL1", "control/cpu_pl1/set", "control/cpu_pl1/state", v => SetCpuWattsAsync((int)Math.Round(v), null))
                { Min = MinWatts, Max = MaxWatts, Step = 5, Unit = "W", Icon = "mdi:cpu-64-bit" };
            yield return new NumberEntity("cpu_pl2", "CPU PL2", "control/cpu_pl2/set", "control/cpu_pl2/state", v => SetCpuWattsAsync(null, (int)Math.Round(v)))
                { Min = MinWatts, Max = MaxWatts, Step = 5, Unit = "W", Icon = "mdi:cpu-64-bit" };
        }
    }
}
