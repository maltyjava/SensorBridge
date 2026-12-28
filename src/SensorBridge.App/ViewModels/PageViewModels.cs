using Avalonia.Input.Platform;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog.Events;
using SensorBridge.App.Services;
using SensorBridge.Core;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.ViewModels;

public sealed record NavItem(string Title, object Page);

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(DashboardViewModel dashboard, FeaturesViewModel features, SettingsViewModel settings,
        SensorsViewModel sensors, LogsViewModel logs, AboutViewModel about)
    {
        Dashboard = dashboard;
        SettingsPage = settings;
        Pages =
        [
            new("Dashboard", dashboard),
            new("Features", features),
            new("Settings", settings),
            new("Sensors", sensors),
            new("Logs", logs),
            new("About", about),
        ];
        Selected = Pages[0];
    }

    public DashboardViewModel Dashboard { get; }
    public string Version => $"v{AppInfo.Version}";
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
    private void Configure() => App.Current.ShowPage(Feature.Id);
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
    public string Unit { get; } = SensorUnits.UnitFor(type);
    public Avalonia.Media.IBrush Accent { get; } = SensorColors.ForUnit(SensorUnits.UnitFor(type));
    public double FixedMax => Unit == "%" ? 100 : double.NaN;
    /// <summary>Kept for 15 minutes: every sensor has one, so this stays small.</summary>
    public SensorHistory History { get; } = new(TimeSpan.FromMinutes(15));

    [ObservableProperty] public partial string Value { get; set; } = "—";
    [ObservableProperty] public partial string Min { get; private set; } = "";
    [ObservableProperty] public partial string Average { get; private set; } = "";
    [ObservableProperty] public partial string Max { get; private set; } = "";
    [ObservableProperty] public partial int Revision { get; private set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsPublished { get; set; } = published;

    public void Add(SensorReading reading)
    {
        History.Add(DateTime.Now, reading.Value);
        Value = reading.DisplayValue;
        ShowStats();
    }

    public void ResetStats()
    {
        History.ResetStats();
        ShowStats();
    }

    private void ShowStats()
    {
        Min = Text(History.Min);
        Average = Text(History.Average);
        Max = Text(History.Max);
        Revision = History.Revision;
    }

    private string Text(double? v) => v is { } x ? $"{(Math.Abs(x) >= 100 ? x.ToString("0") : x.ToString("0.##"))} {Unit}".TrimEnd() : "—";

    [CommunityToolkit.Mvvm.Input.RelayCommand] private void ToggleExpanded() => IsExpanded = !IsExpanded;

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

/// <summary>Every sensor found; tick one to publish it to Home Assistant.</summary>
public sealed partial class SensorsViewModel : ObservableObject, IPageViewModel
{
    private readonly HardwareFeature _hardware;
    private readonly SettingsStore _settings;
    private readonly Dictionary<string, SensorRow> _byId = [];
    private DateTime _lastSnapshot;
    public SensorsViewModel(HardwareFeature hardware, SettingsStore settings)
    {
        _hardware = hardware;
        _settings = settings;
        // Always tracked (not just while the page is open), so min, max and the graphs cover the whole time.
        hardware.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HardwareFeature.Snapshot)) Ui.Post(Refresh);
        };
    }

    /// <summary>The rows that match the filters, sorted by device.</summary>
    [ObservableProperty] public partial IReadOnlyList<SensorRow> View { get; private set; } = [];

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool OnlyPublished { get; set; }

    partial void OnFilterChanged(string value) => ApplyFilter();

    partial void OnOnlyPublishedChanged(bool value) => ApplyFilter();

    private void ApplyFilter() => View = _byId.Values
        .Where(r => (!OnlyPublished || r.IsPublished) && (string.IsNullOrWhiteSpace(Filter)
            || r.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Hardware.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || r.Type.Contains(Filter, StringComparison.OrdinalIgnoreCase)))
        .OrderBy(r => r.Hardware, StringComparer.OrdinalIgnoreCase).ToList(); // stable: keeps the sensors' own order

    public void OnNavigatedTo() => Refresh();

    public void OnNavigatedFrom() { }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ResetStats()
    {
        foreach (var row in _byId.Values) row.ResetStats();
    }

    private void Refresh()
    {
        var snapshot = _hardware.Monitor.Latest;
        var published = _settings.Current.Hardware.CustomSensors.Select(c => c.SensorId).ToHashSet();
        var added = false;
        foreach (var s in snapshot.Sensors)
        {
            if (!_byId.TryGetValue(s.Id, out var row))
            {
                row = new SensorRow(s.Id, s.HardwareName, s.Name, s.Type, published.Contains(s.Id), Toggle);
                _byId[s.Id] = row;
                added = true;
            }
            if (snapshot.Timestamp != _lastSnapshot) row.Add(s);
            row.SyncPublished(published.Contains(s.Id));
        }
        _lastSnapshot = snapshot.Timestamp;
        if (added) ApplyFilter();

        Status = !_hardware.IsRunning
            ? "Hardware sensors are turned off (Features page)."
            : snapshot.Sensors.Count == 0
                ? "Waiting for the first reading…"
                : $"{snapshot.Sensors.Count} sensors, {published.Count} published to Home Assistant.";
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
        ApplyFilter();
    }

    private bool Matches(LogLine l) => l.Level >= MinimumLevel
        && (string.IsNullOrWhiteSpace(Search) || l.Message.Contains(Search, StringComparison.OrdinalIgnoreCase) || l.Source.Contains(Search, StringComparison.OrdinalIgnoreCase));

    private void ApplyFilter()
    {
        View.Clear();
        foreach (var line in All.Where(Matches)) View.Add(line);
        LinesAdded?.Invoke();
    }

    private List<LogLine> All { get; } = [];
    public ObservableCollection<LogLine> View { get; } = [];
    public IReadOnlyList<LogEventLevel> Levels { get; } = [LogEventLevel.Debug, LogEventLevel.Information, LogEventLevel.Warning, LogEventLevel.Error];

    [ObservableProperty] public partial LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool AutoScroll { get; set; } = true;

    public event Action? LinesAdded;

    partial void OnMinimumLevelChanged(LogEventLevel value) => ApplyFilter();
    partial void OnSearchChanged(string value) => ApplyFilter();

    private void Flush()
    {
        List<LogLine> batch;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            batch = [.. _pending];
            _pending.Clear();
        }
        All.AddRange(batch);
        foreach (var line in batch.Where(Matches)) View.Add(line);
        if (All.Count > MaxLines) All.RemoveRange(0, All.Count - MaxLines);
        while (View.Count > MaxLines) View.RemoveAt(0);
        LinesAdded?.Invoke();
    }

    [RelayCommand]
    private void OpenLogFolder() => Native.Open(AppPaths.LogDirectory);

    [RelayCommand]
    private async Task CopyVisible()
    {
        var text = string.Join(Environment.NewLine, View.Select(l => $"{l.Time:HH:mm:ss} {l.LevelText} {l.Source}: {l.Message}"));
        if (App.Current.Window?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    public void OnNavigatedTo() => LinesAdded?.Invoke();
    public void OnNavigatedFrom() { }
}

public sealed partial class AboutViewModel(UpdateService updates, AutostartService autostart, SettingsStore settings) : ObservableObject, IPageViewModel
{
    public UpdateService Updates => updates;
    public string Version => AppInfo.Version;
    public string DataDirectory => AppPaths.DataDirectory;
    public string RepositoryUrl => settings.Current.Updates.RepositoryUrl;

    public bool AutostartEnabled => autostart.IsEnabled;
    public bool AutostartPointsElsewhere => autostart.TaskPointsElsewhere;

    [RelayCommand] private Task CheckForUpdates() => updates.CheckAsync();
    [RelayCommand] private Task InstallUpdate() => updates.InstallAsync();
    [RelayCommand] private void OpenDataFolder() => Native.Open(AppPaths.DataDirectory);
    [RelayCommand] private void OpenRepository() => Native.Open(RepositoryUrl);

    public void OnNavigatedTo()
    {
        OnPropertyChanged(nameof(AutostartEnabled));
        OnPropertyChanged(nameof(AutostartPointsElsewhere));
    }

    public void OnNavigatedFrom() { }
}
