using System.Text.Json.Nodes;
using SensorBridge.Core.Settings;

namespace SensorBridge.Core.HomeAssistant;

/// <summary>Builds MQTT discovery topics and payloads. Pure functions, so they are easy to test.</summary>
public static class Discovery
{
    public static string BaseTopic(MqttSettings s) => s.ResolvedBaseTopic;

    public static string StateTopic(MqttSettings s, string suffix) => $"{s.ResolvedBaseTopic}/{suffix}";

    public static string AvailabilityTopic(MqttSettings s) => $"{s.ResolvedBaseTopic}/status";

    public static string ConfigTopic(MqttSettings s, string component, string objectId) =>
        $"{s.DiscoveryPrefix.TrimEnd('/')}/{component}/{s.DeviceId}/{objectId}/config";

    public static string ConfigTopic(MqttSettings s, Entity e) => ConfigTopic(s, e.Component, e.ObjectId);

    public static JsonObject BuildConfig(MqttSettings s, Entity e, string? supportUrl = null)
    {
        var device = new JsonObject
        {
            ["identifiers"] = new JsonArray(s.DeviceId),
            ["name"] = s.DeviceName,
            ["sw_version"] = AppInfo.Version,
        };
        if (!string.IsNullOrWhiteSpace(s.Model)) device["model"] = s.Model;
        if (!string.IsNullOrWhiteSpace(s.Manufacturer)) device["manufacturer"] = s.Manufacturer;

        var origin = new JsonObject { ["name"] = AppInfo.Name, ["sw_version"] = AppInfo.Version };
        if (!string.IsNullOrWhiteSpace(supportUrl)) origin["support_url"] = supportUrl;

        var config = new JsonObject
        {
            ["name"] = e.Name,
            ["unique_id"] = $"{s.DeviceId}_{e.ObjectId}",
            ["device"] = device,
            ["origin"] = origin,
            ["availability"] = new JsonArray(new JsonObject { ["topic"] = AvailabilityTopic(s) }),
            // Commands at QoS 1 can be held by the broker while SensorBridge reconnects (e.g. right after waking).
            ["qos"] = 1,
        };
        e.WriteConfig(config, suffix => StateTopic(s, suffix));
        return config;
    }

    /// <summary>Lower-case slug used for object IDs, matching SensorBridge 1.x ("TV Room" → "tv_room").</summary>
    public static string Slug(string name) => name.Trim().ToLowerInvariant().Replace(' ', '_');
}
