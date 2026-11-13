using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Displays;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class DisplayFeature(
    FeatureContext context,
    DisplayService displays,
    PowerShellDisplayConfig powerShell,
    AudioFeature audio,
    AwayLock away) : FeatureBase<DisplaySettings>(context)
{
    public const string Multiple = "Multiple";

    private bool _manualMode;
    private string? _override;
    private DateTime _overrideUntil;
    private int _refreshQueued;
    private bool _laptopChosen;
    private DateTime _lastAutoSwitchAt; // last automatic switch (laptop screen or away display)

    public override string Id => "displays";
    public override string DisplayName => "Displays";
    public override string Description => "Switch the active monitor and report which outputs are on.";
    public override string Icon => "Desktop24";

    public DisplayService Service => displays;

    [ObservableProperty] public partial string ActiveDisplay { get; private set; } = "None";
    [ObservableProperty] public partial IReadOnlyList<string> Options { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyDictionary<string, bool> OutputStates { get; private set; } = new Dictionary<string, bool>();

    protected override DisplaySettings SelectSettings(AppSettings s) => s.Displays;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        Options = [.. Settings.Displays.Select(d => d.Name), Multiple];
        Context.Power.DisplaySettingsChanged += OnDisplaySettingsChanged;
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ => RunSilentlyAsync(() => CheckAsync()), "Display refresh");
        return Task.CompletedTask;
    }

    protected override Task OnStopAsync()
    {
        Context.Power.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        return Task.CompletedTask;
    }

    private void OnDisplaySettingsChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            Interlocked.Exchange(ref _refreshQueued, 0);
            try { await RunSilentlyAsync(() => CheckAsync(immediate: true)); }
            catch (Exception ex) { Log.LogDebug(ex, "Display refresh after change failed"); }
        });
    }

    private async Task CheckAsync(bool immediate = false)
    {
        if (away.IsActive) await KeepAwayDisplayAsync();
        else await KeepLaptopScreenOffAsync();
        await RefreshAsync(immediate);
    }

    /// <summary>
    /// Windows turns the laptop screen on by itself when the only active monitor goes away (e.g. it is
    /// switched off). Unless it was chosen on purpose, switch to another connected display instead.
    /// </summary>
    private async Task KeepLaptopScreenOffAsync()
    {
        var s = Settings;
        if (string.IsNullOrWhiteSpace(s.LaptopDisplay) || _laptopChosen || away.IsActive) return;
        if (_override is not null && DateTime.UtcNow < _overrideUntil) return; // a switch is still settling
        if (DateTime.UtcNow - _lastAutoSwitchAt < TimeSpan.FromSeconds(10)) return;

        var replacement = LaptopScreen.Replacement(s.Displays, displays.GetMonitors(), s.LaptopDisplay, s.FallbackDisplay);
        if (replacement is null) return;
        _lastAutoSwitchAt = DateTime.UtcNow;
        Log.LogInformation("The laptop screen came on; switching to {Displays}", string.Join(" + ", replacement.Select(d => d.Name)));
        await SetActiveAsync(replacement);
    }

    /// <summary>
    /// Away mode locks output to one display, but Windows can still turn others on by itself (e.g. a
    /// monitor that is switched on gets its old layout back). Switch back to the away display when it does.
    /// </summary>
    private async Task KeepAwayDisplayAsync()
    {
        var entry = Settings.Displays.FirstOrDefault(d => d.Name.Equals(away.Display, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return;
        if (_override is not null && DateTime.UtcNow < _overrideUntil) return; // a switch is still settling
        if (DateTime.UtcNow - _lastAutoSwitchAt < TimeSpan.FromSeconds(10)) return;

        var monitors = displays.GetMonitors();
        if (!DisplayLock.NeedsSwitch(Settings.Displays, monitors, entry)) return;
        _lastAutoSwitchAt = DateTime.UtcNow;
        var others = Settings.Displays.Where(d => d != entry && monitors.Any(m => m.IsActive && m.Matches(d.MonitorId)));
        Log.LogInformation("Away mode: {Displays} came on; switching back to {Display}", string.Join(" + ", others.Select(d => d.Name)), entry.Name);
        await SetActiveAsync([entry], allowFallback: false);
    }

    public Task RefreshAsync(bool immediate = false)
    {
        var monitors = displays.GetMonitors();
        var states = Settings.Displays.ToDictionary(
            d => d.Name,
            d => monitors.Any(m => m.IsActive && m.Matches(d.MonitorId)));

        string active;
        if (_override is not null && DateTime.UtcNow < _overrideUntil) active = _override;
        else
        {
            _override = null;
            var on = states.Where(kv => kv.Value).Select(kv => kv.Key).ToList();
            active = _manualMode ? Multiple : on.Count switch { 0 => "None", 1 => on[0], _ => Multiple };
        }

        ActiveDisplay = active;
        OutputStates = states;
        Publish("control/display_device/state", active, immediate);
        Publish("control/active_display/state", active, immediate);
        foreach (var (name, on) in states)
            Publish($"control/display_{Discovery.Slug(name)}/state", on, immediate);
        return Task.CompletedTask;
    }

    /// <summary>Shows only the named display ("Multiple" switches to manual mode and changes nothing).</summary>
    public Task SelectAsync(string name) => RunCommandAsync($"Active display → {name}", async () =>
    {
        if (away.Blocks("display change", Log)) return;
        if (name.Equals(Multiple, StringComparison.OrdinalIgnoreCase))
        {
            _manualMode = true;
            await RefreshAsync(immediate: true);
            return;
        }
        _manualMode = false;
        var entry = Find(name);
        if (entry is null) return;
        _laptopChosen = IsLaptop(entry);

        if (await SetActiveAsync([entry]))
        {
            _override = entry.Name;
            _overrideUntil = DateTime.UtcNow.AddSeconds(Settings.SwitchSettleSeconds);
            if (!string.IsNullOrWhiteSpace(entry.AudioSink))
            {
                var sink = entry.AudioSink;
                var delay = Settings.AudioSwitchDelayMs;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delay);
                    await audio.SelectAsync(sink);
                });
            }
        }
        await RefreshAsync(immediate: true);
    });

    /// <summary>Turns one output on or off, leaving the others as they are.</summary>
    public Task SetOutputAsync(string name, bool on) => RunCommandAsync($"Display {name} → {(on ? "on" : "off")}", async () =>
    {
        if (away.Blocks("display change", Log)) return;
        var entry = Find(name);
        if (entry is null) return;

        var monitors = displays.GetMonitors();
        var desired = Settings.Displays
            .Where(d => d.Name == entry.Name ? on : monitors.Any(m => m.IsActive && m.Matches(d.MonitorId)))
            .ToList();
        if (desired.Count == 0)
        {
            Log.LogWarning("Can't turn off {Display}: it is the only display that's on", name);
            return;
        }
        _override = null;
        _laptopChosen = desired.Any(IsLaptop);
        await SetActiveAsync(desired);
        await RefreshAsync(immediate: true);
    });

    /// <summary>Used by away mode, which is allowed to change displays while the away lock is on.</summary>
    internal Task ShowOnlyAsync(string name) => RunCommandAsync($"Away mode display → {name}", async () =>
    {
        _manualMode = false;
        _laptopChosen = false;
        if (Find(name) is { } entry && await SetActiveAsync([entry]))
        {
            _override = entry.Name;
            _overrideUntil = DateTime.UtcNow.AddSeconds(Settings.SwitchSettleSeconds);
        }
        await RefreshAsync(immediate: true);
    });

    private DisplayEntry? Find(string name)
    {
        var entry = Settings.Displays.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (entry is null) Log.LogWarning("Unknown display {Display}", name);
        return entry;
    }

    private bool IsLaptop(DisplayEntry entry) => entry.Name.Equals(Settings.LaptopDisplay.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<bool> SetActiveAsync(IReadOnlyList<DisplayEntry> wanted, bool allowFallback = true)
    {
        var backend = Settings.Backend;
        if (backend != DisplayBackend.PowerShellModule)
        {
            try
            {
                var monitors = displays.GetMonitors();
                var targets = wanted.Select(w =>
                        monitors.FirstOrDefault(m => m.Matches(w.MonitorId) && m.IsAvailable)
                        ?? monitors.FirstOrDefault(m => m.Matches(w.MonitorId))
                        ?? throw new DisplayException($"Windows doesn't know a monitor matching '{w.MonitorId}' ({w.Name})."))
                    .ToList();
                displays.SetActive(targets);
                return true;
            }
            catch (DisplayException ex)
            {
                Log.LogWarning("Display switch failed: {Message}", ex.Message);
                if (backend == DisplayBackend.Native) return false;
            }
        }

        if (await powerShell.IsInstalledAsync())
        {
            try
            {
                var others = Settings.Displays.Except(wanted).Select(d => d.MonitorId).ToList();
                await powerShell.SetActiveAsync(wanted.Select(w => w.MonitorId).ToList(), others);
                return true;
            }
            catch (DisplayException ex)
            {
                Log.LogWarning("DisplayConfig module switch failed: {Message}", ex.Message);
            }
        }

        // Extending to everything would turn the laptop screen on too, so prefer the fallback display.
        if (allowFallback && !string.IsNullOrWhiteSpace(Settings.LaptopDisplay + Settings.FallbackDisplay)
            && LaptopScreen.Alternative(Settings.Displays, displays.GetMonitors(), Settings.LaptopDisplay, Settings.FallbackDisplay) is { } alternative
            && !wanted.Contains(alternative))
        {
            Log.LogWarning("Switching to {Display} instead", alternative.Name);
            await SetActiveAsync([alternative], allowFallback: false);
            return false;
        }

        Log.LogWarning("Falling back to extending the desktop to all displays");
        displays.ExtendAll();
        return false;
    }

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("display_device", "Display Device", "control/display_device/state") { Icon = "mdi:monitor", StateClass = null };
        yield return new SelectEntity("active_display", "Active Display", [.. Settings.Displays.Select(d => d.Name), Multiple],
            "control/active_display/set", "control/active_display/state", SelectAsync) { Icon = "mdi:monitor-star" };
        foreach (var display in Settings.Displays)
        {
            var slug = Discovery.Slug(display.Name);
            var name = display.Name;
            yield return new SwitchEntity($"display_{slug}", $"Output - {name}", $"control/display_{slug}/set", $"control/display_{slug}/state",
                on => SetOutputAsync(name, on)) { Icon = "mdi:monitor" };
        }
    }
}
