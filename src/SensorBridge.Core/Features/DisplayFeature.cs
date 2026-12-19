using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Displays;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

public sealed partial class DisplayFeature(
    FeatureContext context,
    DisplayService displays,
    AudioFeature audio,
    AwayLock away) : FeatureBase<DisplaySettings>(context)
{
    public const string Multiple = "Multiple";

    private bool _manualMode;
    private string? _override;
    private DateTime _overrideUntil;
    private string? _chosen; // the display someone picked last, and until when that beats the order in the settings
    private DateTime _chosenUntil;
    private int _refreshQueued;
    private bool _laptopChosen;
    private readonly PlugInGuard _plugIn = new();
    private DateTime _lastAutoSwitchAt; // last automatic switch (laptop screen or away display)

    public override string Id => "displays";
    public override string DisplayName => "Displays";
    public override string Description => "Switch the active monitor and report which outputs are on.";
    public override string Icon => "Desktop24";

    public DisplayService Service => displays;

    [ObservableProperty] public partial string ActiveDisplay { get; private set; } = "None";
    [ObservableProperty] public partial IReadOnlyList<string> Options { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyDictionary<string, bool> OutputStates { get; private set; } = new Dictionary<string, bool>();
    /// <summary>Multiple mode: picking a display adds it alongside the ones already on.</summary>
    [ObservableProperty] public partial bool MultipleMode { get; private set; }

    protected override DisplaySettings SelectSettings(AppSettings s) => s.Displays;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        displays.Backend = Settings.Backend;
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
            displays.ForgetNames();
            try { await RunSilentlyAsync(() => CheckAsync(immediate: true)); }
            catch (Exception ex) { Log.LogDebug(ex, "Display refresh after change failed"); }
        });
    }

    private async Task CheckAsync(bool immediate = false)
    {
        if (away.IsActive)
        {
            await KeepAwayDisplayAsync();
            AcceptLayout();
        }
        else if (!await UndoPlugInLayoutAsync()) await KeepLaptopScreenOffAsync();
        await RefreshAsync(immediate);
    }

    /// <summary>
    /// Undoes what the desktop did because a display was plugged in or switched on: outside Multiple mode only one
    /// stays on, and in Multiple mode the ones that were on come back.
    /// </summary>
    private async Task<bool> UndoPlugInLayoutAsync()
    {
        // Monitors come and go while the screen is off; compare with how things were before that once it is back on.
        if (Context.Power.StandbySince is not null) return false;
        var s = Settings;
        var (connected, on) = CurrentLayout();
        var chosen = DateTime.UtcNow < _chosenUntil ? _chosen : null;
        // A laptop screen that was chosen on purpose takes its place in the order; otherwise it gives way to any other display.
        var laptop = _laptopChosen ? "" : s.LaptopDisplay;
        if (_plugIn.Check(connected, on, _manualMode, chosen, s.FallbackDisplay, laptop, DateTime.UtcNow) is not { } names) return false;

        var wanted = names.Select(Find).OfType<DisplayEntry>().ToList();
        _lastAutoSwitchAt = DateTime.UtcNow;
        if (!_manualMode)
        {
            Log.LogInformation("A display was plugged in or switched on; showing only {Display} (on now: {On})", string.Join(" + ", names), string.Join(" + ", on));
            // The sound follows a display that takes over; for one that was already in use it is left alone.
            await ShowAsync(wanted, _plugIn.WasInUse(names[0]) ? null : wanted.FirstOrDefault());
            return true;
        }
        Log.LogInformation("The desktop changed the layout when a display was plugged in; switching back to {Displays}", string.Join(" + ", names));
        if (wanted.Any(IsLaptop)) _laptopChosen = true; // it was on before
        await SetActiveAsync(wanted);
        AcceptLayout();
        return true;
    }

    /// <summary>The configured displays that are connected and the ones that are on, in settings order.</summary>
    private (List<string> Connected, List<string> On) CurrentLayout()
    {
        var monitors = displays.GetMonitors();
        // Windows also lists monitors it remembers but that aren't connected now.
        return (Settings.Displays.Where(d => monitors.Any(m => m.IsAvailable && m.Matches(d.MonitorId))).Select(d => d.Name).ToList(),
            Settings.Displays.Where(d => monitors.Any(m => m.IsActive && m.Matches(d.MonitorId))).Select(d => d.Name).ToList());
    }

    private void AcceptLayout()
    {
        var (connected, on) = CurrentLayout();
        _plugIn.Accept(connected, on);
    }

    /// <summary>
    /// The desktop turns the laptop screen on by itself when the only active monitor goes away (e.g. it is
    /// switched off). Unless it was chosen on purpose, switch to another connected display instead.
    /// </summary>
    private async Task KeepLaptopScreenOffAsync()
    {
        var s = Settings;
        if (string.IsNullOrWhiteSpace(s.LaptopDisplay) || _laptopChosen || away.IsActive) return;
        if (_override is not null && DateTime.UtcNow < _overrideUntil) return; // a switch is still settling
        if (DateTime.UtcNow - _lastAutoSwitchAt < TimeSpan.FromSeconds(10)) return;

        var replacement = LaptopScreen.Replacement(s.Displays, displays.GetMonitors(), s.LaptopDisplay, s.FallbackDisplay, _manualMode);
        if (replacement is null) return;
        _lastAutoSwitchAt = DateTime.UtcNow;
        Log.LogInformation("The laptop screen came on; switching to {Displays}", string.Join(" + ", replacement.Select(d => d.Name)));
        await SetActiveAsync(replacement);
    }

    /// <summary>
    /// Away mode locks output to one display, but the desktop can still turn others on by itself (e.g. a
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

        if (_override is not null && DateTime.UtcNow >= _overrideUntil) _override = null;
        var active = ActiveName(_manualMode, _override, states.Where(kv => kv.Value).Select(kv => kv.Key).ToList());

        ActiveDisplay = active;
        OutputStates = states;
        MultipleMode = _manualMode;
        Publish("control/display_device/state", active, immediate);
        Publish("control/active_display/state", active, immediate);
        foreach (var (name, on) in states)
            Publish($"control/display_{Discovery.Slug(name)}/state", on, immediate);
        return Task.CompletedTask;
    }

    /// <summary>
    /// What the Active Display select shows. Manual ("Multiple") mode wins, as in 1.x; otherwise a display that was
    /// just chosen is shown while the switch settles; otherwise whatever is on.
    /// </summary>
    internal static string ActiveName(bool manualMode, string? settling, IReadOnlyList<string> on) =>
        manualMode ? Multiple
        : settling ?? on.Count switch { 0 => "None", 1 => on[0], _ => Multiple };

    /// <summary>
    /// Which displays should be on after turning <paramref name="target"/> on or off, or null to change nothing.
    /// Outside Multiple mode only one display is on: turning one on shows it alone. In Multiple mode a display is
    /// added alongside the ones already on, or removed from them. At least one display always stays on.
    /// </summary>
    internal static IReadOnlyList<string>? PlanOutputs(bool multiple, IReadOnlyList<string> on, string target, bool turnOn)
    {
        var isOn = on.Contains(target, StringComparer.OrdinalIgnoreCase);
        if (turnOn)
        {
            if (!multiple) return [target]; // even if it's already the only one: re-applies it and its audio output
            return isOn ? null : [.. on, target];
        }
        if (!isOn) return null;
        var rest = on.Where(d => !d.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        return rest.Count == 0 ? null : rest;
    }

    /// <summary>The display kept when Multiple mode is turned off: the one turned on most recently, if it's still on.</summary>
    internal static string? KeptAfterMultiple(IReadOnlyList<string> on, string? lastTurnedOn) =>
        lastTurnedOn is not null && on.Contains(lastTurnedOn, StringComparer.OrdinalIgnoreCase) ? lastTurnedOn : on.FirstOrDefault();

    /// <summary>The configured displays that are on right now, in settings order.</summary>
    private List<string> DisplaysOn()
    {
        var monitors = displays.GetMonitors();
        return Settings.Displays.Where(d => monitors.Any(m => m.IsActive && m.Matches(d.MonitorId))).Select(d => d.Name).ToList();
    }

    /// <summary>The display turned on most recently (kept when Multiple mode ends).</summary>
    private string? _lastTurnedOn;

    /// <summary>
    /// Picks a display. Outside Multiple mode it is shown alone; in Multiple mode it is added alongside the others.
    /// "Multiple" turns Multiple mode on (changing nothing on screen), or off again, keeping only the display
    /// turned on most recently.
    /// </summary>
    public Task SelectAsync(string name) => RunCommandAsync($"Active display → {name}", async () =>
    {
        if (away.Blocks("display change", Log)) return;
        if (name.Equals(Multiple, StringComparison.OrdinalIgnoreCase))
        {
            _override = null; // stop reporting the display picked just before (it showed instead of "Multiple" for up to 30 s)
            if (!_manualMode)
            {
                _manualMode = true;
                await RefreshAsync(immediate: true);
                return;
            }
            _manualMode = false;
            if (KeptAfterMultiple(DisplaysOn(), _lastTurnedOn) is { } kept && Find(kept) is { } keep)
                await ShowAsync([keep], keep);
            await RefreshAsync(immediate: true);
            return;
        }
        await TurnOnOrOffAsync(name, turnOn: true);
    });

    /// <summary>
    /// Turns Multiple mode on or off without changing what's on screen (unlike picking "Multiple" in Home Assistant,
    /// which keeps only one display when it ends). The next display picked follows the new mode.
    /// </summary>
    public Task SetMultipleModeAsync(bool on) => RunCommandAsync($"Multiple displays → {(on ? "on" : "off")}", async () =>
    {
        _override = null;
        _manualMode = on;
        await RefreshAsync(immediate: true);
    });

    /// <summary>The Output switches: same rules as picking a display, and in Multiple mode they can also remove one.</summary>
    public Task SetOutputAsync(string name, bool on) => RunCommandAsync($"Display {name} → {(on ? "on" : "off")}", async () =>
    {
        if (away.Blocks("display change", Log)) return;
        await TurnOnOrOffAsync(name, on);
    });

    private async Task TurnOnOrOffAsync(string name, bool turnOn)
    {
        var entry = Find(name);
        if (entry is null) return;

        var plan = PlanOutputs(_manualMode, DisplaysOn(), entry.Name, turnOn);
        if (plan is null)
        {
            if (!turnOn) Log.LogInformation("{Display} stays on: it's the only display that's on, or it's already off", entry.Name);
            await RefreshAsync(immediate: true);
            return;
        }
        var wanted = plan.Select(Find).OfType<DisplayEntry>().ToList();
        _chosen = turnOn ? entry.Name : null;
        _chosenUntil = DateTime.UtcNow.AddSeconds(Settings.SwitchSettleSeconds);
        await ShowAsync(wanted, turnOn ? entry : null);
        await RefreshAsync(immediate: true);
    }

    /// <summary>Shows exactly <paramref name="wanted"/>; audio follows <paramref name="turnedOn"/>, the display just turned on.</summary>
    private async Task ShowAsync(IReadOnlyList<DisplayEntry> wanted, DisplayEntry? turnedOn)
    {
        _laptopChosen = wanted.Any(IsLaptop);
        var shown = await SetActiveAsync(wanted);
        AcceptLayout();
        if (!shown) return;

        // While a single display settles, report it (the desktop takes a moment to show the new layout).
        _override = !_manualMode && wanted.Count == 1 ? wanted[0].Name : null;
        _overrideUntil = DateTime.UtcNow.AddSeconds(Settings.SwitchSettleSeconds);
        if (turnedOn is null) return;
        _lastTurnedOn = turnedOn.Name;
        if (!string.IsNullOrWhiteSpace(turnedOn.AudioSink))
        {
            var sink = turnedOn.AudioSink;
            var delay = Settings.AudioSwitchDelayMs;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay);
                await audio.SelectAsync(sink);
            });
        }
    }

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
        AcceptLayout();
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
        try
        {
            var monitors = displays.GetMonitors();
            var targets = wanted.Select(w =>
                    // Windows also lists monitors it remembers but that aren't connected now.
                    monitors.FirstOrDefault(m => m.Matches(w.MonitorId) && m.IsAvailable)
                    ?? monitors.FirstOrDefault(m => m.Matches(w.MonitorId))
                    ?? throw new DisplayException($"No connected monitor matches '{w.MonitorId}' ({w.Name})."))
                .ToList();
            displays.SetActive(targets);
            return true;
        }
        catch (DisplayException ex)
        {
            Log.LogWarning("Display switch failed: {Message}", ex.Message);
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
