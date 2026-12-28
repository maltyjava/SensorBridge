using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.App.Services;
using SensorBridge.Core;
using SensorBridge.Core.Audio;
using SensorBridge.Core.Displays;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

public interface IPageViewModel
{
    void OnNavigatedTo();
    void OnNavigatedFrom();
}

/// <summary>A settings page: which part of <see cref="AppSettings"/> it edits and any extra tools shown under it.</summary>
public sealed record SettingsSection(string Key, string Title, string Description, Func<AppSettings, object> Select);

public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly SettingsStore _store;
    private readonly ChoiceProvider _choices;
    private AppSettings _draft;
    /// <summary>Saves a moment after the last change, so typing doesn't save (and reconnect MQTT) on every key.</summary>
    private readonly Avalonia.Threading.DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _saving;

    public SettingsViewModel(SettingsStore store, MqttConnection mqtt, HomeAssistantBridge bridge, DisplayService displays, AudioService audio, AutostartService autostart, UpdateService updates)
    {
        _store = store;
        _draft = store.CloneCurrent();
        _choices = new ChoiceProvider(() => _draft);
        Sections =
        [
            new("General", "General", "Startup, appearance and logging.", s => s.General),
            new("Mqtt", "MQTT & Home Assistant", "Broker connection and how this PC appears in Home Assistant.", s => s.Mqtt),
            new("Updates", "Updates", "Automatic updates from GitHub Releases.", s => s.Updates),
            new("hardware", "Hardware sensors", "CPU, GPU, iGPU, memory and NVMe sensors. Pick extra sensors on the Sensors page.", s => s.Hardware),
            new("displays", "Displays", "Monitors you can switch between, and the audio output to use with each.", s => s.Displays),
            new("audio", "Audio", "Named playback devices for Home Assistant and the tray.", s => s.Audio),
            new("media", "Media", "How 'Media Playing' is detected.", s => s.Media),
            new("idle", "Idle detection", "When you count as active.", s => s.Idle),
            new("powerprofile", "Power mode", "Power modes offered in Home Assistant.", s => s.PowerProfiles),
            .. OperatingSystem.IsWindows()
                ? Array.Empty<SettingsSection>()
                : [new SettingsSection("laptopfans", "Built-in fans", "Built-in laptop fan curves and startup mode (Linux hwmon PWM).", s => s.LaptopFans)],
            new("pcpower", "PC power", "Sleep, hibernate, restart and shutdown behaviour.", s => s.PcPower),
            new("keepawake", "Keep awake", "Prevent the PC from sleeping automatically.", s => s.KeepAwake),
            new("streaming", "Game streaming", "How an active Sunshine, Apollo or Butterpollo stream is detected.", s => s.Streaming),
            new("awaymode", "Away mode", "What away mode switches to.", s => s.AwayMode),
            new("sqm", "Router SQM", "SSH commands for Smart Queue Management on an OpenWrt router.", s => s.Sqm),
            new("cooler", "Laptop cooler", "Llano V12 Ultra cooler, fan curves and startup behaviour.", s => s.Cooler),
        ];
        Tools = new SettingsTools(this, mqtt, bridge, displays, audio, autostart, updates);
        SelectedSection = Sections[0];
        _autosave.Tick += (_, _) => SaveNow();
        // Changes from elsewhere (the dashboard, Home Assistant) show up here, unless there are edits not saved yet.
        store.Changed += (_, _) => Ui.Post(() =>
        {
            if (!_saving && !IsDirty) Reload();
        });
    }

    public IReadOnlyList<SettingsSection> Sections { get; }
    public SettingsTools Tools { get; }

    [ObservableProperty] public partial SettingsSection? SelectedSection { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SettingField> Fields { get; private set; } = [];
    [ObservableProperty] public partial bool IsDirty { get; private set; }
    [ObservableProperty] public partial string? Message { get; private set; }
    [ObservableProperty] public partial bool MessageIsError { get; private set; }

    public string SettingsPath => AppPaths.SettingsFile;

    partial void OnSelectedSectionChanged(SettingsSection? value) => BuildFields();

    public void Show(string key)
    {
        SelectedSection = Sections.FirstOrDefault(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? SelectedSection;
    }

    public TableField? Table(string property) => Fields.OfType<TableField>().FirstOrDefault(f => f.Property.Name == property);

    private void BuildFields()
    {
        foreach (var f in Fields) f.Changed -= OnFieldChanged;
        Fields = SelectedSection is null ? [] : SettingFieldFactory.Create(SelectedSection.Select(_draft), _choices);
        foreach (var f in Fields) f.Changed += OnFieldChanged;
        OnPropertyChanged(nameof(CurrentTools));
    }

    /// <summary>The section key the tools panel switches on.</summary>
    public string CurrentTools => SelectedSection?.Key ?? "";

    internal AppSettings Draft => _draft;

    private void OnFieldChanged()
    {
        IsDirty = !Json.SameContent(_draft, _store.Current);
        Tools.RefreshAdded();
        _autosave.Stop();
        if (IsDirty) _autosave.Start();
    }

    private void Reload()
    {
        _autosave.Stop();
        _draft = _store.CloneCurrent();
        IsDirty = false;
        Message = null;
        BuildFields();
        Tools.RefreshAdded();
    }

    /// <summary>
    /// Saves the edits. The page isn't rebuilt afterwards, so the field being typed in keeps its focus. If a value
    /// isn't valid nothing is saved and the problem is shown until it's fixed.
    /// </summary>
    private void SaveNow()
    {
        _autosave.Stop();
        if (!IsDirty) return;
        IReadOnlyList<string> errors;
        _saving = true;
        try { errors = _store.Save(_draft); }
        finally { _saving = false; }
        if (errors.Count > 0)
        {
            MessageIsError = true;
            Message = "Not saved yet: " + string.Join(Environment.NewLine, errors);
            return;
        }
        IsDirty = false;
        MessageIsError = false;
        Message = $"Saved at {DateTime.Now:HH:mm:ss}";
    }

    [RelayCommand]
    private void OpenSettingsFile() => Native.Open(AppPaths.SettingsFile);

    public void OnNavigatedTo()
    {
        if (!IsDirty) Reload();
    }

    /// <summary>Leaving the page saves straight away rather than waiting.</summary>
    public void OnNavigatedFrom() => SaveNow();
}

/// <summary>A monitor found by "Detect monitors"; <see cref="IsAdded"/> once it's in the list.</summary>
public sealed partial class DetectedMonitor(string name, string monitorId, bool isActive) : ObservableObject
{
    public string Name { get; } = name;
    public string MonitorId { get; } = monitorId;
    public bool IsActive { get; } = isActive;
    [ObservableProperty] public partial bool IsAdded { get; set; }
}

/// <summary>An audio device found by "Detect devices"; <see cref="IsAdded"/> once it's in the list.</summary>
public sealed partial class DetectedAudio(string name, bool isActive) : ObservableObject
{
    public string Name { get; } = name;
    public bool IsActive { get; } = isActive;
    [ObservableProperty] public partial bool IsAdded { get; set; }
}

/// <summary>Helpers shown under particular settings pages (detect monitors, clear retained commands, …).</summary>
public sealed partial class SettingsTools(
    SettingsViewModel page,
    MqttConnection mqtt,
    HomeAssistantBridge bridge,
    DisplayService displays,
    AudioService audio,
    AutostartService autostart,
    UpdateService updates) : ObservableObject
{
    public MqttConnection Mqtt => mqtt;
    public UpdateService Updates => updates;

    public ObservableCollection<DetectedMonitor> Monitors { get; } = [];
    public ObservableCollection<DetectedAudio> AudioDevices { get; } = [];

    [ObservableProperty] public partial string? ToolMessage { get; private set; }

    public bool AutostartEnabled
    {
        get => autostart.IsEnabled;
        set => Ui.Fire(() => Task.Run(() =>
        {
            var ok = value ? autostart.Enable() : autostart.Disable();
            Ui.Post(() =>
            {
                ToolMessage = ok ? null : "The startup service couldn't be changed.";
                OnPropertyChanged(nameof(AutostartEnabled));
                OnPropertyChanged(nameof(AutostartPointsElsewhere));
            });
        }), "Autostart");
    }

    public bool AutostartPointsElsewhere => autostart.TaskPointsElsewhere;

    [RelayCommand]
    private async Task DetectMonitors()
    {
        Monitors.Clear();
        IReadOnlyList<MonitorInfo> found;
        try { found = await Task.Run(displays.GetMonitors); }
        catch (DisplayException ex)
        {
            ToolMessage = ex.Message;
            return;
        }
        foreach (var m in found.OrderByDescending(m => m.IsActive))
            Monitors.Add(new DetectedMonitor(m.FriendlyName, m.MonitorId, m.IsActive));
        RefreshAdded();
        ToolMessage = Monitors.Count == 0 ? "No monitors found." : null;
    }

    /// <summary>Marks the detected devices that are already in the settings (also after one is added or removed).</summary>
    public void RefreshAdded()
    {
        var draft = page.Draft;
        foreach (var m in Monitors)
            m.IsAdded = draft.Displays.Displays.Any(d => d.MonitorId.Equals(m.MonitorId, StringComparison.OrdinalIgnoreCase));
        foreach (var a in AudioDevices)
            a.IsAdded = draft.Audio.Sinks.Any(s => s.Match.Equals(a.Name, StringComparison.OrdinalIgnoreCase) || s.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void AddMonitor(DetectedMonitor monitor) =>
        page.Table(nameof(DisplaySettings.Displays))?.AddRow(new DisplayEntry { Name = monitor.Name, MonitorId = monitor.MonitorId });

    [RelayCommand]
    private async Task DetectAudio()
    {
        AudioDevices.Clear();
        var devices = await audio.GetDevicesAsync();
        foreach (var d in devices.DistinctBy(d => d.Name).OrderByDescending(d => d.IsActive).ThenBy(d => d.Name))
            AudioDevices.Add(new DetectedAudio(d.Name, d.IsActive));
        RefreshAdded();
    }

    [RelayCommand]
    private void AddAudio(DetectedAudio device)
    {
        page.Table(nameof(AudioSettings.Sinks))?.AddRow(new AudioSinkEntry { Name = device.Name, Match = device.Name });
    }

    [RelayCommand]
    private async Task ClearRetainedCommands()
    {
        if (!mqtt.IsConnected)
        {
            ToolMessage = "Connect to MQTT first.";
            return;
        }
        var count = await bridge.ClearRetainedCommandsAsync();
        ToolMessage = $"Cleared retained messages on {count} command topics.";
    }

    [RelayCommand]
    private async Task RemoveUnavailableEntities()
    {
        if (!mqtt.IsConnected)
        {
            ToolMessage = "Connect to MQTT first.";
            return;
        }
        if (!await Ui.ConfirmAsync("Remove unavailable entities", "Entities that aren't set up on this PC are deleted from Home Assistant. Another PC that shares this device adds its own again when it connects.", "Remove")) return;
        ToolMessage = $"Removed {await bridge.RemoveUnavailableEntitiesAsync()} entities from Home Assistant.";
    }

    [RelayCommand]
    private Task CheckForUpdates() => updates.CheckAsync();

    [RelayCommand]
    private void OpenDataFolder() => Native.Open(AppPaths.DataDirectory);

    [RelayCommand]
    private void OpenSensors() => App.Current.ShowPage("Sensors");
}
