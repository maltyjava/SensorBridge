using Microsoft.Extensions.Logging.Abstractions;
using SensorBridge.Core;
using SensorBridge.Core.Audio;
using SensorBridge.Core.Displays;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

internal static class TestSupport
{
    static TestSupport()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SensorBridgeTests", Guid.NewGuid().ToString("N"));
        AppPaths.Initialize(dir);
    }

    public static void EnsureInitialized() { }

    /// <summary>Settings equivalent to the SensorBridge 1.x config.py on the bedroom PC.</summary>
    public static AppSettings LegacyEquivalent()
    {
        var s = new AppSettings();
        s.Mqtt.Host = "broker.local";
        s.Mqtt.DeviceId = "bedroom_pc";
        s.Mqtt.DeviceName = "Bedroom PC";
        s.Mqtt.Model = "HP Omen Max 16";
        s.Mqtt.Manufacturer = "HP";
        s.Displays.Displays =
        [
            new() { Name = "Internal", MonitorId = "BOE0B67", AudioSink = "Internal" },
            new() { Name = "Monitor", MonitorId = "XXX3400", AudioSink = "Monitor" },
            new() { Name = "TV", MonitorId = "GSMC0C8", AudioSink = "TV" },
            new() { Name = "Virtual", MonitorId = "TCT0270", AudioSink = "Virtual" },
        ];
        s.Audio.Sinks =
        [
            new() { Name = "Internal", Match = "Speaker (Realtek(R) Audio)" },
            new() { Name = "Monitor", Match = "Speakers (AB13X USB Audio)" },
            new() { Name = "TV", Match = "LG TV SSCR2 (NVIDIA High Definition Audio)" },
            new() { Name = "Virtual", Match = "Speakers (Steam Streaming Speakers)" },
        ];
        s.Sqm.Enabled = true;
        s.Cooler.Enabled = true;
        return s;
    }

    public sealed record Graph(SettingsStore Settings, HomeAssistantBridge Bridge, IReadOnlyList<IFeature> Features);

    /// <summary>Test classes run in parallel, but all share one settings file.</summary>
    private static readonly object SettingsFile = new();

    /// <summary>Builds every feature against the given settings without starting anything.</summary>
    public static Graph BuildFeatures(AppSettings settings)
    {
        EnsureInitialized();
        SettingsStore store;
        lock (SettingsFile)
        {
            store = new SettingsStore(NullLogger<SettingsStore>.Instance);
            store.Save(settings);
        }
        var runtime = new RuntimeStateStore(NullLogger<RuntimeStateStore>.Instance);
        var power = new PowerEvents(NullLogger<PowerEvents>.Instance);
        var mqtt = new MqttConnection(store, NullLogger<MqttConnection>.Instance);
        var bridge = new HomeAssistantBridge(mqtt, power, store, runtime, NullLogger<HomeAssistantBridge>.Instance);
        var context = new FeatureContext(store, runtime, bridge, power, NullLoggerFactory.Instance);
        var monitor = new HardwareMonitor(store, power, NullLogger<HardwareMonitor>.Instance);
        var away = new AwayLock();
        var audioService = new AudioService(NullLogger<AudioService>.Instance);
        var audio = new AudioFeature(context, audioService, away);
        var display = new DisplayFeature(context, new DisplayService(NullLogger<DisplayService>.Instance), audio, away);

        IFeature[] features =
        [
            new HardwareFeature(context, monitor),
            audio,
            display,
            new AwayModeFeature(context, display, audio, away),
            new MediaFeature(context, audioService),
            new IdleFeature(context),
            new PowerProfileFeature(context),
            new LaptopFansFeature(context, monitor),
            new PcPowerFeature(context),
            new KeepAwakeFeature(context),
            new StreamingFeature(context),
            new SqmFeature(context),
            new CoolerFeature(context, monitor),
        ];
        return new Graph(store, bridge, features);
    }
}
