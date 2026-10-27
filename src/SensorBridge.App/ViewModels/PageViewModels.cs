using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog.Events;
using SensorBridge.App.Services;
using SensorBridge.Core;
using SensorBridge.Core.Features;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;
using Wpf.Ui.Controls;

namespace SensorBridge.App.ViewModels;

public sealed record NavItem(string Title, SymbolRegular Icon, object Page);

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(DashboardViewModel dashboard, FeaturesViewModel features, SettingsViewModel settings,
        SensorsViewModel sensors, LogsViewModel logs, AboutViewModel about)
    {
        SettingsPage = settings;
        Pages =
        [
            new("Dashboard", SymbolRegular.Home24, dashboard),
            new("Features", SymbolRegular.Apps24, features),
            new("Settings", SymbolRegular.Settings24, settings),
            new("Sensors", SymbolRegular.DataBarVertical24, sensors),
            new("Logs", SymbolRegular.DocumentText24, logs),
            new("About", SymbolRegular.Info24, about),
        ];
        Selected = Pages[0];
    }

    public IReadOnlyList<NavItem> Pages { get; }
    public SettingsViewModel SettingsPage { get; }

    [ObservableProperty] public partial NavItem? Selected { get; set; }

    partial void OnSelectedChanged(NavItem? oldValue, NavItem? newValue)
    {
        (oldValue?.Page as IPageViewModel)?.OnNavigatedFrom();
        (newValue?.Page as IPageViewModel)?.OnNavigatedTo();
    }

    /// <summary>Navigates to a page by title, or to a settings section by its key (e.g. "cooler").</summary>
    public void Navigate(string target)
    {
        var page = Pages.FirstOrDefault(p => p.Title.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (page is not null)
        {
            Selected = page;
            return;
        }
        Selected = Pages.First(p => p.Page == SettingsPage);
        SettingsPage.Show(target);
    }
}

public sealed partial class FeatureItem : ObservableObject
{
    private readonly FeatureHost _host;
    private readonly SettingsStore _settings;

    public FeatureItem(IFeature feature, FeatureHost host, SettingsStore settings)
    {
        Feature = feature;
        _host = host;
        _settings = settings;
        feature.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(IFeature.State) or nameof(IFeature.StatusMessage))
                Ui.Post(() => OnPropertyChanged(nameof(StateText)));
        };
        settings.Changed += (_, _) => Ui.Post(() =>
        {
            OnPropertyChanged(nameof(IsEnabled));
            OnPropertyChanged(nameof(Entities));
        });
    }

    public IFeature Feature { get; }
    public SymbolRegular Icon => Enum.TryParse<SymbolRegular>(Feature.Icon, out var s) ? s : SymbolRegular.PuzzlePiece24;

    public bool IsEnabled
    {
        get => Feature.IsEnabledIn(_settings.Current);
        set
        {
            if (value == IsEnabled) return;
            _host.SetEnabled(Feature, value);
            OnPropertyChanged();
        }
    }

    public string StateText => Feature.State switch
    {
        FeatureState.Running => "Running",
        FeatureState.Warning => Feature.StatusMessage,
        FeatureState.Error => $"Error: {Feature.StatusMessage}",
        FeatureState.Starting => "Starting…",
        FeatureState.Disabled => "Off",
        _ => "Stopped",
    };

    /// <summary>What this feature creates in Home Assistant.</summary>
    public string Entities => string.Join(", ", Feature.DescribeEntities().Select(e => e.Name));

    [RelayCommand]
    private void Configure() => ((App)System.Windows.Application.Current).ShowPage(Feature.Id);
}

public sealed class FeaturesViewModel(FeatureHost host, SettingsStore settings)
{
    public IReadOnlyList<FeatureItem> Items { get; } = host.Features.Select(f => new FeatureItem(f, host, settings)).ToList();
}

public sealed partial class SensorRow(string id, string hardware, string name, string type, bool published, Action<SensorRow, bool> toggle) : ObservableObject
{
    private bool _syncing;

    public string Id { get; } = id;
    public string Hardware { get; } = hardware;
    public string Name { get; } = name;
    public string Type { get; } = type;

    [ObservableProperty] public partial string Value { get; set; } = "—";
    [ObservableProperty] public partial bool IsPublished { get; set; } = published;

    public void SyncPublished(bool value)
    {
        _syncing = true;
        IsPublished = value;
        _syncing = false;
    }

    partial void OnIsPublishedChanged(bool value)
    {
        if (!_syncing) toggle(this, value);
    }
}

/// <summary>Every sensor LibreHardwareMonitor sees; tick one to publish it to Home Assistant.</summary>
public sealed partial class SensorsViewModel : ObservableObject, IPageViewModel
{
    private readonly HardwareFeature _hardware;
    private readonly SettingsStore _settings;
    private readonly Dictionary<string, SensorRow> _byId = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };

    public SensorsViewModel(HardwareFeature hardware, SettingsStore settings)
    {
        _hardware = hardware;
        _settings = settings;
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is SensorRow r && (!OnlyPublished || r.IsPublished) && (string.IsNullOrWhiteSpace(Filter)
            || r.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Hardware.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Type.Contains(Filter, StringComparison.OrdinalIgnoreCase));
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SensorRow.Hardware)));
        _timer.Tick += (_, _) => Refresh();
    }

    public ObservableCollection<SensorRow> Rows { get; } = [];
    public ICollectionView View { get; }

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool OnlyPublished { get; set; }

    partial void OnFilterChanged(string value) => View.Refresh();

    partial void OnOnlyPublishedChanged(bool value) => View.Refresh();

    public void OnNavigatedTo()
    {
        Refresh();
        _timer.Start();
    }

    public void OnNavigatedFrom() => _timer.Stop();

    private void Refresh()
    {
        var snapshot = _hardware.Monitor.Latest;
        var published = _settings.Current.Hardware.CustomSensors.Select(c => c.SensorId).ToHashSet();
        foreach (var s in snapshot.Sensors)
        {
            if (!_byId.TryGetValue(s.Id, out var row))
            {
                row = new SensorRow(s.Id, s.HardwareName, s.Name, s.Type, published.Contains(s.Id), Toggle);
                _byId[s.Id] = row;
                Rows.Add(row);
            }
            row.Value = s.DisplayValue;
            row.SyncPublished(published.Contains(s.Id));
        }

        Status = !_hardware.IsRunning
            ? "Hardware sensors are turned off (Features page)."
            : snapshot.Sensors.Count == 0
                ? "Waiting for the first reading…"
                : $"{snapshot.Sensors.Count} sensors, {published.Count} published to Home Assistant."
                  + (Native.IsElevated ? "" : " Not running as administrator, so some sensors are missing.");
    }

    private void Toggle(SensorRow row, bool publish) => _settings.Update(s =>
    {
        s.Hardware.CustomSensors.RemoveAll(c => c.SensorId == row.Id);
        if (publish) s.Hardware.CustomSensors.Add(new CustomSensor { SensorId = row.Id, Name = $"{row.Hardware} {row.Name}", Type = row.Type });
    });
}

public sealed partial class LogsViewModel : ObservableObject, IPageViewModel
{
    private const int MaxLines = 1500;
    private readonly List<LogLine> _pending = [];
    private readonly DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public LogsViewModel()
    {
        foreach (var line in LogBuffer.Instance.Snapshot().TakeLast(MaxLines)) All.Add(line);
        LogBuffer.Instance.LineAdded += line =>
        {
            lock (_pending) _pending.Add(line);
        };
        _flush.Tick += (_, _) => Flush();
        _flush.Start();
        View = CollectionViewSource.GetDefaultView(All);
        View.Filter = o => o is LogLine l && l.Level >= MinimumLevel
            && (string.IsNullOrWhiteSpace(Search) || l.Message.Contains(Search, StringComparison.OrdinalIgnoreCase) || l.Source.Contains(Search, StringComparison.OrdinalIgnoreCase));
    }

    public ObservableCollection<LogLine> All { get; } = [];
    public ICollectionView View { get; }
    public IReadOnlyList<LogEventLevel> Levels { get; } = [LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error];

    [ObservableProperty] public partial LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;

    public event Action? LinesAdded;

    partial void OnMinimumLevelChanged(LogEventLevel value) => View.Refresh();
    partial void OnSearchChanged(string value) => View.Refresh();

    private void Flush()
    {
        List<LogLine> batch;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            batch = [.. _pending];
            _pending.Clear();
        }
        foreach (var line in batch) All.Add(line);
        while (All.Count > MaxLines) All.RemoveAt(0);
        LinesAdded?.Invoke();
    }

    [RelayCommand]
    private void OpenLogFolder() => Process.Start(new ProcessStartInfo(AppPaths.LogDirectory) { UseShellExecute = true });

    [RelayCommand]
    private void CopyVisible()
    {
        var text = string.Join(Environment.NewLine, View.Cast<LogLine>().Select(l => $"{l.Time:HH:mm:ss} {l.LevelText} {l.Source}: {l.Message}"));
        System.Windows.Clipboard.SetText(text);
    }

    public void OnNavigatedTo() => LinesAdded?.Invoke();
    public void OnNavigatedFrom() { }
}

public sealed partial class AboutViewModel(UpdateService updates, AutostartService autostart, SettingsStore settings) : ObservableObject, IPageViewModel
{
    public UpdateService Updates => updates;
    public string Version => AppInfo.Version;
    public bool IsElevated => Native.IsElevated;
    public string DataDirectory => AppPaths.DataDirectory;
    public string RepositoryUrl => settings.Current.Updates.RepositoryUrl;

    public bool AutostartEnabled => autostart.IsEnabled;
    public bool AutostartPointsElsewhere => autostart.TaskPointsElsewhere;

    [RelayCommand] private Task CheckForUpdates() => updates.CheckAsync();
    [RelayCommand] private Task InstallUpdate() => updates.InstallAsync();
    [RelayCommand] private void OpenDataFolder() => Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true });
    [RelayCommand] private void OpenRepository() => Process.Start(new ProcessStartInfo(RepositoryUrl) { UseShellExecute = true });

    [RelayCommand]
    private async Task RestartAsAdmin()
    {
        if (Elevation.RunAsAdministrator([])) await ((App)System.Windows.Application.Current).QuitAsync();
    }

    public void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(AutostartEnabled));
        OnPropertyChanged(nameof(AutostartPointsElsewhere));
    }

    public void OnNavigatedFrom() { }
}
