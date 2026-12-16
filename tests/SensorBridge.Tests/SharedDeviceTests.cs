using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Server;
using SensorBridge.Core.Mqtt;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

/// <summary>Two PCs that appear as one device in Home Assistant, against a real broker.</summary>
public class SharedDeviceTests
{
    [Fact]
    public async Task The_pc_in_use_has_the_connection()
    {
        TestSupport.EnsureInitialized();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        await broker.StartAsync();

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

    private static MqttConnection Pc(int port, Func<bool> used)
    {
        // Not saved: the settings file is shared by all tests.
        var settings = new SettingsStore(NullLogger<SettingsStore>.Instance);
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
