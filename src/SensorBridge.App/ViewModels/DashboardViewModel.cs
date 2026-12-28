using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.App.Views;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

/// <summary>Accent colours for the kinds of sensor, used by tiles and graphs.</summary>
public static class SensorColors
{
    public static readonly IBrush Temperature = new SolidColorBrush(Color.Parse("#F97316"));
    public static readonly IBrush Load = new SolidColorBrush(Color.Parse("#3B82F6"));
    public static readonly IBrush Power = new SolidColorBrush(Color.Parse("#A855F7"));
    public static readonly IBrush Memory = new SolidColorBrush(Color.Parse("#14B8A6"));
    public static readonly IBrush Other = new SolidColorBrush(Color.Parse("#64748B"));

    public static IBrush ForUnit(string unit) => unit switch
    {
        "°C" => Temperature,
        "W" => Power,
        "%" => Load,
        _ => Other,
    };
}

/// <summary>
/// One sensor on the dashboard: its value, min/average/max since the last reset and a graph of the last hour.
/// </summary>
public sealed partial class SensorTile(string label, string group, string unit, IBrush accent, Func<HardwareSnapshot, double?> read, Action<SensorTile> expandedChanged)
    : ObservableObject
{
    public string Label { get; } = label;
    public string Group { get; } = group;
    public string Unit { get; } = unit;
    public IBrush Accent { get; } = accent;
    public SensorHistory History { get; } = new(TimeSpan.FromHours(1));
    public double FixedMax => Unit == "%" ? 100 : double.NaN;

    [ObservableProperty] public partial string Value { get; private set; } = "—";
    [ObservableProperty] public partial string Stats { get; private set; } = "";
    [ObservableProperty] public partial int Revision { get; private set; }
    [ObservableProperty] public partial bool HasData { get; private set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public void Update(HardwareSnapshot snapshot)
    {
        if (snapshot.Timestamp == DateTime.MinValue) return;
        var v = read(snapshot);
        History.Add(DateTime.Now, v);
        Value = v is { } x ? Format(x) : "—";
        if (v is not null) HasData = true;
        ShowStats();
    }

    public void ResetStats()
    {
        History.ResetStats();
        ShowStats();
    }

    private void ShowStats()
    {
        Stats = History.Min is { } min ? $"Min {Format(min)}   Avg {Format(History.Average!.Value)}   Max {Format(History.Max!.Value)}" : "";
        Revision = History.Revision;
    }

    internal static string Format(double v) => Math.Abs(v) >= 100 ? $"{v:0}" : $"{v:0.#}";

    [RelayCommand] private void ToggleExpanded() => IsExpanded = !IsExpanded;

    partial void OnIsExpandedChanged(bool value) => expandedChanged(this);
}

/// <summary>
/// A tile in a picker (a display, audio output, power mode…). <see cref="IsSelected"/> follows the real state;
/// clicking runs the action.
/// </summary>
public sealed partial class ChoiceTile(string key, string label, string icon, Func<ChoiceTile, Task> click) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Icon { get; } = icon;
    public string? ToolTip { get; init; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand] private void Click() => Ui.Fire(() => click(this), Label);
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
    private readonly Debouncer _laptopFanSpeed = new(TimeSpan.FromMilliseconds(400));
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
        LaptopFans = host.Get<LaptopFansFeature>();
        Cooler = host.Get<CoolerFeature>();
        Away = host.Get<AwayModeFeature>();
        KeepAwake = host.Get<KeepAwakeFeature>();
        Sqm = host.Get<SqmFeature>();
        Pc = host.Get<PcPowerFeature>();
        Media = host.Get<MediaFeature>();
        Idle = host.Get<IdleFeature>();
        Streaming = host.Get<StreamingFeature>();

        SensorTile Tile(string label, string group, string unit, IBrush accent, Func<HardwareSnapshot, double?> read) =>
            new(label, group, unit, accent, read, OnTileExpanded);
        Tiles =
        [
            Tile("CPU temperature", "CPU", "°C", SensorColors.Temperature, s => s.CpuValue("package_temp") ?? s.CpuValue("core_temp_max")),
            Tile("CPU load", "CPU", "%", SensorColors.Load, s => s.CpuValue("cpu_load")),
            Tile("CPU power", "CPU", "W", SensorColors.Power, s => s.CpuValue("cpu_power")),
            Tile("GPU temperature", "GPU", "°C", SensorColors.Temperature, s => s.GpuValue("gpu_temp")),
            Tile("GPU load", "GPU", "%", SensorColors.Load, s => s.GpuValue("gpu_load")),
            Tile("GPU power", "GPU", "W", SensorColors.Power, s => s.GpuValue("gpu_power_w")),
            Tile("VRAM used", "GPU", "%", SensorColors.Memory, s => s.GpuValue("gpu_mem_used_pct")),
            Tile("iGPU load", "iGPU", "%", SensorColors.Load, s => s.GpuValue("igpu_load")),
            Tile("iGPU power", "iGPU", "W", SensorColors.Power, s => s.GpuValue("igpu_power_w")),
            Tile("RAM used", "System", "%", SensorColors.Memory, s => s.CpuValue("ram_used_pct")),
            Tile("NVMe 1", "System", "°C", SensorColors.Temperature, s => s.CpuValue("nvme_1_temp")),
            Tile("NVMe 2", "System", "°C", SensorColors.Temperature, s => s.CpuValue("nvme_2_temp")),
        ];
        GraphRanges =
        [
            Range("1m", TimeSpan.FromMinutes(1)), Range("5m", TimeSpan.FromMinutes(5)),
            Range("15m", TimeSpan.FromMinutes(15)), Range("1h", TimeSpan.FromHours(1)),
        ];
        GraphRanges[1].IsSelected = true;

        Watch(Hardware, nameof(HardwareFeature.Snapshot), () =>
        {
            foreach (var t in Tiles) t.Update(Hardware.Snapshot);
            SyncVisibleTiles();
        });
        Watch(Displays, nameof(DisplayFeature.OutputStates), SyncDisplays);
        Watch(Displays, nameof(DisplayFeature.MultipleMode), () => Sync(() => MultipleDisplays = Displays.MultipleMode));
        Watch(Audio, nameof(AudioFeature.SinkNames), SyncSinks);
        Watch(Audio, nameof(AudioFeature.CurrentSink), SyncSinks);
        Watch(Audio, nameof(AudioFeature.Volume), () => Sync(() => Volume = Audio.Volume));
        Watch(Audio, nameof(AudioFeature.Muted), () => Sync(() => Muted = Audio.Muted));
        Watch(Power, nameof(PowerProfileFeature.ProfileNames), SyncProfiles);
        Watch(Power, nameof(PowerProfileFeature.CurrentProfile), SyncProfiles);
        Watch(Power, nameof(PowerProfileFeature.GpuPower), SyncGpu);
        Watch(Power, nameof(PowerProfileFeature.GpuFollowsMode), () => Sync(() => GpuFollowsMode = Power.GpuFollowsMode));
        Watch(Power, nameof(PowerProfileFeature.CpuLimitOn), () => Sync(() => CpuLimitOn = Power.CpuLimitOn));
        Watch(Power, nameof(PowerProfileFeature.CpuPl1), () => Sync(() => CpuPl1 = Power.CpuPl1));
        Watch(Power, nameof(PowerProfileFeature.CpuPl2), () => Sync(() => CpuPl2 = Power.CpuPl2));
        Watch(LaptopFans, nameof(LaptopFansFeature.PresetNames), SyncLaptopFans);
        Watch(LaptopFans, nameof(LaptopFansFeature.Preset), SyncLaptopFans);
        Watch(LaptopFans, nameof(LaptopFansFeature.Speed), () => Sync(() => LaptopFanSpeed = LaptopFans.Speed));
        Watch(LaptopFans, nameof(LaptopFansFeature.HasFans), () => OnPropertyChanged(nameof(ShowLaptopFans)));
        Watch(LaptopFans, nameof(IFeature.State), () => OnPropertyChanged(nameof(ShowLaptopFans)));
        Watch(Cooler, nameof(CoolerFeature.PresetNames), SyncCooler);
        Watch(Cooler, nameof(CoolerFeature.Preset), SyncCooler);
        Watch(Cooler, nameof(CoolerFeature.IsOn), () => Sync(() => CoolerOn = Cooler.IsOn));
        Watch(Cooler, nameof(CoolerFeature.Speed), () => Sync(() => { if (Cooler.Speed > 0) CoolerSpeed = Cooler.Speed; }));
        Watch(Away, nameof(AwayModeFeature.IsOn), () => Sync(() => AwayOn = Away.IsOn));
        Watch(KeepAwake, nameof(KeepAwakeFeature.IsOn), () => Sync(() => KeepAwakeOn = KeepAwake.IsOn));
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
    public LaptopFansFeature LaptopFans { get; }
    public CoolerFeature Cooler { get; }
    public AwayModeFeature Away { get; }
    public KeepAwakeFeature KeepAwake { get; }
    public SqmFeature Sqm { get; }
    public PcPowerFeature Pc { get; }
    public MediaFeature Media { get; }
    public IdleFeature Idle { get; }
    public StreamingFeature Streaming { get; }

    public IReadOnlyList<SensorTile> Tiles { get; }
    /// <summary>Visible sensor tiles in their original order, so grid panels never leave empty cells for hidden sensors.</summary>
    public ObservableCollection<SensorTile> VisibleTiles { get; } = [];
    /// <summary>Tiles whose graph is open, in the order they were opened.</summary>
    public ObservableCollection<SensorTile> ExpandedTiles { get; } = [];
    public IReadOnlyList<ChoiceTile> GraphRanges { get; }
    [ObservableProperty] public partial TimeSpan GraphWindow { get; private set; } = TimeSpan.FromMinutes(5);
    public bool HasExpanded => ExpandedTiles.Count > 0;

    public ObservableCollection<ChoiceTile> DisplayTiles { get; } = [];
    public ObservableCollection<ChoiceTile> SinkTiles { get; } = [];
    public ObservableCollection<ChoiceTile> ProfileTiles { get; } = [];
    public ObservableCollection<ChoiceTile> GpuTiles { get; } = [];
    public ObservableCollection<ChoiceTile> LaptopFanTiles { get; } = [];
    public ObservableCollection<ChoiceTile> CoolerTiles { get; } = [];

    public string DeviceName => _settings.Current.Mqtt.DeviceName;

    public bool ShowLaptopFans => LaptopFans.IsRunning && LaptopFans.HasFans;
    public bool HasDisplayTiles => DisplayTiles.Count > 0;
    public bool HasSinkTiles => SinkTiles.Count > 0;

    public string ConnectionText => Bridge.InPowerTransition ? "Offline for sleep/shutdown" : Mqtt.StatusText;

    [ObservableProperty] public partial bool MultipleDisplays { get; set; }
    [ObservableProperty] public partial double Volume { get; set; }
    [ObservableProperty] public partial bool Muted { get; set; }
    [ObservableProperty] public partial bool GpuFollowsMode { get; set; }
    [ObservableProperty] public partial bool CpuLimitOn { get; set; }
    [ObservableProperty] public partial decimal? CpuPl1 { get; set; }
    [ObservableProperty] public partial decimal? CpuPl2 { get; set; }
    [ObservableProperty] public partial bool CoolerOn { get; set; }
    [ObservableProperty] public partial double CoolerSpeed { get; set; } = 30;
    [ObservableProperty] public partial double LaptopFanSpeed { get; set; } = 60;
    [ObservableProperty] public partial bool AwayOn { get; set; }
    [ObservableProperty] public partial bool KeepAwakeOn { get; set; }
    [ObservableProperty] public partial bool SqmOn { get; set; }

    private bool FromUser => _syncing == 0;

    // ---- Sensors

    private ChoiceTile Range(string label, TimeSpan window) => new(label, label, "", tile =>
    {
        Ui.Post(() =>
        {
            foreach (var r in GraphRanges) r.IsSelected = r == tile;
            GraphWindow = window;
        });
        return Task.CompletedTask;
    });

    private void OnTileExpanded(SensorTile tile)
    {
        if (tile.IsExpanded && !ExpandedTiles.Contains(tile)) ExpandedTiles.Add(tile);
        else if (!tile.IsExpanded) ExpandedTiles.Remove(tile);
        OnPropertyChanged(nameof(HasExpanded));
    }

    [RelayCommand]
    private void ResetStats()
    {
        foreach (var t in Tiles) t.ResetStats();
    }

    // ---- Pickers

    /// <summary>Rebuilds <paramref name="tiles"/> if the names changed, then marks the selected ones.</summary>
    private static void SyncTiles(ObservableCollection<ChoiceTile> tiles, IReadOnlyList<string> names, Func<string, ChoiceTile> make, Func<string, bool> selected)
    {
        if (!tiles.Select(t => t.Key).SequenceEqual(names))
        {
            tiles.Clear();
            foreach (var name in names) tiles.Add(make(name));
        }
        foreach (var t in tiles) t.IsSelected = selected(t.Key);
    }

    /// <summary>Shows the click straight away in a pick-one group; the real state follows (and corrects it if it failed).</summary>
    private static void SelectOnly(IEnumerable<ChoiceTile> tiles, ChoiceTile chosen) => Ui.Post(() =>
    {
        foreach (var t in tiles) t.IsSelected = t == chosen;
    });

    private void SyncVisibleTiles()
    {
        for (var i = 0; i < Tiles.Count; i++)
        {
            var tile = Tiles[i];
            if (!tile.HasData || VisibleTiles.Contains(tile)) continue;
            var insertAt = 0;
            for (var j = 0; j < i; j++)
                if (VisibleTiles.Contains(Tiles[j])) insertAt++;
            VisibleTiles.Insert(insertAt, tile);
        }
    }

    [RelayCommand]
    private void ConfigureDisplays() => App.Current.ShowPage("displays");

    private void SyncDisplays()
    {
        var states = Displays.OutputStates;
        SyncTiles(DisplayTiles, states.Keys.ToList(),
            name => new ChoiceTile(name, name, Icons.ForDisplay(name), tile =>
            {
                if (Displays.MultipleMode) return Displays.SetOutputAsync(tile.Key, !tile.IsSelected);
                SelectOnly(DisplayTiles, tile);
                return Displays.SelectAsync(tile.Key);
            }),
            name => states.GetValueOrDefault(name));
        OnPropertyChanged(nameof(HasDisplayTiles));
    }

    private void SyncSinks()
    {
        SyncTiles(SinkTiles, Audio.SinkNames,
            name => new ChoiceTile(name, name, Icons.ForAudio(name), tile =>
            {
                SelectOnly(SinkTiles, tile);
                return Audio.SelectAsync(tile.Key);
            }),
            name => name == Audio.CurrentSink);
        OnPropertyChanged(nameof(HasSinkTiles));
    }

    private void SyncProfiles() => SyncTiles(ProfileTiles, Power.ProfileNames,
        name => new ChoiceTile(name, name, ProfileIcon(name), tile =>
        {
            SelectOnly(ProfileTiles, tile);
            return Power.SelectAsync(tile.Key);
        }),
        name => name == Power.CurrentProfile);

    private string ProfileIcon(string name)
    {
        var guid = _settings.Current.PowerProfiles.Profiles.FirstOrDefault(p => p.Name == name)?.Guid;
        return ProfileIconFor(name, guid);
    }

    public static string ProfileIconFor(string name, string? guid)
    {
        var resolved = string.IsNullOrWhiteSpace(guid) ? "" : PowerProfiles.Resolve(guid);
        if (resolved.Equals("performance", StringComparison.OrdinalIgnoreCase)
            || resolved.StartsWith("ded574b5", StringComparison.OrdinalIgnoreCase)
            || name.Contains("perf", StringComparison.OrdinalIgnoreCase)
            || name.Contains("turbo", StringComparison.OrdinalIgnoreCase)
            || name.Contains("max", StringComparison.OrdinalIgnoreCase))
            return "performance";

        if (resolved.Equals("power-saver", StringComparison.OrdinalIgnoreCase)
            || resolved.StartsWith("961cc777", StringComparison.OrdinalIgnoreCase)
            || name.Contains("eco", StringComparison.OrdinalIgnoreCase)
            || name.Contains("saver", StringComparison.OrdinalIgnoreCase)
            || name.Contains("quiet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("silent", StringComparison.OrdinalIgnoreCase))
            return "eco";

        return "balanced";
    }

    private void SyncGpu() => SyncTiles(GpuTiles, Power.GpuPowerLevels,
        level => new ChoiceTile(level, level switch
            {
                OmenMon.BasePower => "Base",
                OmenMon.ExtraPower => "Extra",
                _ => "Boost",
            },
            level switch
            {
                OmenMon.BasePower => "level1",
                OmenMon.ExtraPower => "level2",
                _ => "level3",
            },
            tile =>
            {
                SelectOnly(GpuTiles, tile);
                return Power.SetGpuPowerAsync(tile.Key);
            })
        { ToolTip = level + (level == OmenMon.BasePower ? " (lowest)" : level == OmenMon.ExtraPower ? " (custom TGP)" : " (custom TGP and Dynamic Boost)") },
        level => level == Power.GpuPower);

    private void SyncLaptopFans() => SyncTiles(LaptopFanTiles, LaptopFans.PresetNames,
        name => new ChoiceTile(name, name, name == LaptopFansFeature.Manual ? "manual" : name == LaptopFansFeature.Max ? "performance" : "fan", tile =>
        {
            SelectOnly(LaptopFanTiles, tile);
            return LaptopFans.SetPresetAsync(tile.Key);
        }),
        name => name == LaptopFans.Preset);

    private void SyncCooler() => SyncTiles(CoolerTiles, Cooler.PresetNames,
        name => new ChoiceTile(name, name, name == CoolerFeature.Manual ? "manual" : "fan", tile =>
        {
            SelectOnly(CoolerTiles, tile);
            return Cooler.SetPresetAsync(tile.Key);
        }),
        name => name == Cooler.Preset);

    partial void OnMultipleDisplaysChanged(bool value)
    {
        if (FromUser && value != Displays.MultipleMode) Ui.Fire(() => Displays.SetMultipleModeAsync(value), "Multiple displays");
    }

    partial void OnVolumeChanged(double value)
    {
        if (FromUser) _volume.Run(() => Audio.SetVolumeAsync((int)Math.Round(value)), "Volume");
    }

    partial void OnMutedChanged(bool value)
    {
        OnPropertyChanged(nameof(MuteIcon));
        if (FromUser && value != Audio.Muted) Ui.Fire(() => Audio.SetMuteAsync(value), "Mute");
    }

    [RelayCommand] private void ToggleMute() => Muted = !Muted;

    public string MuteIcon => Muted ? "mute" : "speaker";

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

    partial void OnCoolerSpeedChanged(double value)
    {
        if (FromUser) _speed.Run(() => Cooler.SetSpeedAsync((int)Math.Round(value)), "Cooler speed");
    }

    partial void OnLaptopFanSpeedChanged(double value)
    {
        if (FromUser) _laptopFanSpeed.Run(() => LaptopFans.SetSpeedAsync((int)Math.Round(value)), "Built-in fan speed");
    }

    partial void OnAwayOnChanged(bool value)
    {
        if (FromUser && value != Away.IsOn) Ui.Fire(() => Away.SetAsync(value), "Away mode");
    }

    partial void OnKeepAwakeOnChanged(bool value)
    {
        if (FromUser && value != KeepAwake.IsOn) Ui.Fire(() => KeepAwake.SetAsync(value), "Keep awake");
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
