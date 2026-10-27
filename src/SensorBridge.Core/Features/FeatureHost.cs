using Microsoft.Extensions.Logging;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.Features;

/// <summary>Starts enabled features and keeps them in step with settings changes.</summary>
public sealed class FeatureHost(
    IEnumerable<IFeature> features,
    SettingsStore settings,
    HomeAssistantBridge bridge,
    MqttConnection mqtt,
    ILogger<FeatureHost> log)
{
    private readonly SemaphoreSlim _changeLock = new(1, 1);

    public IReadOnlyList<IFeature> Features { get; } = features.ToList();

    public T Get<T>() where T : IFeature => Features.OfType<T>().Single();

    public async Task StartAsync()
    {
        settings.Changed += OnSettingsChanged;
        bridge.Start();
        mqtt.Start();

        // In parallel: hardware sensors can take a while to open and shouldn't hold up everything else.
        await Task.WhenAll(Features.Select(f => f.IsEnabledIn(settings.Current)
            ? Task.Run(f.StartAsync)
            : f.StopAsync(removeEntities: false)));
        bridge.MarkStartupComplete();
        log.LogInformation("Started {Count} of {Total} features", Features.Count(f => f.IsRunning), Features.Count);
    }

    public async Task StopAsync()
    {
        settings.Changed -= OnSettingsChanged;
        foreach (var feature in Features.Reverse())
            await feature.StopAsync(removeEntities: false);
        await bridge.StopAsync();
        await mqtt.StopAsync();
    }

    public IReadOnlyList<string> SetEnabled(IFeature feature, bool enabled) =>
        settings.Update(s => feature.SetEnabled(s, enabled));

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e) =>
        _ = Task.Run(() => ApplyAsync(e.Old, e.New));

    private async Task ApplyAsync(AppSettings old, AppSettings now)
    {
        await _changeLock.WaitAsync();
        try
        {
            if (!Json.SameContent(old.Mqtt, now.Mqtt))
            {
                log.LogInformation("MQTT settings changed; reconnecting");
                bridge.ResetPublishedState();
                await mqtt.RestartAsync();
            }

            foreach (var feature in Features)
            {
                var was = feature.IsEnabledIn(old);
                var isNow = feature.IsEnabledIn(now);
                if (!was && isNow)
                {
                    log.LogInformation("Enabling {Feature}", feature.DisplayName);
                    await feature.StartAsync();
                }
                else if (was && !isNow)
                {
                    log.LogInformation("Disabling {Feature}", feature.DisplayName);
                    await feature.StopAsync(removeEntities: true);
                }
                else if (isNow && feature.SettingsDiffer(old, now) && !feature.TryApplyLive(old, now))
                {
                    log.LogInformation("Restarting {Feature} with new settings", feature.DisplayName);
                    await feature.StopAsync(removeEntities: false);
                    await feature.StartAsync();
                }
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Applying settings failed");
        }
        finally
        {
            _changeLock.Release();
        }
    }
}
