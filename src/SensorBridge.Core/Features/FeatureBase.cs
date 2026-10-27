using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public enum FeatureState { Stopped, Disabled, Starting, Running, Warning, Error }

public interface IFeature : INotifyPropertyChanged
{
    string Id { get; }
    string DisplayName { get; }
    string Description { get; }

    /// <summary>Fluent System icon name shown in the GUI (e.g. "Desktop24").</summary>
    string Icon { get; }

    FeatureState State { get; }
    string StatusMessage { get; }
    bool IsRunning { get; }

    bool IsEnabledIn(AppSettings settings);
    void SetEnabled(AppSettings settings, bool enabled);

    /// <summary>The Home Assistant entities this feature creates with the current settings.</summary>
    IReadOnlyList<Entity> DescribeEntities();
    bool SettingsDiffer(AppSettings a, AppSettings b);

    /// <summary>Applies a settings change without a restart if possible; returns false to request a restart.</summary>
    bool TryApplyLive(AppSettings old, AppSettings now);

    Task StartAsync();

    /// <param name="removeEntities">True when the user disabled the feature; false for restarts and app exit.</param>
    Task StopAsync(bool removeEntities);
}

/// <summary>Shared services every feature gets.</summary>
public sealed class FeatureContext(
    SettingsStore settings,
    RuntimeStateStore runtime,
    HomeAssistantBridge bridge,
    PowerEvents power,
    ILoggerFactory loggers)
{
    public SettingsStore Settings { get; } = settings;
    public RuntimeStateStore Runtime { get; } = runtime;
    public HomeAssistantBridge Bridge { get; } = bridge;
    public PowerEvents Power { get; } = power;
    public ILoggerFactory Loggers { get; } = loggers;
}

/// <summary>
/// Base class for a feature: one capability (audio, cooler, …) with its own settings section,
/// Home Assistant entities and background loops. Subclasses override <see cref="OnStartAsync"/>,
/// <see cref="BuildEntities"/> and optionally <see cref="OnStopAsync"/>.
/// </summary>
public abstract partial class FeatureBase<TSettings> : ObservableObject, IFeature where TSettings : class
{
    private CancellationTokenSource? _cts;
    private readonly List<Task> _loops = [];
    private readonly SemaphoreSlim _commandLock = new(1, 1);

    protected FeatureBase(FeatureContext context)
    {
        Context = context;
        Log = context.Loggers.CreateLogger(GetType().Name);
    }

    protected FeatureContext Context { get; }
    protected ILogger Log { get; }
    protected HomeAssistantBridge Bridge => Context.Bridge;

    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract string Description { get; }
    public virtual string Icon => "PuzzlePiece24";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning))]
    public partial FeatureState State { get; private set; } = FeatureState.Stopped;

    [ObservableProperty] public partial string StatusMessage { get; private set; } = "";

    public bool IsRunning => State is FeatureState.Running or FeatureState.Warning;

    /// <summary>The token that is cancelled when the feature stops.</summary>
    protected CancellationToken Stopping => _cts?.Token ?? CancellationToken.None;

    protected abstract TSettings SelectSettings(AppSettings settings);

    /// <summary>This feature's current settings section.</summary>
    protected TSettings Settings => SelectSettings(Context.Settings.Current);

    public virtual bool IsEnabledIn(AppSettings settings) => SelectSettings(settings) is not FeatureSettings f || f.Enabled;

    public virtual void SetEnabled(AppSettings settings, bool enabled)
    {
        if (SelectSettings(settings) is FeatureSettings f) f.Enabled = enabled;
    }

    public virtual bool SettingsDiffer(AppSettings a, AppSettings b) => !Json.SameContent(SelectSettings(a), SelectSettings(b));

    public virtual bool TryApplyLive(AppSettings old, AppSettings now) => false;

    public async Task StartAsync()
    {
        if (State is FeatureState.Starting or FeatureState.Running or FeatureState.Warning) return;
        _cts = new CancellationTokenSource();
        SetStatus(FeatureState.Starting, "Starting…");
        try
        {
            await OnStartAsync(_cts.Token);
            if (State == FeatureState.Starting) SetStatus(FeatureState.Running, "");
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "{Feature} failed to start", DisplayName);
            SetStatus(FeatureState.Error, ex.Message);
        }

        // Entities are announced even if the hardware is missing, so Home Assistant keeps them
        // (and their history) instead of deleting them whenever a device is unplugged.
        try { RegisterEntities(); }
        catch (Exception ex) { Log.LogError(ex, "{Feature}: could not build entities", DisplayName); }
    }

    public async Task StopAsync(bool removeEntities)
    {
        if (_cts is null)
        {
            SetStatus(IsEnabledIn(Context.Settings.Current) ? FeatureState.Stopped : FeatureState.Disabled, "");
            return;
        }
        await _cts.CancelAsync();
        try { await Task.WhenAll(_loops).WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        catch (Exception ex) { Log.LogDebug(ex, "Loop ended with error during stop"); }
        _loops.Clear();

        try { await OnStopAsync(); }
        catch (Exception ex) { Log.LogWarning(ex, "{Feature} did not stop cleanly", DisplayName); }

        if (removeEntities) Bridge.Unregister(Id);
        _cts.Dispose();
        _cts = null;
        SetStatus(IsEnabledIn(Context.Settings.Current) ? FeatureState.Stopped : FeatureState.Disabled, "");
    }

    protected virtual Task OnStartAsync(CancellationToken ct) => Task.CompletedTask;
    protected virtual Task OnStopAsync() => Task.CompletedTask;

    /// <summary>Entities announced to Home Assistant. Called after start and whenever <see cref="RegisterEntities"/> is called.</summary>
    protected abstract IEnumerable<Entity> BuildEntities();

    public IReadOnlyList<Entity> DescribeEntities() => BuildEntities().ToList();

    /// <summary>Command topics that have no entity of their own.</summary>
    protected virtual IEnumerable<CommandBinding> BuildExtraCommands() => [];

    /// <summary>Re-announce entities, e.g. after the list of options changed.</summary>
    protected void RegisterEntities() => Bridge.Register(Id, BuildEntities().ToList(), BuildExtraCommands().ToList());

    /// <summary>Runs <paramref name="tick"/> repeatedly until the feature stops. Errors are logged, not fatal.</summary>
    protected void RunEvery(Func<TimeSpan> interval, Func<CancellationToken, Task> tick, string name, bool runImmediately = true)
    {
        var ct = Stopping;
        _loops.Add(Task.Run(async () =>
        {
            var failures = 0;
            if (!runImmediately) await DelaySafe(interval(), ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await tick(ct);
                    if (failures > 0) Log.LogInformation("{Loop} recovered", name);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    failures++;
                    if (failures == 1 || failures % 20 == 0)
                        Log.LogWarning(ex, "{Loop} failed ({Count}x)", name, failures);
                }
                await DelaySafe(interval(), ct);
            }
        }, ct));
    }

    protected void RunEvery(TimeSpan interval, Func<CancellationToken, Task> tick, string name, bool runImmediately = true) =>
        RunEvery(() => interval, tick, name, runImmediately);

    /// <summary>Serialises commands so two requests (e.g. from Home Assistant and the tray) never interleave.</summary>
    protected async Task RunCommandAsync(string what, Func<Task> action)
    {
        await _commandLock.WaitAsync();
        try
        {
            Log.LogInformation("{Action}", what);
            await action();
        }
        catch (Exception ex) { Log.LogError(ex, "{Action} failed", what); }
        finally { _commandLock.Release(); }
    }

    /// <summary>Like <see cref="RunCommandAsync"/> (serialised with commands) but not logged; for frequent background work.</summary>
    protected async Task RunSilentlyAsync(Func<Task> action)
    {
        await _commandLock.WaitAsync();
        try { await action(); }
        finally { _commandLock.Release(); }
    }

    protected void Publish(string topicSuffix, string value, bool immediate = false) => Bridge.PublishState(topicSuffix, value, immediate);
    protected void Publish(string topicSuffix, bool on, bool immediate = false) => Bridge.PublishState(topicSuffix, on, immediate);

    protected void SetStatus(FeatureState state, string message)
    {
        State = state;
        StatusMessage = message;
    }

    protected static async Task DelaySafe(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) { }
    }
}
