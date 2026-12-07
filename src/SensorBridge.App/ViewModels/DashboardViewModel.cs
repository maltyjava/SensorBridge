using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

public sealed partial class SensorTile(string label, string unit, Func<HardwareSnapshot, double?> read) : ObservableObject
{
    public string Label { get; } = label;
    public string Unit { get; } = unit;

    [ObservableProperty] public partial string Value { get; private set; } = "—";

    public void Update(HardwareSnapshot snapshot) =>
        Value = read(snapshot) is { } v ? $"{v:0.#}" : "—";
}

public sealed partial class OutputToggle(string name, Func<bool, Task> change) : ObservableObject
{
    private bool _syncing;

    public string Name { get; } = name;

    [ObservableProperty] public partial bool IsOn { get; set; }

    public void Sync(bool on)
    {
        _syncing = true;
        IsOn = on;
        _syncing = false;
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!_syncing) Ui.Fire(() => change(value), $"Display {Name}");
    }
}

/// <summary>
/// The dashboard: live sensor values and the same controls as Home Assistant. Controls are two-way:
/// changes made elsewhere (Home Assistant, tray, the desktop) are reflected here and vice versa.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly Debouncer _volume = new(TimeSpan.FromMilliseconds(250));
    private readonly Debouncer _speed = new(TimeSpan.FromMilliseconds(400));
    private readonly Debouncer _pl1 = new(TimeSpan.FromMilliseconds(800));
    private readonly Debouncer _pl2 = new(TimeSpan.FromMilliseconds(800));
    private int _syncing;

    public DashboardViewModel(FeatureHost host, MqttConnection mqtt, HomeAssistantBridge bridge, SettingsStore settings, HardwareAccessViewModel access)
    {
        _settings = settings;
        Access = access;
        settings.Changed += (_, _) => _ = access.RecheckAsync();
        Mqtt = mqtt;
        Bridge = bridge;
        Hardware = host.Get<HardwareFeature>();
        Displays = host.Get<DisplayFeature>();
        Audio = host.Get<AudioFeature>();
        Power = host.Get<PowerProfileFeature>();
        Cooler = host.Get<CoolerFeature>();
        Away = host.Get<AwayModeFeature>();
        Sqm = host.Get<SqmFeature>();
        Pc = host.Get<PcPowerFeature>();
        Media = host.Get<MediaFeature>();
        Idle = host.Get<IdleFeature>();
        Streaming = host.Get<StreamingFeature>();

        Tiles =
        [
            new("CPU temperature", "°C", s => s.CpuValue("package_temp") ?? s.CpuValue("core_temp_max")),
            new("CPU load", "%", s => s.CpuValue("cpu_load")),
            new("CPU power", "W", s => s.CpuValue("cpu_power")),
            new("GPU temperature", "°C", s => s.GpuValue("gpu_temp")),
            new("GPU load", "%", s => s.GpuValue("gpu_load")),
            new("GPU power", "W", s => s.GpuValue("gpu_power_w")),
            new("VRAM used", "%", s => s.GpuValue("gpu_mem_used_pct")),
            new("iGPU load", "%", s => s.GpuValue("igpu_load")),
            new("iGPU power", "W", s => s.GpuValue("igpu_power_w")),
            new("RAM used", "%", s => s.CpuValue("ram_used_pct")),
            new("NVMe 1", "°C", s => s.CpuValue("nvme_1_temp")),
            new("NVMe 2", "°C", s => s.CpuValue("nvme_2_temp")),
        ];

        Watch(Hardware, nameof(HardwareFeature.Snapshot), () => { foreach (var t in Tiles) t.Update(Hardware.Snapshot); });
        Watch(Displays, nameof(DisplayFeature.ActiveDisplay), () => Sync(() => SelectedDisplay = Displays.ActiveDisplay));
        Watch(Displays, nameof(DisplayFeature.OutputStates), SyncOutputs);
        Watch(Audio, nameof(AudioFeature.CurrentSink), () => Sync(() => SelectedSink = Audio.CurrentSink));
        Watch(Audio, nameof(AudioFeature.Volume), () => Sync(() => Volume = Audio.Volume));
        Watch(Audio, nameof(AudioFeature.Muted), () => Sync(() => Muted = Audio.Muted));
        Watch(Power, nameof(PowerProfileFeature.CurrentProfile), () => Sync(() => SelectedProfile = Power.CurrentProfile));
        Watch(Power, nameof(PowerProfileFeature.GpuPower), () => Sync(() => SelectedGpuPower = Power.GpuPower == "" ? null : Power.GpuPower));
        Watch(Power, nameof(PowerProfileFeature.GpuFollowsMode), () => Sync(() => GpuFollowsMode = Power.GpuFollowsMode));
        Watch(Power, nameof(PowerProfileFeature.CpuLimitOn), () => Sync(() => CpuLimitOn = Power.CpuLimitOn));
        Watch(Power, nameof(PowerProfileFeature.CpuPl1), () => Sync(() => CpuPl1 = Power.CpuPl1));
        Watch(Power, nameof(PowerProfileFeature.CpuPl2), () => Sync(() => CpuPl2 = Power.CpuPl2));
        Watch(Cooler, nameof(CoolerFeature.IsOn), () => Sync(() => CoolerOn = Cooler.IsOn));
        Watch(Cooler, nameof(CoolerFeature.Preset), () => Sync(() => CoolerPreset = Cooler.Preset));
        Watch(Cooler, nameof(CoolerFeature.Speed), () => Sync(() => { if (Cooler.Speed > 0) CoolerSpeed = Cooler.Speed; }));
        Watch(Away, nameof(AwayModeFeature.IsOn), () => Sync(() => AwayOn = Away.IsOn));
        Watch(Sqm, nameof(SqmFeature.IsOn), () => Sync(() => SqmOn = Sqm.IsOn == true));
        Watch(mqtt, nameof(MqttConnection.State), () => OnPropertyChanged(nameof(ConnectionText)));
        Watch(mqtt, nameof(MqttConnection.StatusText), () => OnPropertyChanged(nameof(ConnectionText)));
        Watch(bridge, nameof(HomeAssistantBridge.InPowerTransition), () => OnPropertyChanged(nameof(ConnectionText)));
        settings.Changed += (_, _) => Ui.Post(() => OnPropertyChanged(nameof(DeviceName)));
    }

    public MqttConnection Mqtt { get; }
    public HardwareAccessViewModel Access { get; }
    public HomeAssistantBridge Bridge { get; }
    public HardwareFeature Hardware { get; }
    public DisplayFeature Displays { get; }
    public AudioFeature Audio { get; }
    public PowerProfileFeature Power { get; }
    public CoolerFeature Cooler { get; }
    public AwayModeFeature Away { get; }
    public SqmFeature Sqm { get; }
    public PcPowerFeature Pc { get; }
    public MediaFeature Media { get; }
    public IdleFeature Idle { get; }
    public StreamingFeature Streaming { get; }

    public IReadOnlyList<SensorTile> Tiles { get; }
    public ObservableCollection<OutputToggle> Outputs { get; } = [];

    public string DeviceName => _settings.Current.Mqtt.DeviceName;

    public string ConnectionText => Bridge.InPowerTransition ? "Offline for sleep/shutdown" : Mqtt.StatusText;

    [ObservableProperty] public partial string? SelectedDisplay { get; set; }
    [ObservableProperty] public partial string? SelectedSink { get; set; }
    [ObservableProperty] public partial double Volume { get; set; }
    [ObservableProperty] public partial bool Muted { get; set; }
    [ObservableProperty] public partial string? SelectedProfile { get; set; }
    [ObservableProperty] public partial string? SelectedGpuPower { get; set; }
    [ObservableProperty] public partial bool GpuFollowsMode { get; set; }
    [ObservableProperty] public partial bool CpuLimitOn { get; set; }
    [ObservableProperty] public partial decimal? CpuPl1 { get; set; }
    [ObservableProperty] public partial decimal? CpuPl2 { get; set; }
    [ObservableProperty] public partial bool CoolerOn { get; set; }
    [ObservableProperty] public partial string? CoolerPreset { get; set; }
    [ObservableProperty] public partial double CoolerSpeed { get; set; } = 30;
    [ObservableProperty] public partial bool AwayOn { get; set; }
    [ObservableProperty] public partial bool SqmOn { get; set; }

    private bool FromUser => _syncing == 0;

    partial void OnSelectedDisplayChanged(string? value)
    {
        if (FromUser && value is not null && value != Displays.ActiveDisplay) Ui.Fire(() => Displays.SelectAsync(value), "Display switch");
    }

    partial void OnSelectedSinkChanged(string? value)
    {
        if (FromUser && value is not null && value != Audio.CurrentSink) Ui.Fire(() => Audio.SelectAsync(value), "Audio switch");
    }

    partial void OnVolumeChanged(double value)
    {
        if (FromUser) _volume.Run(() => Audio.SetVolumeAsync((int)Math.Round(value)), "Volume");
    }

    partial void OnMutedChanged(bool value)
    {
        if (FromUser && value != Audio.Muted) Ui.Fire(() => Audio.SetMuteAsync(value), "Mute");
    }

    partial void OnSelectedProfileChanged(string? value)
    {
        if (FromUser && value is not null && value != Power.CurrentProfile) Ui.Fire(() => Power.SelectAsync(value), "Power mode");
    }

    partial void OnSelectedGpuPowerChanged(string? value)
    {
        if (FromUser && value is not null && value != Power.GpuPower) Ui.Fire(() => Power.SetGpuPowerAsync(value), "GPU power");
    }

    partial void OnGpuFollowsModeChanged(bool value)
    {
        if (FromUser && value != Power.GpuFollowsMode) Ui.Fire(() => Power.SetGpuFollowsModeAsync(value), "GPU power follows the power mode");
    }

    partial void OnCpuLimitOnChanged(bool value)
    {
        if (FromUser && value != Power.CpuLimitOn) Ui.Fire(() => Power.SetCpuLimitAsync(value), "CPU power limit");
    }

    partial void OnCpuPl1Changed(decimal? value)
    {
        if (FromUser && value is { } v && (int)v != Power.CpuPl1) _pl1.Run(() => Power.SetCpuWattsAsync((int)v, null), "CPU PL1");
    }

    partial void OnCpuPl2Changed(decimal? value)
    {
        if (FromUser && value is { } v && (int)v != Power.CpuPl2) _pl2.Run(() => Power.SetCpuWattsAsync(null, (int)v), "CPU PL2");
    }

    partial void OnCoolerOnChanged(bool value)
    {
        if (FromUser && value != Cooler.IsOn) Ui.Fire(() => Cooler.SetPowerAsync(value), "Cooler power");
    }

    partial void OnCoolerPresetChanged(string? value)
    {
        if (FromUser && value is not null && value != Cooler.Preset) Ui.Fire(() => Cooler.SetPresetAsync(value), "Cooler preset");
    }

    partial void OnCoolerSpeedChanged(double value)
    {
        if (FromUser) _speed.Run(() => Cooler.SetSpeedAsync((int)Math.Round(value)), "Cooler speed");
    }

    partial void OnAwayOnChanged(bool value)
    {
        if (FromUser && value != Away.IsOn) Ui.Fire(() => Away.SetAsync(value), "Away mode");
    }

    partial void OnSqmOnChanged(bool value)
    {
        if (FromUser && value != (Sqm.IsOn == true)) Ui.Fire(() => Sqm.SetAsync(value), "SQM");
    }

    [RelayCommand] private void Lock() => Ui.Fire(Pc.LockAsync, "Lock");
    [RelayCommand] private void Sleep() => Ui.Fire(Pc.SleepAsync, "Sleep");
    [RelayCommand] private void Hibernate() => Ui.Fire(Pc.HibernateAsync, "Hibernate");
    [RelayCommand] private void CancelShutdown() => Ui.Fire(Pc.CancelShutdownAsync, "Cancel shutdown");

    [RelayCommand]
    private async Task Restart()
    {
        if (await Ui.ConfirmAsync("Restart PC", $"Restart in {_settings.Current.PcPower.RestartDelaySeconds} seconds?", "Restart"))
            Ui.Fire(Pc.RestartAsync, "Restart");
    }

    [RelayCommand]
    private async Task Shutdown()
    {
        if (await Ui.ConfirmAsync("Shut down PC", $"Shut down in {_settings.Current.PcPower.ShutdownDelaySeconds} seconds?", "Shut down"))
            Ui.Fire(Pc.ShutdownAsync, "Shutdown");
    }

    private void SyncOutputs()
    {
        Ui.Post(() =>
        {
            var states = Displays.OutputStates;
            if (Outputs.Select(o => o.Name).SequenceEqual(states.Keys))
            {
                foreach (var output in Outputs) output.Sync(states[output.Name]);
                return;
            }
            Outputs.Clear();
            foreach (var (name, on) in states)
            {
                var toggle = new OutputToggle(name, value => Displays.SetOutputAsync(name, value));
                toggle.Sync(on);
                Outputs.Add(toggle);
            }
        });
    }

    /// <summary>Applies a model change to the UI without treating it as a user action.</summary>
    private void Sync(Action apply) => Ui.Post(() =>
    {
        _syncing++;
        try { apply(); }
        finally { _syncing--; }
    });

    private static void Watch(INotifyPropertyChanged source, string property, Action onChange)
    {
        source.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == property) Ui.Post(onChange);
        };
        Ui.Post(onChange);
    }
}
