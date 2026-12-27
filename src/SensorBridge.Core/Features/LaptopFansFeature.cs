using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Cooling;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>
/// Built-in laptop fan control on Linux (e.g. HP OMEN/Victus via hp-wmi hwmon PWM): Auto (BIOS curve), Max,
/// Manual speed, and temperature-driven fan curves with hysteresis. Always restores BIOS Auto on stop, sleep,
/// shutdown, or prolonged sensor loss so fans never get stuck at a low manual speed.
/// </summary>
public sealed partial class LaptopFansFeature(FeatureContext context, HardwareMonitor monitor) : FeatureBase<LaptopFanSettings>(context)
{
    public const string Auto = "Auto";
    public const string Max = "Max";
    public const string Manual = "Manual";

    private string? _hwmonDir;
    private IDisposable? _lease;
    private readonly Queue<double> _temperatures = new();
    private int _lastManualSpeed = 60;
    private int _targetSpeed = -1;
    private string _lastActivePreset = "Balanced";
    private int _missingTemperatureTicks;
    private string? _problem;
    private bool _reapplyAfterResume;

    public override string Id => "laptopfans";
    public override string DisplayName => "Built-in fans";
    public override string Description => "Control built-in laptop fans (Auto, Max, Manual, or temperature curves) through the kernel's hwmon PWM interface.";
    public override string Icon => "WeatherSnowflake24";

    [ObservableProperty] public partial bool HasFans { get; private set; }
    [ObservableProperty] public partial string Preset { get; private set; } = Auto;
    [ObservableProperty] public partial int Speed { get; private set; }
    [ObservableProperty] public partial int FanCount { get; private set; }
    [ObservableProperty] public partial int? Fan1Rpm { get; private set; }
    [ObservableProperty] public partial int? Fan2Rpm { get; private set; }
    [ObservableProperty] public partial double? Temperature { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> PresetNames { get; private set; } = [Auto, Max, Manual];

    /// <summary>True when SensorBridge is actively driving the fans (not in BIOS Auto).</summary>
    public bool IsControlling => !Preset.Equals(Auto, StringComparison.OrdinalIgnoreCase);

    protected override LaptopFanSettings SelectSettings(AppSettings s) => s.LaptopFans;

    protected override async Task OnStartAsync(CancellationToken ct)
    {
        _hwmonDir = LaptopFan.FindDirectory();
        HasFans = _hwmonDir is not null;
        PresetNames = [Auto, Max, Manual, .. Settings.Curves.Select(c => c.Name)];
        _problem = null;
        _temperatures.Clear();
        _missingTemperatureTicks = 0;
        _targetSpeed = -1;
        _reapplyAfterResume = false;

        if (!HasFans) return;

        var memory = Context.Runtime.Read(r => r.LaptopFans);
        _lastManualSpeed = memory.HasValue ? Math.Clamp(memory.ManualSpeed, 1, 100) : Math.Clamp(Settings.DefaultManualSpeed, 1, 100);
        if (LaptopFan.Read(_hwmonDir!) is { } initial)
        {
            FanCount = initial.Rpm.Count;
            UpdateTelemetry(initial);
        }

        _lease = monitor.Acquire();
        Context.Power.Suspending += OnSuspending;
        Context.Power.Resumed += OnResumed;
        Context.Power.ShuttingDown += OnShuttingDown;

        var startupPreset = Settings.StartupBehavior switch
        {
            LaptopFanStartup.RestoreLast when memory.HasValue && IsValidPreset(memory.Preset) => memory.Preset,
            LaptopFanStartup.RestoreLast when !memory.HasValue && IsValidPreset(Settings.StartupPreset) => Settings.StartupPreset,
            LaptopFanStartup.StartPreset when IsValidPreset(Settings.StartupPreset) => Settings.StartupPreset,
            _ => Auto,
        };
        if (startupPreset != Auto) _lastActivePreset = startupPreset;

        await RunCommandAsync($"Built-in fans startup → {startupPreset}", () => ApplyPresetCoreAsync(startupPreset, immediate: true));
        RunEvery(() => TimeSpan.FromSeconds(Settings.CurveIntervalSeconds), _ => RunSilentlyAsync(TickAsync), "Built-in fans loop");
    }

    protected override Task OnStopAsync()
    {
        Context.Power.Suspending -= OnSuspending;
        Context.Power.Resumed -= OnResumed;
        Context.Power.ShuttingDown -= OnShuttingDown;
        RestoreAutoSafely("stopping");
        _lease?.Dispose();
        _lease = null;
        return Task.CompletedTask;
    }

    public Task SetPresetAsync(string preset) => RunCommandAsync($"Built-in fans → {preset}", () => ApplyPresetCoreAsync(preset, immediate: true));

    public Task SetSpeedAsync(int percent) => RunCommandAsync($"Built-in fans speed → {percent}%", () =>
    {
        if (!HasFans || _hwmonDir is null) return Task.CompletedTask;
        if (percent <= 0) return ApplyPresetCoreAsync(Auto, immediate: true);
        Preset = Manual;
        _lastActivePreset = Manual;
        _lastManualSpeed = Math.Clamp(percent, 1, 100);
        WriteManual(_lastManualSpeed);
        Remember();
        PublishState(immediate: true);
        return Task.CompletedTask;
    });

    /// <summary>Home Assistant fan switch: ON restores the last active preset/curve, OFF hands back to BIOS Auto.</summary>
    public Task SetActiveAsync(bool on) => SetPresetAsync(on ? (_lastActivePreset != Auto ? _lastActivePreset : Settings.StartupPreset) : Auto);

    private Task ApplyPresetCoreAsync(string preset, bool immediate)
    {
        if (!HasFans || _hwmonDir is null) return Task.CompletedTask;

        if (preset.Equals(Auto, StringComparison.OrdinalIgnoreCase))
        {
            Preset = Auto;
            _targetSpeed = -1;
            _temperatures.Clear();
            WriteAuto();
        }
        else if (preset.Equals(Max, StringComparison.OrdinalIgnoreCase))
        {
            Preset = Max;
            _lastActivePreset = Max;
            _targetSpeed = 100;
            _temperatures.Clear();
            WriteMax();
        }
        else if (preset.Equals(Manual, StringComparison.OrdinalIgnoreCase))
        {
            Preset = Manual;
            _lastActivePreset = Manual;
            _temperatures.Clear();
            WriteManual(_lastManualSpeed);
        }
        else if (Curve(preset) is { } curve)
        {
            var canonical = Settings.Curves.First(c => c.Name.Equals(preset, StringComparison.OrdinalIgnoreCase)).Name;
            Preset = canonical;
            _lastActivePreset = canonical;
            _temperatures.Clear();
            var temp = ReadTemperature();
            var initialSpeed = curve.Evaluate(temp ?? curve.Points[0].Temperature, Settings.InterpolateCurve);
            WriteManual(initialSpeed);
        }
        else
        {
            Log.LogWarning("Unknown built-in fan preset {Preset}", preset);
            return Task.CompletedTask;
        }

        Remember();
        ReadAndPublish(immediate);
        return Task.CompletedTask;
    }

    private Task TickAsync()
    {
        if (!HasFans || _hwmonDir is null) return Task.CompletedTask;

        if (_reapplyAfterResume)
        {
            _reapplyAfterResume = false;
            Log.LogInformation("Re-applying built-in fans mode {Preset} after resume", Preset);
            return ApplyPresetCoreAsync(Preset, immediate: true);
        }

        var temp = ReadTemperature();
        Temperature = temp;

        if (Curve(Preset) is { } curve)
        {
            if (temp is null)
            {
                _missingTemperatureTicks++;
                if (_missingTemperatureTicks == 5)
                {
                    Log.LogWarning("Built-in fans curve paused: temperature unavailable, handing back to BIOS Auto for safety");
                    WriteAuto();
                    _targetSpeed = -1;
                }
            }
            else
            {
                _missingTemperatureTicks = 0;
                _temperatures.Enqueue(temp.Value);
                while (_temperatures.Count > Math.Max(1, Settings.TemperatureSamples)) _temperatures.Dequeue();
                var average = _temperatures.Average();
                var next = curve.NextSpeed(_targetSpeed, average, Settings.HysteresisCelsius, Settings.InterpolateCurve);
                if (next != _targetSpeed)
                {
                    Log.LogInformation("Built-in fans ({Preset}): {Temp:0.0}°C → {Speed}%", Preset, average, next);
                    WriteManual(next);
                }
            }
        }
        else if (Preset == Max)
        {
            if (LaptopFan.Read(_hwmonDir) is { Mode: not LaptopFanControlMode.Max }) WriteMax();
        }
        else if (Preset == Manual)
        {
            if (LaptopFan.Read(_hwmonDir) is { Mode: not LaptopFanControlMode.Manual }) WriteManual(_lastManualSpeed);
        }

        ReadAndPublish(immediate: false);
        return Task.CompletedTask;
    }

    private void WriteAuto()
    {
        if (_hwmonDir is null) return;
        // If BIOS Auto is already active, avoid writing (works without Grant access).
        if (LaptopFan.Read(_hwmonDir) is { Mode: LaptopFanControlMode.Auto })
        {
            ClearProblem();
            return;
        }
        TryWrite(() => LaptopFan.SetAuto(_hwmonDir));
    }

    private void WriteMax()
    {
        if (_hwmonDir is null) return;
        if (TryWrite(() => LaptopFan.SetMax(_hwmonDir))) _targetSpeed = 100;
    }

    private void WriteManual(int percent)
    {
        if (_hwmonDir is null) return;
        var clamped = Math.Clamp(percent, 0, 100);
        if (TryWrite(() => LaptopFan.SetManualPercent(_hwmonDir, clamped))) _targetSpeed = clamped;
    }

    private bool TryWrite(Action write)
    {
        try
        {
            write();
            ClearProblem();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            SetProblem("Built-in fans need access: use Grant access on the dashboard.");
            return false;
        }
        catch (IOException ex)
        {
            SetProblem($"Built-in fans couldn't be changed: {ex.Message}");
            return false;
        }
    }

    private void SetProblem(string message)
    {
        if (_problem != message) Log.LogWarning("{Problem}", message);
        _problem = message;
        SetStatus(FeatureState.Warning, message);
    }

    private void ClearProblem()
    {
        _problem = null;
        if (State == FeatureState.Warning) SetStatus(FeatureState.Running, "");
    }

    private void ReadAndPublish(bool immediate)
    {
        if (_hwmonDir is not null && LaptopFan.Read(_hwmonDir) is { } state)
            UpdateTelemetry(state);
        PublishState(immediate);
    }

    private void UpdateTelemetry(LaptopFanState state)
    {
        Speed = _targetSpeed >= 0 && Preset != Auto ? _targetSpeed : state.Percent;
        Fan1Rpm = state.Rpm.Count > 0 ? state.Rpm[0] : null;
        Fan2Rpm = state.Rpm.Count > 1 ? state.Rpm[1] : null;
        if (state.Rpm.Count != FanCount)
        {
            FanCount = state.Rpm.Count;
            RegisterEntities();
        }
    }

    private void PublishState(bool immediate)
    {
        Publish("control/laptop_fans/state", IsControlling, immediate);
        Publish("control/laptop_fans/speed/state", Speed.ToString(), immediate);
        Publish("control/laptop_fans/preset/state", Preset, immediate);
        if (Fan1Rpm is { } rpm1) Publish("sensors/laptop_fan_1_rpm", rpm1.ToString(), immediate);
        if (Fan2Rpm is { } rpm2) Publish("sensors/laptop_fan_2_rpm", rpm2.ToString(), immediate);
    }

    private double? ReadTemperature()
    {
        var snap = monitor.Latest;
        var package = snap.CpuValue("package_temp");
        var coreMax = snap.CpuValue("core_temp_max");
        var gpu = snap.GpuValue("gpu_temp");
        return Settings.TemperatureSource switch
        {
            CoolerTemperatureSource.CpuCoreMax => coreMax ?? package,
            CoolerTemperatureSource.CpuPackage => package ?? coreMax,
            _ => new[] { package, coreMax, gpu }.Max(),
        };
    }

    private FanCurve? Curve(string name)
    {
        var entry = Settings.Curves.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return entry is not null && FanCurve.TryParse(entry.Points, out var curve, out _) ? curve : null;
    }

    private bool IsValidPreset(string name) =>
        name.Equals(Auto, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Max, StringComparison.OrdinalIgnoreCase)
        || name.Equals(Manual, StringComparison.OrdinalIgnoreCase)
        || Curve(name) is not null;

    private void OnSuspending() => RestoreAutoSafely("sleeping");

    private void OnShuttingDown() => RestoreAutoSafely("shutting down");

    private void OnResumed()
    {
        if (IsControlling) _reapplyAfterResume = true;
    }

    private void RestoreAutoSafely(string reason)
    {
        if (_hwmonDir is null || !IsControlling) return;
        try
        {
            LaptopFan.SetAuto(_hwmonDir);
            Log.LogInformation("Restored built-in fans to BIOS Auto ({Reason})", reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogDebug(ex, "Could not restore built-in fans to BIOS Auto ({Reason})", reason);
        }
    }

    private void Remember() => Context.Runtime.Update(r =>
    {
        r.LaptopFans.HasValue = true;
        r.LaptopFans.Preset = Preset;
        r.LaptopFans.ManualSpeed = _lastManualSpeed;
    });

    protected override IEnumerable<Entity> BuildEntities()
    {
        if (!HasFans) yield break;

        yield return new FanEntity("laptop_fans", "Laptop Fans")
        {
            CommandTopic = "control/laptop_fans/set",
            StateTopic = "control/laptop_fans/state",
            PercentageCommandTopic = "control/laptop_fans/speed/set",
            PercentageStateTopic = "control/laptop_fans/speed/state",
            PresetCommandTopic = "control/laptop_fans/preset/set",
            PresetStateTopic = "control/laptop_fans/preset/state",
            PresetModes = [Auto, Max, Manual, .. Settings.Curves.Select(c => c.Name)],
            OnPower = SetActiveAsync,
            OnPercentage = SetSpeedAsync,
            OnPreset = SetPresetAsync,
            Icon = "mdi:fan",
        };
        if (FanCount >= 1)
            yield return new SensorEntity("laptop_fan_1_rpm", "Laptop Fan 1 Speed", "sensors/laptop_fan_1_rpm") { Unit = "RPM", Icon = "mdi:fan" };
        if (FanCount >= 2)
            yield return new SensorEntity("laptop_fan_2_rpm", "Laptop Fan 2 Speed", "sensors/laptop_fan_2_rpm") { Unit = "RPM", Icon = "mdi:fan" };
    }
}
