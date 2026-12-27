using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.HomeAssistant;

/// <summary>
/// Everything Home Assistant specific: discovery, availability, state publishing and command routing.
/// Features register entities with <see cref="Register"/> and push values with <see cref="PublishState"/>;
/// they never talk to MQTT directly.
/// </summary>
public sealed partial class HomeAssistantBridge : ObservableObject
{
    private const string BridgeOwner = "bridge";

    // Entities that SensorBridge 1.x created and later dropped.
    private static readonly (string Component, string ObjectId)[] LegacyRemoved = [("sensor", "nvme_temp"), ("sensor", "igpu_temp")];

    private readonly MqttConnection _mqtt;
    private readonly PowerEvents _power;
    private readonly SettingsStore _settings;
    private readonly RuntimeStateStore _runtime;
    private readonly ILogger<HomeAssistantBridge> _log;

    private readonly object _gate = new();
    private readonly Dictionary<string, Registration> _registrations = new();
    private Dictionary<string, CommandBinding> _commandsByTopic = new();
    private readonly ConcurrentDictionary<string, StateEntry> _states = new();
    private readonly HashSet<string> _warnedRetained = [];

    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _flushSignal = new(0, 1);
    private int _flushPending;
    private readonly Dictionary<string, string> _publishedConfigs = new();
    private readonly HashSet<string> _subscribed = [];
    // Entity key → whether the broker has it as available, including entities of another PC that shares this device.
    private readonly Dictionary<string, bool> _available = new();
    private CancellationTokenSource? _cts;
    private Timer? _syncDebounce;
    private bool _startupComplete;
    private bool _legacyCleaned;
    private bool _resetPending;
    private DateTime _lastFullRefresh = DateTime.MinValue;
    private int _transitionToken;
    private string _transitionReason = "";
    private DateTime _transitionBegan;

    public HomeAssistantBridge(MqttConnection mqtt, PowerEvents power, SettingsStore settings, RuntimeStateStore runtime, ILogger<HomeAssistantBridge> log)
    {
        _mqtt = mqtt;
        _power = power;
        _settings = settings;
        _runtime = runtime;
        _log = log;
    }

    /// <summary>True while sleeping/shutting down; Home Assistant sees the device as unavailable.</summary>
    [ObservableProperty] public partial bool InPowerTransition { get; private set; }

    private MqttSettings Mqtt => _settings.Current.Mqtt;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _mqtt.Connected += OnConnectedAsync;
        _mqtt.MessageReceived += OnMessage;
        _power.Suspending += OnSuspending;
        _power.Resumed += OnResumed;
        _power.StandbyEnded += OnStandbyEnded;
        Register(BridgeOwner, [new SensorEntity("bridge_status", "SensorBridge Status", "sensors/bridge_status") { Icon = "mdi:api", StateClass = null }]);
        PublishState("sensors/bridge_status", "Running");
        _ = Task.Run(() => FlushLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        PublishState("sensors/bridge_status", "Offline");
        await FlushAsync(full: false);
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        lock (_gate)
        {
            _syncDebounce?.Dispose();
            _syncDebounce = null;
        }
        _mqtt.Connected -= OnConnectedAsync;
        _mqtt.MessageReceived -= OnMessage;
        _power.Suspending -= OnSuspending;
        _power.Resumed -= OnResumed;
        _power.StandbyEnded -= OnStandbyEnded;
    }

    private void OnSuspending() => BeginPowerTransition("sleep");

    private void OnResumed()
    {
        EndPowerTransition("resume");
        // The old socket rarely survives sleep; reconnect now instead of waiting for the keep-alive to time out.
        _ = _mqtt.RestartAsync();
    }

    /// <summary>Modern Standby has no resume notification; this ends a sleep that was asked for from SensorBridge.</summary>
    private void OnStandbyEnded()
    {
        if (InPowerTransition && _transitionReason == "sleep") OnResumed();
    }

    // ── Registration ──────────────────────────────────────────────────────────

    public void Register(string owner, IReadOnlyList<Entity> entities, IReadOnlyList<CommandBinding>? extraCommands = null)
    {
        lock (_gate)
        {
            _registrations[owner] = new Registration(entities, extraCommands ?? []);
            RebuildCommandsLocked();
        }
        ScheduleSync();
    }

    public void Unregister(string owner)
    {
        lock (_gate)
        {
            if (!_registrations.Remove(owner)) return;
            RebuildCommandsLocked();
        }
        ScheduleSync();
    }

    /// <summary>Until this is called, entities of features that haven't started yet are not removed from Home Assistant.</summary>
    public void MarkStartupComplete()
    {
        _startupComplete = true;
        ScheduleSync();
    }

    public IReadOnlyList<Entity> AllEntities()
    {
        lock (_gate) return _registrations.Values.SelectMany(r => r.Entities).ToList();
    }

    private void RebuildCommandsLocked()
    {
        var map = new Dictionary<string, CommandBinding>(StringComparer.Ordinal);
        foreach (var reg in _registrations.Values)
        {
            foreach (var cmd in reg.Entities.SelectMany(e => e.Commands).Concat(reg.ExtraCommands))
                map[cmd.TopicSuffix] = cmd;
        }
        _commandsByTopic = map;
    }

    // ── State publishing ──────────────────────────────────────────────────────

    /// <summary>Queues a state value. Unchanged values are not re-sent until the next full refresh.</summary>
    public void PublishState(string topicSuffix, string value, bool immediate = false, bool retain = true)
    {
        var entry = _states.GetOrAdd(topicSuffix, _ => new StateEntry());
        lock (entry)
        {
            if (entry.Value == value) return;
            entry.Value = value;
            entry.Retain = retain;
            entry.Dirty = true;
        }
        if (immediate && Interlocked.Exchange(ref _flushPending, 1) == 0)
        {
            try { _flushSignal.Release(); }
            catch (SemaphoreFullException) { }
        }
    }

    public void PublishState(string topicSuffix, bool on, bool immediate = false) =>
        PublishState(topicSuffix, on ? "ON" : "OFF", immediate);

    public void PublishState(string topicSuffix, double value, bool immediate = false) =>
        PublishState(topicSuffix, value.ToString(CultureInfo.InvariantCulture), immediate);

    public void PublishJson(string topicSuffix, object value, bool immediate = false) =>
        PublishState(topicSuffix, JsonSerializer.Serialize(value), immediate);

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _flushSignal.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, Mqtt.PublishIntervalSeconds)), ct);
                Interlocked.Exchange(ref _flushPending, 0);
                var full = DateTime.UtcNow - _lastFullRefresh > TimeSpan.FromSeconds(Math.Max(10, Mqtt.FullRefreshSeconds));
                await FlushAsync(full);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogError(ex, "State flush failed"); }
        }
    }

    private async Task FlushAsync(bool full)
    {
        if (!_mqtt.IsConnected) return;
        if (full) _lastFullRefresh = DateTime.UtcNow;
        foreach (var (suffix, entry) in _states)
        {
            string value;
            bool retain;
            lock (entry)
            {
                if (!entry.Dirty && !full) continue;
                value = entry.Value ?? "";
                retain = entry.Retain;
                entry.Dirty = false;
            }
            if (!await _mqtt.PublishAsync(Discovery.StateTopic(Mqtt, suffix), value, retain))
            {
                lock (entry) entry.Dirty = true;
                return;
            }
        }
    }

    // ── Power transitions ─────────────────────────────────────────────────────

    /// <summary>The PC was asked to sleep or hibernate at this time, but stayed awake.</summary>
    public event Action<DateTime>? SleepFailed;

    /// <summary>Shows the device as unavailable (e.g. before sleeping). Restored by <see cref="EndPowerTransition"/> or the watchdog.</summary>
    public void BeginPowerTransition(string reason, TimeSpan? recoverAfter = null)
    {
        if (!Mqtt.OfflineDuringPowerTransitions) return;
        var token = Interlocked.Increment(ref _transitionToken);
        _transitionReason = reason;
        _transitionBegan = DateTime.UtcNow;
        InPowerTransition = true;
        _log.LogInformation("Power transition started ({Reason}): marking offline", reason);
        _ = PublishPresenceAsync(online: false);

        if (recoverAfter is { } delay)
        {
            _ = Task.Run(async () =>
            {
                // In Modern Standby programs may keep running, and the PC is asleep all the same.
                do await Task.Delay(delay);
                while (_power.StandbySince is not null && Volatile.Read(ref _transitionToken) == token);
                if (InPowerTransition && Volatile.Read(ref _transitionToken) == token)
                {
                    _log.LogWarning("No resume after {Reason} within {Seconds}s; marking online again", reason, (int)delay.TotalSeconds);
                    EndPowerTransition("watchdog");
                }
            });
        }
    }

    public void EndPowerTransition(string reason)
    {
        if (!InPowerTransition) return;
        InPowerTransition = false;
        _log.LogInformation("Power transition ended ({Reason}): marking online", reason);
        if (reason is "watchdog" or "suspend failed" && _transitionReason is ("sleep" or "hibernate")) SleepFailed?.Invoke(_transitionBegan);
        _ = Task.Run(async () =>
        {
            await PublishPresenceAsync(online: true);
            await FlushAsync(full: true);
        });
    }

    private async Task PublishPresenceAsync(bool online)
    {
        await _mqtt.PublishAsync(Discovery.AvailabilityTopic(Mqtt), online ? "online" : "offline", retain: true);
        await _mqtt.PublishAsync(Discovery.StateTopic(Mqtt, "sensors/bridge_status"), online ? "Running" : "Offline", retain: true);
    }

    // ── Connection lifecycle ──────────────────────────────────────────────────

    private async Task OnConnectedAsync()
    {
        lock (_gate)
        {
            _resetPending = true;
            _available.Clear();
        }
        await PublishPresenceAsync(online: !InPowerTransition);
        await _mqtt.SubscribeAsync([HomeAssistantStatusTopic, Discovery.EntityAvailabilityTopic(Mqtt, "+/+")]);
        await SyncAsync();
        await FlushAsync(full: true);
    }

    private string HomeAssistantStatusTopic => $"{Mqtt.DiscoveryPrefix.TrimEnd('/')}/status";

    /// <summary>Call when MQTT settings change: topics and device info may differ, so everything is re-announced.</summary>
    public void ResetPublishedState()
    {
        lock (_gate) _resetPending = true;
        foreach (var entry in _states.Values)
            lock (entry) entry.Dirty = true;
    }

    private void ScheduleSync()
    {
        lock (_gate)
        {
            _syncDebounce ??= new Timer(_ => _ = SyncAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _syncDebounce.Change(300, Timeout.Infinite);
        }
    }

    /// <summary>Brings Home Assistant in line with the registered entities: announce, remove, subscribe.</summary>
    private async Task SyncAsync()
    {
        if (!_mqtt.IsConnected) return;
        await _syncLock.WaitAsync();
        try
        {
            var reannounce = false;
            lock (_gate)
            {
                if (_resetPending)
                {
                    _publishedConfigs.Clear();
                    _subscribed.Clear();
                    _resetPending = false;
                    reannounce = true;
                }
            }
            var mqtt = Mqtt;
            Dictionary<string, string> wanted;
            HashSet<string> keys;
            HashSet<string> commandTopics;
            lock (_gate)
            {
                wanted = _registrations.Values
                    .SelectMany(r => r.Entities)
                    .GroupBy(e => Discovery.ConfigTopic(mqtt, e))
                    .ToDictionary(g => g.Key, g => Discovery.BuildConfig(mqtt, g.First(), _settings.Current.Updates.RepositoryUrl).ToJsonString());
                keys = _registrations.Values.SelectMany(r => r.Entities).Select(Discovery.Key).ToHashSet();
                commandTopics = _commandsByTopic.Keys.Select(k => Discovery.StateTopic(mqtt, k)).ToHashSet();
            }

            foreach (var (topic, payload) in wanted)
            {
                if (_publishedConfigs.TryGetValue(topic, out var existing) && existing == payload) continue;
                if (await _mqtt.PublishAsync(topic, payload, retain: true))
                    _publishedConfigs[topic] = payload;
            }
            foreach (var key in keys)
                await SetAvailableAsync(mqtt, key, true, force: reannounce);

            if (!_legacyCleaned)
            {
                foreach (var (component, objectId) in LegacyRemoved)
                    await _mqtt.PublishAsync(Discovery.ConfigTopic(mqtt, component, objectId), "", retain: true);
                _legacyCleaned = true;
            }

            if (_startupComplete)
            {
                var previous = _runtime.Read(s => s.PublishedDiscoveryTopics.ToList());
                // Entities this PC no longer has, or that only another PC sharing the device has, stay in Home Assistant as
                // unavailable, so they keep their settings there. Ones of an earlier device ID are removed.
                foreach (var stale in previous.Concat(_publishedConfigs.Keys).Distinct().Where(t => !wanted.ContainsKey(t)).ToList())
                {
                    _publishedConfigs.Remove(stale);
                    if (Discovery.KeyFromConfigTopic(mqtt, stale) is { } key)
                    {
                        await SetAvailableAsync(mqtt, key, false);
                        continue;
                    }
                    _log.LogInformation("Removing entity from Home Assistant: {Topic}", stale);
                    await _mqtt.PublishAsync(stale, "", retain: true);
                }
                List<string> missing;
                lock (_gate) missing = _available.Where(a => a.Value && !keys.Contains(a.Key)).Select(a => a.Key).ToList();
                foreach (var key in missing) await SetAvailableAsync(mqtt, key, false);
                var current = wanted.Keys.OrderBy(t => t).ToList();
                if (!previous.OrderBy(t => t).SequenceEqual(current))
                    _runtime.Update(s => s.PublishedDiscoveryTopics = current);
            }

            var toAdd = commandTopics.Where(t => !_subscribed.Contains(t)).ToList();
            var toRemove = _subscribed.Where(t => !commandTopics.Contains(t)).ToList();
            await _mqtt.SubscribeAsync(toAdd);
            await _mqtt.UnsubscribeAsync(toRemove);
            _subscribed.UnionWith(toAdd);
            _subscribed.ExceptWith(toRemove);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Home Assistant discovery sync failed");
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task SetAvailableAsync(MqttSettings mqtt, string key, bool available, bool force = false)
    {
        lock (_gate)
            if (!force && _available.TryGetValue(key, out var known) && known == available) return;
        if (!await _mqtt.PublishAsync(Discovery.EntityAvailabilityTopic(mqtt, key), available ? "online" : "offline", retain: true)) return;
        lock (_gate) _available[key] = available;
        if (!available) _log.LogInformation("{Entity} isn't set up on this PC; showing it as unavailable in Home Assistant", key);
    }

    /// <summary>
    /// What the broker already had for an entity, sent once after connecting. Later messages are ignored: they are our own,
    /// or from a second PC that is connected at the same time, and answering those could go on forever.
    /// </summary>
    private void OnAvailability(string key, MqttMessage message)
    {
        if (!message.Retain || message.Payload.Length == 0) return;
        lock (_gate) if (!_available.TryAdd(key, message.Payload == "online")) return;
        ScheduleSync();
    }

    /// <summary>Deletes the entities from Home Assistant that this PC doesn't have, instead of showing them as unavailable.</summary>
    public async Task<int> RemoveUnavailableEntitiesAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            var mqtt = Mqtt;
            List<string> unavailable;
            lock (_gate)
            {
                var keys = _registrations.Values.SelectMany(r => r.Entities).Select(Discovery.Key).ToHashSet();
                unavailable = _available.Keys.Where(k => !keys.Contains(k)).ToList();
            }
            foreach (var key in unavailable)
            {
                var parts = key.Split('/');
                await _mqtt.PublishAsync(Discovery.ConfigTopic(mqtt, parts[0], parts[1]), "", retain: true);
                await _mqtt.PublishAsync(Discovery.EntityAvailabilityTopic(mqtt, key), "", retain: true);
                lock (_gate) _available.Remove(key);
                _log.LogInformation("Removed entity from Home Assistant: {Entity}", key);
            }
            return unavailable.Count;
        }
        finally { _syncLock.Release(); }
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    private void OnMessage(MqttMessage message)
    {
        var mqtt = Mqtt;
        if (message.Topic == HomeAssistantStatusTopic)
        {
            if (message.Payload.Trim().Equals("online", StringComparison.OrdinalIgnoreCase) && !message.Retain)
            {
                _log.LogInformation("Home Assistant restarted; re-announcing entities");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 4)));
                    lock (_gate) _resetPending = true;
                    await SyncAsync();
                    await FlushAsync(full: true);
                });
            }
            return;
        }

        var prefix = mqtt.ResolvedBaseTopic + "/";
        if (!message.Topic.StartsWith(prefix, StringComparison.Ordinal)) return;
        var suffix = message.Topic[prefix.Length..];
        if (suffix.StartsWith("available/", StringComparison.Ordinal))
        {
            OnAvailability(suffix["available/".Length..], message);
            return;
        }

        CommandBinding? binding;
        lock (_gate) _commandsByTopic.TryGetValue(suffix, out binding);
        if (binding is null) return;

        switch (CommandFilter.Decide(binding, message.Payload, message.Retain, mqtt.AcceptRetainedCommands))
        {
            case CommandDecision.IgnoreRetained:
                bool first;
                lock (_gate) first = _warnedRetained.Add(message.Topic);
                if (first)
                    _log.LogWarning("Ignored a retained command on {Topic} ({Payload}). Use 'Clear retained commands' in Settings → MQTT to remove it.",
                        message.Topic, message.Payload);
                return;
            case CommandDecision.IgnoreWrongPayload:
                _log.LogWarning("Ignored {Topic}: expected payload {Required} but got {Payload}", message.Topic, binding.RequiredPayload, message.Payload);
                return;
        }

        _log.LogInformation("Command {Topic} = {Payload}", suffix, message.Payload);
        _ = Task.Run(async () =>
        {
            try { await binding.Handler(message.Payload); }
            catch (Exception ex) { _log.LogError(ex, "Command {Topic} failed", suffix); }
        });
    }

    /// <summary>Deletes retained messages on every command topic (left behind by scripts or tools).</summary>
    public async Task<int> ClearRetainedCommandsAsync()
    {
        List<string> topics;
        lock (_gate) topics = _commandsByTopic.Keys.Select(k => Discovery.StateTopic(Mqtt, k)).ToList();
        var count = 0;
        foreach (var topic in topics)
            if (await _mqtt.PublishAsync(topic, "", retain: true)) count++;
        lock (_gate) _warnedRetained.Clear();
        _log.LogInformation("Cleared retained messages on {Count} command topics", count);
        return count;
    }

    private sealed record Registration(IReadOnlyList<Entity> Entities, IReadOnlyList<CommandBinding> ExtraCommands);

    private sealed class StateEntry
    {
        public string? Value;
        public bool Retain = true;
        public bool Dirty;
    }
}
