using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Server;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

/// <summary>Two PCs that appear as one device in Home Assistant, against a real broker.</summary>
public class SharedDeviceTests
{
    [Fact]
    public async Task The_pc_in_use_has_the_connection()
    {
        TestSupport.EnsureInitialized();
        var (broker, port) = await StartBrokerAsync();
        using var _ = broker;

        var usedA = false;
        var a = Pc(port, () => usedA);
        var b = Pc(port, () => false);
        try
        {
            a.Start();
            await Until(() => a.State == MqttConnectionState.Connected);
            b.Start();
            await Until(() => b.State == MqttConnectionState.Connected && a.State == MqttConnectionState.Disconnected);

            // A isn't being used, so it leaves the connection with B.
            await Task.Delay(2500);
            Assert.Equal(MqttConnectionState.Disconnected, a.State);
            Assert.True(b.IsConnected);

            usedA = true;
            await Until(() => a.IsConnected && b.State == MqttConnectionState.Disconnected);
        }
        finally
        {
            await a.StopAsync();
            await b.StopAsync();
            await broker.StopAsync();
        }
    }

    [Fact]
    public async Task Entities_only_the_other_pc_has_are_unavailable_but_not_removed()
    {
        TestSupport.EnsureInitialized();
        var (broker, port) = await StartBrokerAsync();
        using var _ = broker;
        async Task<string?> Retained(string topic) =>
            (await broker.GetRetainedMessagesAsync()).FirstOrDefault(m => m.Topic == topic) is { } m ? m.ConvertPayloadToString() : null;
        Task<string?> Available(string entity) => Retained($"sensor_bridge/shared_pc/available/switch/{entity}");
        const string VirtualConfig = "homeassistant/switch/shared_pc/display_virtual/config";

        var withDongle = Bridge(port, "display_monitor", "display_virtual");
        await withDongle.Mqtt.StartAndWait();
        await Until(async () => await Available("display_virtual") == "online" && await Retained(VirtualConfig) is not null);
        await withDongle.Mqtt.StopAsync();

        var without = Bridge(port, "display_monitor");
        await without.Mqtt.StartAndWait();
        await Until(async () => await Available("display_virtual") == "offline");
        Assert.Equal("online", await Available("display_monitor"));
        Assert.NotNull(await Retained(VirtualConfig));
        await without.Mqtt.StopAsync();

        await withDongle.Mqtt.StartAndWait();
        await Until(async () => await Available("display_virtual") == "online");
        // No longer set up: unavailable until it is removed on purpose.
        withDongle.Bridge.Unregister("test");
        await Until(async () => await Available("display_virtual") == "offline");
        Assert.NotNull(await Retained(VirtualConfig));
        Assert.Equal(2, await withDongle.Bridge.RemoveUnavailableEntitiesAsync());
        Assert.Null(await Retained(VirtualConfig));
        await withDongle.Mqtt.StopAsync();
        await broker.StopAsync();
    }

    private static (MqttConnection Mqtt, HomeAssistantBridge Bridge) Bridge(int port, params string[] switches)
    {
        var mqtt = Pc(port, () => false, out var settings);
        var bridge = new HomeAssistantBridge(mqtt, new PowerEvents(NullLogger<PowerEvents>.Instance), settings,
            new RuntimeStateStore(NullLogger<RuntimeStateStore>.Instance), NullLogger<HomeAssistantBridge>.Instance);
        bridge.Start();
        bridge.Register("test", [.. switches.Select(s => new SwitchEntity(s, s, $"control/{s}/set", $"control/{s}/state", _ => Task.CompletedTask))]);
        bridge.MarkStartupComplete();
        return (mqtt, bridge);
    }

    private static async Task<(MqttServer Broker, int Port)> StartBrokerAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        await broker.StartAsync();
        return (broker, port);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200 && !await condition(); i++) await Task.Delay(50);
        Assert.True(await condition());
    }

    private static MqttConnection Pc(int port, Func<bool> used) => Pc(port, used, out _);

    private static MqttConnection Pc(int port, Func<bool> used, out SettingsStore settings)
    {
        // Not saved: the settings file is shared by all tests.
        settings = new SettingsStore(NullLogger<SettingsStore>.Instance);
        settings.Current.Mqtt.Host = "127.0.0.1";
        settings.Current.Mqtt.Port = port;
        settings.Current.Mqtt.Enabled = true;
        settings.Current.Mqtt.UseTls = false;
        settings.Current.Mqtt.Protocol = MqttProtocol.V500;
        settings.Current.Mqtt.DeviceId = "shared_pc";
        settings.Current.Mqtt.ClientId = "";
        return new MqttConnection(settings, NullLogger<MqttConnection>.Instance)
        {
            IdleTime = _ => Task.FromResult<TimeSpan?>(used() ? TimeSpan.Zero : TimeSpan.FromHours(1)),
            TakeBackAfter = TimeSpan.FromMilliseconds(100),
        };
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }
}

internal static class MqttTestExtensions
{
    public static async Task StartAndWait(this MqttConnection mqtt)
    {
        mqtt.Start();
        for (var i = 0; i < 200 && !mqtt.IsConnected; i++) await Task.Delay(50);
        Assert.True(mqtt.IsConnected);
    }
}
