using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Cooling;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>
/// Llano V12 Ultra laptop cooler: on/off, manual speed and temperature-driven presets (one per fan curve).
/// The last state is remembered between runs and restored at startup and after the PC wakes, or a default preset is started instead.
/// </summary>
public sealed partial class CoolerFeature(FeatureContext context, HardwareMonitor monitor) : FeatureBase<CoolerSettings>(context)
{
    public const string Manual = "Manual";

    private CoolerDevice? _device;
    private IDisposable? _lease;
    private readonly Queue<double> _temperatures = new();
    private int _lastManualSpeed = 30;
    private int _lastNonZeroSpeed;
    private CoolerSnapshot? _beforeSleep;
    private CoolerSnapshot? _beforeLastOff;
    private DateTime? _lastOffAt;
    private DateTime? _lastCommandAt;
    private DateTime _resumedAt;
    private DateTime? _standbySeen;
    private readonly StandbyStart _standbyStart = new();
    private CoolerSnapshot? _beforeStandby;
    private readonly Queue<double> _standbyTemperatures = new();
    private int _missingTemperatureTicks;
    private volatile bool _shuttingDown;
    private volatile bool _suspending;
    private CoolerSnapshot? _pendingStartupRestore;
    private DateTime _pendingStartupUntil;
    private CancellationTokenSource? _shutdownCts;

    public override string Id => "cooler";
    public override string DisplayName => "Laptop cooler";
    public override string Description => "Llano V12 Ultra USB cooler: on/off, speed, and presets that follow the CPU temperature.";
    public override string Icon => "WeatherSnowflake24";

    [ObservableProperty] public partial bool IsOn { get; private set; }
    [ObservableProperty] public partial int Speed { get; private set; }
    [ObservableProperty] public partial string Preset { get; private set; } = Manual;
    [ObservableProperty] public partial double? Temperature { get; private set; }
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> PresetNames { get; private set; } = [Manual];

    protected override CoolerSettings SelectSettings(AppSettings s) => s.Cooler;

    protected override async Task OnStartAsync(CancellationToken ct)
    {
        var s = Settings;
        if (!HexId.TryParse(s.VendorId, out var vid) || !HexId.TryParse(s.ProductId, out var pid))
            throw new InvalidOperationException("Cooler vendor/product ID is not valid hex.");

        PresetNames = [Manual, .. s.Curves.Select(c => c.Name)];
        _lastManualSpeed = Context.Runtime.Read(r => r.Cooler.HasValue ? r.Cooler.ManualSpeed : s.DefaultManualSpeed);
        _device = new CoolerDevice(vid, pid, Log);
        _lease = monitor.Acquire();
        _shuttingDown = false;
        _suspending = false;
        _pendingStartupRestore = null;
        _shutdownCts?.Dispose();
        _shutdownCts = new CancellationTokenSource();
        Context.Power.Suspending += OnSuspending;
        Context.Power.Resumed += OnResumed;
        Context.Power.StandbyBegan += OnStandbyBegan;
        Bridge.SleepFailed += OnSleepFailed;
        Context.Power.ShuttingDown += OnShuttingDown;

        await RunCommandAsync("Cooler startup", ApplyStartupAsync);
        RunEvery(() => TimeSpan.FromSeconds(Settings.CurveIntervalSeconds), _ => RunSilentlyAsync(TickAsync), "Cooler loop");
    }

    protected override Task OnStopAsync()
    {
        Context.Power.Suspending -= OnSuspending;
        Context.Power.Resumed -= OnResumed;
        Context.Power.StandbyBegan -= OnStandbyBegan;
        Bridge.SleepFailed -= OnSleepFailed;
        _standbyStart.Take();
        Context.Power.ShuttingDown -= OnShuttingDown;
        Context.Power.KeepRunningInStandby(false);
        _standbySeen = null;
        _beforeStandby = null;
        _suspending = false;
        _pendingStartupRestore = null;
        _lease?.Dispose();
        _lease = null;
        _device?.Dispose();
        _device = null;
        _shutdownCts?.Cancel();
        _shutdownCts?.Dispose();
        _shutdownCts = null;
        return Task.CompletedTask;
    }

    // ── Commands (from Home Assistant, the dashboard or the tray) ─────────────

    public Task SetPowerAsync(bool on) => RunCommandAsync($"Cooler → {(on ? "on" : "off")}", () =>
    {
        MarkCommand();
        if (on) return TurnOnAsync();
        MarkOff();
        return TurnOffAsync();
    });

    public Task SetSpeedAsync(int percent) => RunCommandAsync($"Cooler speed → {percent}%", async () =>
    {
        MarkCommand();
        if (percent <= 0)
        {
            MarkOff();
            Preset = Manual;
            await TurnOffAsync();
            return;
        }
        Preset = Manual;
        _lastManualSpeed = Math.Clamp(percent, 1, 100);
        if (await WriteSpeedAsync(_lastManualSpeed, waitForDevice: true, verifyOn: !IsOn)) Remember();
        PublishState(immediate: true);
    });

    public Task SetPresetAsync(string preset) => RunCommandAsync($"Cooler preset → {preset}", () =>
    {
        MarkCommand();
        return ApplyPresetAsync(preset);
    });

    private CoolerSnapshot Snapshot() => new(IsOn, Preset, _lastManualSpeed);

    private void MarkCommand()
    {
        _lastCommandAt = DateTime.UtcNow;
        _pendingStartupRestore = null;
        _suspending = false;
    }

    /// <summary>Remembers the state before an OFF, in case the OFF is part of going to sleep.</summary>
    private void MarkOff()
    {
        if (!IsOn) return;
        _beforeLastOff = Snapshot();
        _lastOffAt = DateTime.UtcNow;
    }

    private async Task ApplyPresetAsync(string preset)
    {
        if (preset.Equals(Manual, StringComparison.OrdinalIgnoreCase))
        {
            Preset = Manual;
            Remember();
            PublishState(immediate: true);
            return;
        }
        if (Curve(preset) is { } curve)
        {
            Preset = Settings.Curves.First(c => c.Name.Equals(preset, StringComparison.OrdinalIgnoreCase)).Name;
            _temperatures.Clear();
            var temp = ReadTemperature();
            var speed = Math.Max(1, curve.Evaluate(temp ?? curve.Points[0].Temperature, Settings.InterpolateCurve));
            if (await WriteSpeedAsync(speed, waitForDevice: true, verifyOn: !IsOn)) Remember();
            PublishState(immediate: true);
            return;
        }
        Log.LogWarning("Unknown cooler preset {Preset}", preset);
    }

    private async Task TurnOnAsync()
    {
        if (Preset != Manual && Curve(Preset) is not null)
        {
            await ApplyPresetAsync(Preset);
            return;
        }
        if (await WriteSpeedAsync(_lastManualSpeed > 0 ? _lastManualSpeed : Settings.DefaultManualSpeed, waitForDevice: true, verifyOn: true))
            Remember();
        PublishState(immediate: true);
    }

    private Task TurnOffAsync()
    {
        // Sending OFF to a cooler that is already off puts the Llano firmware in a half-on state
        // (fan running, lights off), so only send it when the device says it is on.
        var status = _device?.Poll();
        if (status is { IsOn: false })
            Log.LogInformation("Cooler is already off; not sending OFF");
        else if (_device?.Send(LlanoProtocol.Off) != true)
            Log.LogWarning("Cooler OFF command failed");
        IsOn = false;
        Speed = 0;
        Remember();
        PublishState(immediate: true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// ON followed by the speed, as the firmware expects. Repeated ON is harmless. Commands wait up to
    /// 10 seconds for the cooler (it disappears briefly while USB reconnects after boot or sleep) and verify
    /// that the device actually reports ON so a dropped USB report isn't mistaken for a physical button press.
    /// </summary>
    private async Task<bool> WriteSpeedAsync(int percent, bool waitForDevice = false, bool verifyOn = false)
    {
        if (percent <= 0)
        {
            await TurnOffAsync();
            return true;
        }
        if (_device is null || _shuttingDown) return false;
        var ct = _shutdownCts?.Token ?? CancellationToken.None;
        var attempts = waitForDevice ? 10 : 1;
        var device = _device;
        var ok = false;
        try
        {
            ok = await CoolerOn.EnsureAsync(
                () => !_shuttingDown && device.Send(LlanoProtocol.On),
                () => !_shuttingDown && device.Send(LlanoProtocol.Speed(percent)),
                device.Poll,
                Task.Delay,
                attempts,
                verifyOn || !IsOn,
                ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        if (ok)
        {
            IsConnected = true;
            IsOn = true;
            Speed = percent;
            _lastNonZeroSpeed = percent;
            return true;
        }

        if (!_shuttingDown && !ct.IsCancellationRequested)
        {
            Log.LogWarning("Cooler did not confirm ON at {Speed}%", percent);
            IsConnected = device.Poll() is not null;
        }
        return false;
    }

    // ── Background loop ───────────────────────────────────────────────────────

    private async Task TickAsync()
    {
        if (_shuttingDown || _suspending) return; // the cooler is off now, but has to be remembered as it was
        var status = _device?.Poll();
        IsConnected = status is not null;
        if (_pendingStartupRestore is { } pending)
        {
            if (DateTime.UtcNow > _pendingStartupUntil)
            {
                _pendingStartupRestore = null;
            }
            else if (status is not null)
            {
                _pendingStartupRestore = null;
                Log.LogInformation("Cooler connected after startup; restoring {Preset}", pending.Preset);
                await RestoreAsync(pending);
                return;
            }
        }
        if (status is { } s)
        {
            if (IsOn && !s.IsOn)
            {
                Log.LogInformation("Cooler was switched off on the device");
                IsOn = false;
                Speed = 0;
                Remember();
            }
            else if (!IsOn && s.IsOn)
            {
                Log.LogInformation("Cooler was switched on on the device");
                IsOn = true;
                Speed = s.Speed;
                Remember();
            }
            else if (IsOn && Preset == Manual && s.Speed > 0)
            {
                Speed = s.Speed;
            }
        }

        var temp = ReadTemperature();
        Temperature = temp;
        await HandleStandbyAsync(temp);
        if (IsOn && Preset != Manual && Curve(Preset) is { } curve)
        {
            if (temp is null)
            {
                // Sensors take a few seconds to open at startup and after sleep, so only warn once it persists.
                if (++_missingTemperatureTicks % 20 == 10)
                    Log.LogWarning("Cooler curve paused: no CPU temperature (sensors not responding)");
            }
            else
            {
                _missingTemperatureTicks = 0;
                _temperatures.Enqueue(temp.Value);
                while (_temperatures.Count > Math.Max(1, Settings.TemperatureSamples)) _temperatures.Dequeue();
                var average = _temperatures.Average();
                var next = curve.NextSpeed(Speed, average, Settings.HysteresisCelsius, Settings.InterpolateCurve);
                if (next != Speed)
                {
                    Log.LogInformation("Cooler curve ({Preset}): {Temp:0.0}°C → {Speed}%", Preset, average, next);
                    await WriteSpeedAsync(next);
                }
            }
        }
        // Without this, Windows freezes SensorBridge in standby before the PC has cooled down, with the cooler still on.
        // The same goes while it is off but the PC might still get hot.
        Context.Power.KeepRunningInStandby(Settings.TurnOffOnSleep && IsConnected && (IsOn || WatchingStandby()));
        PublishState();
    }

    private double? ReadTemperature()
    {
        var snap = monitor.Latest;
        var package = snap.CpuValue("package_temp");
        var coreMax = snap.CpuValue("core_temp_max");
        return Settings.TemperatureSource switch
        {
            CoolerTemperatureSource.CpuCoreMax => coreMax ?? package,
            CoolerTemperatureSource.Hottest => new[] { package, coreMax, snap.GpuValue("gpu_temp") }.Max(),
            _ => package ?? coreMax,
        };
    }

    private FanCurve? Curve(string name)
    {
        var entry = Settings.Curves.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return entry is not null && FanCurve.TryParse(entry.Points, out var curve, out _) ? curve : null;
    }

    // ── Startup, sleep and memory ─────────────────────────────────────────────

    private async Task ApplyStartupAsync()
    {
        var s = Settings;
        var memory = Context.Runtime.Read(r => r.Cooler);
        var status = _device?.Poll();
        IsConnected = status is not null;
        if (status is { } device)
        {
            IsOn = device.IsOn;
            Speed = device.IsOn ? device.Speed : 0;
            if (device.IsOn && device.Speed > 0) _lastNonZeroSpeed = device.Speed;
            Log.LogInformation("The cooler was {State} before SensorBridge started", device.IsOn ? "on" : "off");
        }

        CoolerSnapshot? wantedOn = null;
        switch (s.StartupBehavior)
        {
            case CoolerStartup.RestoreLast when memory.HasValue:
                Preset = memory.Preset;
                _lastManualSpeed = Math.Max(1, memory.ManualSpeed);
                if (memory.IsOn)
                {
                    wantedOn = new(true, memory.Preset, _lastManualSpeed);
                    await TurnOnAsync();
                }
                else if (IsOn) await TurnOffAsync();
                break;
            case CoolerStartup.TurnOff:
                if (IsOn) await TurnOffAsync();
                break;
            case CoolerStartup.StartPreset:
                wantedOn = new(true, s.StartupPreset, _lastManualSpeed);
                await ApplyPresetAsync(s.StartupPreset);
                break;
        }
        if (wantedOn is { } target && !IsOn)
        {
            _pendingStartupRestore = target;
            _pendingStartupUntil = DateTime.UtcNow.AddMinutes(2);
            Log.LogWarning("Cooler did not turn on at startup; will retry if it connects within 2 minutes");
        }
        Log.LogInformation("Cooler ready: {State}, preset {Preset}, {Speed}%", IsOn ? "on" : "off", Preset, Speed);
        PublishState(immediate: true);
    }

    /// <summary>
    /// The laptop keeps its USB ports powered when it's off, so the cooler would keep running. The remembered state is
    /// left alone, so the next start still restores it.
    /// </summary>
    private void OnShuttingDown()
    {
        if (!Settings.TurnOffOnShutdown || _device is null) return;
        // If an automation turned the cooler off right before shutdown, remember it as on for the next boot.
        var beforeShutdown = SleepRestore.StateBeforeSleep(Snapshot(), _beforeLastOff, _lastOffAt, DateTime.UtcNow);
        if (beforeShutdown.IsOn && !IsOn)
        {
            Log.LogInformation("Cooler was turned off just before shutdown; keeping {Preset} remembered for next boot", beforeShutdown.Preset);
            Context.Runtime.Update(r =>
            {
                r.Cooler.HasValue = true;
                r.Cooler.IsOn = true;
                r.Cooler.Preset = beforeShutdown.Preset;
                r.Cooler.ManualSpeed = beforeShutdown.ManualSpeed;
            });
        }
        Log.LogInformation("Turning the cooler off because the PC is shutting down");
        _shuttingDown = true; // from here on nothing turns it back on
        try { _shutdownCts?.Cancel(); } catch (ObjectDisposedException) { }
        // After whatever the loop or a command is doing right now, which could otherwise still turn it on.
        var off = Task.Run(() => RunSilentlyAsync(() =>
        {
            switch (EnsureOff())
            {
                case true: Log.LogInformation("The cooler is off"); break;
                case null: Log.LogWarning("The cooler took the OFF command but did not confirm it"); break;
                case false: Log.LogWarning("The cooler could not be turned off"); break;
            }
            return Task.CompletedTask;
        }));
        if (!off.Wait(TimeSpan.FromSeconds(3))) Log.LogWarning("Turning the cooler off took too long");
    }

    private bool? EnsureOff() => _device is { } device
        ? CoolerOff.Ensure(device.Poll, () => device.Send(LlanoProtocol.Off), () => Thread.Sleep(100))
        : false;

    /// <summary>
    /// The screen went off. If the user chose Sleep, Windows freezes SensorBridge a fraction of a second later, whatever it
    /// asks for, so the cooler has to stop now; if it keeps running instead, <see cref="HandleStandbyAsync"/> takes over.
    /// </summary>
    private void OnStandbyBegan(DateTime at)
    {
        _standbyStart.Note(at);
        if (!Settings.TurnOffOnSleep) return;
        Task.Run(() => RunSilentlyAsync(() => StopForStandbyAsync(at))).Wait(TimeSpan.FromSeconds(1));
    }

    private Task StopForStandbyAsync(DateTime since)
    {
        // It may have had to wait, and the PC may be awake again.
        if (!IsOn || _shuttingDown || _lastCommandAt > since || Context.Power.StandbySince != since) return Task.CompletedTask;
        if (_device?.Send(LlanoProtocol.Off) != true)
        {
            Log.LogWarning("Cooler OFF command failed");
            return Task.CompletedTask;
        }
        _standbyStart.Take();
        _standbySeen = since;
        _standbyTemperatures.Clear();
        _beforeStandby = Snapshot();
        IsOn = false;
        Speed = 0;
        Log.LogInformation("Turned the cooler off because the PC is going to sleep");
        return Task.CompletedTask;
    }

    /// <summary>Whether standby turned the cooler off while the PC may still turn out to need it.</summary>
    private bool WatchingStandby() => Context.Power.StandbySince is { } since && _beforeStandby is not null
        && !StandbyCooling.HasCooledDown(_standbyTemperatures, DateTime.UtcNow - since);

    /// <summary>
    /// Modern Standby, for as long as SensorBridge keeps running in it: turns the cooler back on if the PC gets hot, off again
    /// once it has cooled down, and back on when the PC wakes. Like at shutdown, the remembered state is left alone, so a
    /// start after a flat battery still restores it.
    /// </summary>
    private async Task HandleStandbyAsync(double? temperature)
    {
        if (Context.Power.StandbySince is not { } since)
        {
            // Windows may freeze SensorBridge before it gets here during standby; then this is the first it sees of it.
            if (_standbyStart.Take() is { } missed && Settings.TurnOffOnSleep)
            {
                NoteOffBeforeStandby(missed);
                _standbySeen ??= missed;
            }
            if (_standbySeen is not { } began) return;
            _standbySeen = null;
            var before = _beforeStandby;
            _beforeStandby = null;
            if (before is not { } state || IsOn) return;
            if (SleepRestore.ShouldRestore(Settings.ResumeBehavior != CoolerResume.KeepDeviceState, began, _lastCommandAt))
            {
                Log.LogInformation("Turning the cooler back on because the PC woke");
                if (Settings.ResumeBehavior == CoolerResume.StartPreset) await ApplyPresetAsync(Settings.StartupPreset);
                else await RestoreAsync(state);
            }
            else Remember();
            return;
        }

        if (!Settings.TurnOffOnSleep) return;
        if (_standbySeen != since)
        {
            _standbySeen = since;
            _standbyTemperatures.Clear();
            NoteOffBeforeStandby(_standbyStart.Take() ?? since);
        }
        if (_lastCommandAt > since)
        {
            // Someone set the cooler during standby (e.g. from Home Assistant), so leave it as they want it.
            _beforeStandby = null;
            return;
        }

        if (temperature is { } t) _standbyTemperatures.Enqueue(t);
        while (_standbyTemperatures.Count > StandbyCooling.Samples) _standbyTemperatures.Dequeue();
        switch (StandbyCooling.Decide(IsOn, _beforeStandby is not null, _standbyTemperatures, DateTime.UtcNow - since))
        {
            case StandbyAction.TurnOff when IsConnected:
                if (_device?.Send(LlanoProtocol.Off) != true)
                {
                    Log.LogWarning("Cooler OFF command failed");
                    break;
                }
                Log.LogInformation("Turned the cooler off because the PC is in standby and has cooled down");
                _beforeStandby = Snapshot();
                IsOn = false;
                Speed = 0;
                break;
            case StandbyAction.TurnOn when IsConnected && _beforeStandby is { } before:
                Log.LogInformation("Turning the cooler back on because the PC is getting hot in standby");
                _beforeStandby = null;
                await RestoreAsync(before);
                break;
        }
    }

    /// <summary>Switched off just before sleeping, e.g. by a Home Assistant sleep script: turn it back on after waking.</summary>
    private void NoteOffBeforeStandby(DateTime began)
    {
        if (!IsOn && SleepRestore.StateBeforeSleep(Snapshot(), _beforeLastOff, _lastOffAt, began) is { IsOn: true } before)
            _beforeStandby = before;
    }

    /// <summary>A sleep script switched the cooler off, but the PC stayed awake: it still needs cooling.</summary>
    private void OnSleepFailed(DateTime requestedAt) => _ = RunSilentlyAsync(async () =>
    {
        _suspending = false;
        if (IsOn || !SleepRestore.ShouldRestore(Settings.ResumeBehavior != CoolerResume.KeepDeviceState, requestedAt, _lastCommandAt)) return;
        if (SleepRestore.StateBeforeSleep(Snapshot(), _beforeLastOff, _lastOffAt, requestedAt) is not { IsOn: true } before) return;
        Log.LogInformation("Turning the cooler back on because the PC did not go to sleep");
        await RestoreAsync(before);
    });

    private Task RestoreAsync(CoolerSnapshot state)
    {
        Preset = state.Preset;
        _lastManualSpeed = state.ManualSpeed;
        return TurnOnAsync();
    }

    private void OnSuspending()
    {
        _suspending = true;
        // Standby can turn into hibernation; what counts then is the state from before standby.
        var now = _beforeStandby ?? Snapshot();
        _beforeStandby = null;
        _beforeSleep = SleepRestore.StateBeforeSleep(now, _beforeLastOff, _lastOffAt, DateTime.UtcNow);
        if (_beforeSleep != now)
            Log.LogInformation("Cooler was turned off just before sleep; it will be restored to {Preset} after the PC wakes", _beforeSleep.Value.Preset);
        if (Settings.TurnOffOnSleep && IsOn)
        {
            if (_device?.Poll() is not { IsOn: false }) _device?.Send(LlanoProtocol.Off);
            IsOn = false;
            Speed = 0;
        }
        _device?.Reset();
    }

    private void OnResumed()
    {
        _resumedAt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                // USB re-enumerates after sleep; wait up to 20 seconds for the cooler to answer.
                _device?.Reset();
                CoolerStatus? status = null;
                for (var i = 0; i < 20 && status is null && !Stopping.IsCancellationRequested; i++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    status = _device?.Poll();
                }

                await RunCommandAsync("Cooler resume", async () =>
                {
                    status = _device?.Poll() ?? status;
                    IsConnected = status is not null;
                    if (status is { } s)
                    {
                        IsOn = s.IsOn;
                        Speed = s.IsOn ? s.Speed : 0;
                    }

                    var behavior = Settings.ResumeBehavior;
                    var before = _beforeSleep;
                    _beforeSleep = null;
                    if (!SleepRestore.ShouldRestore(behavior != CoolerResume.KeepDeviceState, _resumedAt, _lastCommandAt))
                    {
                        if (behavior != CoolerResume.KeepDeviceState) Log.LogInformation("Cooler: not applying the after-wake setting because a newer command arrived after waking");
                    }
                    else if (behavior == CoolerResume.StartPreset)
                    {
                        await ApplyPresetAsync(Settings.StartupPreset);
                    }
                    else if (before is { } saved)
                    {
                        Preset = saved.Preset;
                        _lastManualSpeed = saved.ManualSpeed;
                        if (saved.IsOn) await TurnOnAsync();
                        else if (IsOn) await TurnOffAsync();
                    }
                    Log.LogInformation("Cooler after resume: {State}, preset {Preset}{Connected}", IsOn ? "on" : "off", Preset,
                        IsConnected ? "" : " (cooler not connected)");
                    PublishState(immediate: true);
                });
            }
            finally
            {
                _suspending = false;
            }
        });
    }

    private void Remember() => Context.Runtime.Update(r =>
    {
        r.Cooler.HasValue = true;
        r.Cooler.IsOn = IsOn;
        r.Cooler.Preset = Preset;
        r.Cooler.ManualSpeed = _lastManualSpeed;
    });

    private void PublishState(bool immediate = false)
    {
        Publish("control/cooler/state", IsOn, immediate);
        // While off, report the last speed so the Home Assistant slider keeps its position.
        var reported = IsOn ? Speed : _lastNonZeroSpeed > 0 ? _lastNonZeroSpeed : Speed;
        Publish("control/cooler/speed/state", reported.ToString(), immediate);
        Publish("control/cooler/preset/state", Preset, immediate);
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new FanEntity("cooler", "Laptop Cooler")
        {
            CommandTopic = "control/cooler/set",
            StateTopic = "control/cooler/state",
            PercentageCommandTopic = "control/cooler/speed/set",
            PercentageStateTopic = "control/cooler/speed/state",
            PresetCommandTopic = "control/cooler/preset/set",
            PresetStateTopic = "control/cooler/preset/state",
            PresetModes = [Manual, .. Settings.Curves.Select(c => c.Name)],
            OnPower = SetPowerAsync,
            OnPercentage = SetSpeedAsync,
            OnPreset = SetPresetAsync,
            Icon = "mdi:fan",
        };
    }
}
