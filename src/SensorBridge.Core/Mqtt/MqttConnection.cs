using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Mqtt;

public enum MqttConnectionState { Disabled, Connecting, Connected, Disconnected, Error }

public sealed record MqttMessage(string Topic, string Payload, bool Retain);

/// <summary>
/// Owns the broker connection: connects, reconnects with backoff, and reports why a
/// connection was lost. Knows nothing about Home Assistant; see HomeAssistantBridge for that.
/// </summary>
public sealed partial class MqttConnection : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly ILogger<MqttConnection> _log;
    private readonly MqttClientFactory _factory = new();
    private readonly object _gate = new();

    private IMqttClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly Queue<DateTime> _shortSessions = new();

    public MqttConnection(SettingsStore settings, ILogger<MqttConnection> log)
    {
        _settings = settings;
        _log = log;
    }

    [ObservableProperty] public partial MqttConnectionState State { get; private set; } = MqttConnectionState.Disconnected;
    [ObservableProperty] public partial string StatusText { get; private set; } = "Not connected";

    /// <summary>Time since the last input on this PC, or null if unknown. Replaced in tests.</summary>
    internal Func<CancellationToken, Task<TimeSpan?>>? IdleTime { get; set; }

    public bool IsConnected => _client?.IsConnected == true;

    public string AvailabilityTopic => _settings.Current.Mqtt.ResolvedBaseTopic + "/status";

    /// <summary>Raised after every successful (re)connection, before normal publishing resumes.</summary>
    public event Func<Task>? Connected;

    public event Action<MqttMessage>? MessageReceived;

    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false }) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loop = Task.Run(() => RunAsync(token));
        }
    }

    /// <summary>Publishes "offline", disconnects cleanly and stops reconnecting.</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            cts = _cts;
            loop = _loop;
            _cts = null;
            _loop = null;
        }
        if (cts is null) return;

        var client = _client;
        if (client?.IsConnected == true)
        {
            try
            {
                await PublishAsync(AvailabilityTopic, "offline", retain: true);
                await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build()).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Error while disconnecting");
            }
        }

        await cts.CancelAsync();
        if (loop is not null)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
        }
        cts.Dispose();
        SetState(_settings.Current.Mqtt.Enabled ? MqttConnectionState.Disconnected : MqttConnectionState.Disabled,
                 _settings.Current.Mqtt.Enabled ? "Not connected" : "MQTT is turned off");
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        Start();
    }

    public async Task<bool> PublishAsync(string topic, string payload, bool retain, CancellationToken ct = default)
    {
        var client = _client;
        if (client is null || !client.IsConnected) return false;
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        try
        {
            await client.PublishAsync(message, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Publish to {Topic} failed", topic);
            return false;
        }
    }

    public async Task SubscribeAsync(IReadOnlyCollection<string> topics)
    {
        var client = _client;
        if (client is null || !client.IsConnected || topics.Count == 0) return;
        var builder = _factory.CreateSubscribeOptionsBuilder();
        foreach (var topic in topics)
            builder.WithTopicFilter(f => f.WithTopic(topic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        await client.SubscribeAsync(builder.Build());
    }

    public async Task UnsubscribeAsync(IReadOnlyCollection<string> topics)
    {
        var client = _client;
        if (client is null || !client.IsConnected || topics.Count == 0) return;
        var builder = _factory.CreateUnsubscribeOptionsBuilder();
        foreach (var topic in topics) builder.WithTopicFilter(topic);
        await client.UnsubscribeAsync(builder.Build());
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        var connectFailures = 0;
        string? lastConnectError = null;
        string? lastFlapError = null;
        while (!ct.IsCancellationRequested)
        {
            var settings = _settings.Current.Mqtt;
            if (!settings.Enabled)
            {
                SetState(MqttConnectionState.Disabled, "MQTT is turned off");
                return;
            }

            var client = _factory.CreateMqttClient();
            var disconnected = new TaskCompletionSource<MqttClientDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.DisconnectedAsync += e =>
            {
                disconnected.TrySetResult(e);
                return Task.CompletedTask;
            };
            client.ApplicationMessageReceivedAsync += e =>
            {
                var m = e.ApplicationMessage;
                MessageReceived?.Invoke(new MqttMessage(m.Topic, m.ConvertPayloadToString() ?? "", m.Retain));
                return Task.CompletedTask;
            };

            // Keep Error state across retries so the UI and tray don't oscillate Connecting ↔ Error on every backoff tick.
            if (State != MqttConnectionState.Error)
                SetState(MqttConnectionState.Connecting, $"Connecting to {settings.Host}:{settings.Port}…");
            try
            {
                await client.ConnectAsync(BuildOptions(settings), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                client.Dispose();
                return;
            }
            catch (Exception ex)
            {
                client.Dispose();
                var connectError = ex.InnerException?.Message ?? ex.Message;
                connectFailures++;
                SetState(MqttConnectionState.Error, $"Can't connect to {settings.Host}:{settings.Port}: {connectError}");
                if (connectFailures == 1 || connectError != lastConnectError || connectFailures % 30 == 0)
                    _log.LogWarning("MQTT connect to {Host}:{Port} failed ({Count}x): {Reason}. Retrying in {Delay}s",
                        settings.Host, settings.Port, connectFailures, connectError, (int)backoff.TotalSeconds);
                else
                    _log.LogDebug("MQTT connect to {Host}:{Port} failed ({Count}x): {Reason}. Retrying in {Delay}s",
                        settings.Host, settings.Port, connectFailures, connectError, (int)backoff.TotalSeconds);
                lastConnectError = connectError;
                if (!await DelayAsync(backoff, ct)) return;
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
                continue;
            }

            var connectedAt = DateTime.UtcNow;
            _client = client;
            backoff = TimeSpan.FromSeconds(1);
            connectFailures = 0;
            lastConnectError = null;
            SetState(MqttConnectionState.Connected, $"Connected to {settings.Host}:{settings.Port}");
            _log.LogInformation("MQTT connected to {Host}:{Port} as {ClientId}", settings.Host, settings.Port, settings.EffectiveClientId);

            await RaiseConnectedAsync();

            MqttClientDisconnectedEventArgs? lost = null;
            try
            {
                lost = await disconnected.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // StopAsync handles the clean disconnect.
            }

            _client = null;
            client.Dispose();
            if (ct.IsCancellationRequested) return;

            var delay = TimeSpan.FromSeconds(2);
            var reason = lost?.ReasonString ?? lost?.Exception?.Message ?? lost?.Reason.ToString() ?? "unknown";
            var flapping = IsFlapping(connectedAt);
            // MQTT 5 brokers say when it was a takeover; with 3.1.1 repeated drops are the only sign.
            var takenOver = flapping && settings.Protocol == MqttProtocol.V311;
            if (lost?.Reason == MqttClientDisconnectReason.SessionTakenOver)
            {
                lastFlapError = null;
                SetState(MqttConnectionState.Disconnected, $"Another PC is connected as '{settings.EffectiveClientId}'. This one takes over again when you use it.");
                _log.LogInformation("Another PC connected as {ClientId}; staying offline until this one is used", settings.EffectiveClientId);
                if (!await WaitUntilUsedAsync(ct)) return;
                continue;
            }
            if (!takenOver && flapping)
            {
                delay = TimeSpan.FromSeconds(30);
                var message = $"The broker keeps closing the connection ({reason})";
                SetState(MqttConnectionState.Error, message);
                if (lastFlapError != message) _log.LogError("The MQTT broker keeps closing the connection: {Reason}", reason);
                else _log.LogDebug("The MQTT broker keeps closing the connection: {Reason}", reason);
                lastFlapError = message;
            }
            else if (takenOver)
            {
                delay = TimeSpan.FromSeconds(30);
                var message = $"Another MQTT client using the ID '{settings.EffectiveClientId}' keeps taking over the connection. " +
                              "Make sure only one copy of SensorBridge (or anything else with that client ID) is running.";
                SetState(MqttConnectionState.Error, message);
                if (lastFlapError != message) _log.LogError("{Message}", message);
                else _log.LogDebug("{Message}", message);
                lastFlapError = message;
            }
            else
            {
                lastFlapError = null;
                SetState(MqttConnectionState.Disconnected, $"Disconnected ({reason}), reconnecting…");
                _log.LogWarning("MQTT disconnected: {Reason}", reason);
            }
            if (!await DelayAsync(delay, ct)) return;
        }
    }

    /// <summary>
    /// Two PCs can share one device in Home Assistant, so they use the same client ID and the broker keeps only the
    /// newest connection. Reconnecting straight away would take it back from the PC in use, so wait for input here.
    /// </summary>
    private async Task<bool> WaitUntilUsedAsync(CancellationToken ct)
    {
        var takenOverAt = DateTime.UtcNow;
        using var monitor = new IdleMonitor(_log);
        var idleTime = IdleTime ?? monitor.IdleTimeAsync;
        try
        {
            await idleTime(ct); // on Wayland the first answer only starts the measuring
            await Task.Delay(TakeBackAfter, ct);
            while (true)
            {
                if (await idleTime(ct) is not { } idle)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct); // this desktop can't tell
                    return true;
                }
                if (DateTime.UtcNow - idle > takenOverAt + TimeSpan.FromSeconds(1)) return true;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Keeps two PCs that are both being used from swapping the connection back and forth all the time.</summary>
    internal TimeSpan TakeBackAfter { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>MQTT 3.1.1 brokers just drop the old connection on takeover, so detect the pattern instead.</summary>
    private bool IsFlapping(DateTime connectedAt)
    {
        var now = DateTime.UtcNow;
        if (now - connectedAt > TimeSpan.FromSeconds(15)) return false;
        _shortSessions.Enqueue(now);
        while (_shortSessions.Count > 0 && now - _shortSessions.Peek() > TimeSpan.FromMinutes(2)) _shortSessions.Dequeue();
        return _shortSessions.Count >= 3;
    }

    private MqttClientOptions BuildOptions(MqttSettings s)
    {
        // MQTT 5: keep the session for 2 minutes so commands sent while we reconnect (e.g. just after the PC
        // wakes) are delivered instead of dropped. Short enough that nothing stale arrives after a long sleep.
        // MQTT 3.1.1 has no session expiry, so it keeps a clean session.
        var persistent = s.Protocol == MqttProtocol.V500;
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(s.Host.Trim(), s.Port)
            .WithClientId(s.EffectiveClientId)
            .WithCleanSession(!persistent)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithProtocolVersion(s.Protocol == MqttProtocol.V500 ? MqttProtocolVersion.V500 : MqttProtocolVersion.V311)
            .WithWillTopic(s.ResolvedBaseTopic + "/status")
            .WithWillPayload("offline")
            .WithWillRetain(true)
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);

        if (persistent)
            builder.WithSessionExpiryInterval(120);

        if (!string.IsNullOrEmpty(s.Username))
            builder.WithCredentials(s.Username, s.Password);

        if (s.UseTls)
        {
            builder.WithTlsOptions(o =>
            {
                o.UseTls();
                if (s.AllowUntrustedCertificates) o.WithCertificateValidationHandler(_ => true);
            });
        }
        return builder.Build();
    }

    private async Task RaiseConnectedAsync()
    {
        if (Connected is null) return;
        foreach (var handler in Connected.GetInvocationList().Cast<Func<Task>>())
        {
            try { await handler(); }
            catch (Exception ex) { _log.LogError(ex, "Error in MQTT connected handler"); }
        }
    }

    private void SetState(MqttConnectionState state, string text)
    {
        State = state;
        StatusText = text;
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
