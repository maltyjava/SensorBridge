using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SensorBridge.App.Services;
using SensorBridge.Core;
using SensorBridge.Core.Audio;
using SensorBridge.Core.Displays;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Settings;
using Wpf.Ui.Controls;

namespace SensorBridge.App.ViewModels;

public interface IPageViewModel
{
    void OnNavigatedTo();
    void OnNavigatedFrom();
}

/// <summary>A settings page: which part of <see cref="AppSettings"/> it edits and any extra tools shown under it.</summary>
public sealed record SettingsSection(string Key, string Title, SymbolRegular Icon, string Description, Func<AppSettings, object> Select);

public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly SettingsStore _store;
    private readonly ChoiceProvider _choices;
    private AppSettings _draft;

    public SettingsViewModel(SettingsStore store, MqttConnection mqtt, HomeAssistantBridge bridge, DisplayService displays, AudioService audio, AutostartService autostart, UpdateService updates)
    {
        _store = store;
        _draft = store.CloneCurrent();
        _choices = new ChoiceProvider(() => _draft);
        Sections =
        [
            new("General", "General", SymbolRegular.Settings24, "Startup, appearance and logging.", s => s.General),
            new("Mqtt", "MQTT & Home Assistant", SymbolRegular.PlugConnected24, "Broker connection and how this PC appears in Home Assistant.", s => s.Mqtt),
            new("Updates", "Updates", SymbolRegular.ArrowDownload24, "Automatic updates from GitHub Releases.", s => s.Updates),
            new("hardware", "Hardware sensors", SymbolRegular.DeveloperBoard24, "CPU, GPU, iGPU, memory and NVMe sensors. Pick extra sensors on the Sensors page.", s => s.Hardware),
            new("displays", "Displays", SymbolRegular.Desktop24, "Monitors you can switch between, and the audio output to use with each.", s => s.Displays),
            new("audio", "Audio", SymbolRegular.Speaker224, "Named playback devices for Home Assistant and the tray.", s => s.Audio),
            new("media", "Media", SymbolRegular.Play24, "How 'Media Playing' is detected.", s => s.Media),
            new("idle", "Idle detection", SymbolRegular.Person24, "When you count as active.", s => s.Idle),
            new("powerprofile", "Power mode", SymbolRegular.Flash24, "Windows 11 power modes offered in Home Assistant.", s => s.PowerProfiles),
            new("pcpower", "PC power", SymbolRegular.Power24, "Sleep, hibernate, restart and shutdown behaviour.", s => s.PcPower),
            new("streaming", "Game streaming", SymbolRegular.Games24, "How an active Sunshine stream is detected.", s => s.Streaming),
            new("awaymode", "Away mode", SymbolRegular.ShieldLock24, "What away mode switches to.", s => s.AwayMode),
            new("sqm", "Router SQM", SymbolRegular.Router24, "SSH commands for Smart Queue Management on an OpenWrt router.", s => s.Sqm),
            new("cooler", "Laptop cooler", SymbolRegular.WeatherSnowflake24, "Llano V12 Ultra cooler, fan curves and startup behaviour.", s => s.Cooler),
        ];
        Tools = new SettingsTools(this, mqtt, bridge, displays, audio, autostart, updates);
        SelectedSection = Sections[0];
        store.Changed += (_, _) => Ui.Post(() =>
        {
            if (!IsDirty) Reload();
        });
    }

    public IReadOnlyList<SettingsSection> Sections { get; }
    public SettingsTools Tools { get; }

    [ObservableProperty] public partial SettingsSection? SelectedSection { get; set; }
    [ObservableProperty] public partial IReadOnlyList<SettingField> Fields { get; private set; } = [];
    [ObservableProperty] public partial bool IsDirty { get; private set; }
    [ObservableProperty] public partial string? Message { get; private set; }
    [ObservableProperty] public partial InfoBarSeverity MessageSeverity { get; private set; }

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

    private void OnFieldChanged()
    {
        IsDirty = !Json.SameContent(_draft, _store.Current);
        Message = null;
    }

    private void Reload()
    {
        _draft = _store.CloneCurrent();
        IsDirty = false;
        BuildFields();
    }

    [RelayCommand]
    private void Save()
    {
        foreach (var f in Fields) f.Commit();
        var errors = _store.Save(_draft);
        if (errors.Count > 0)
        {
            MessageSeverity = InfoBarSeverity.Error;
            Message = string.Join(Environment.NewLine, errors);
            return;
        }
        _draft = _store.CloneCurrent();
        IsDirty = false;
        BuildFields();
        MessageSeverity = InfoBarSeverity.Success;
        Message = "Saved. Changes are applied immediately.";
    }

    [RelayCommand]
    private void Revert()
    {
        Reload();
        Message = null;
    }

    [RelayCommand]
    private void OpenSettingsFile() => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{AppPaths.SettingsFile}\"") { UseShellExecute = true });

    public void OnNavigatedTo()
    {
        if (!IsDirty) Reload();
    }

    public void OnNavigatedFrom() { }
}

public sealed record DetectedMonitor(string Name, string MonitorId, bool IsActive);
public sealed record DetectedAudio(string Name, bool IsActive);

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
                ToolMessage = ok ? null : "Windows didn't allow changing the startup task.";
                OnPropertyChanged(nameof(AutostartEnabled));
                OnPropertyChanged(nameof(AutostartPointsElsewhere));
            });
        }), "Autostart");
    }

    public bool AutostartPointsElsewhere => autostart.TaskPointsElsewhere;

    [RelayCommand]
    private void DetectMonitors()
    {
        Monitors.Clear();
        foreach (var m in displays.GetMonitors().OrderByDescending(m => m.IsActive))
            Monitors.Add(new DetectedMonitor(m.FriendlyName, m.MonitorId, m.IsActive));
        ToolMessage = Monitors.Count == 0 ? "No monitors found." : null;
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
    }

    [RelayCommand]
    private void AddAudio(DetectedAudio device)
    {
        // "Speakers (AB13X USB Audio)" → "AB13X USB Audio"
        var name = device.Name;
        var open = name.IndexOf('(');
        if (open > 0 && name.EndsWith(')')) name = name[(open + 1)..^1];
        page.Table(nameof(AudioSettings.Sinks))?.AddRow(new AudioSinkEntry { Name = name, Match = device.Name });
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
    private Task CheckForUpdates() => updates.CheckAsync();

    [RelayCommand]
    private void OpenDataFolder() => Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true });

    [RelayCommand]
    private void OpenSensors() => ((App)System.Windows.Application.Current).ShowPage("Sensors");
}
