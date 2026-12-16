using System.Text.Json.Nodes;
using SensorBridge.Core.Features;
using SensorBridge.Core.HomeAssistant;

namespace SensorBridge.Tests;

/// <summary>
/// SensorBridge 2 must look identical to 1.x from Home Assistant's side, otherwise existing entities,
/// dashboards and automations break. These tests pin the topics and payloads 1.x produced.
/// </summary>
public class HomeAssistantCompatibilityTests
{
    private static readonly TestSupport.Graph Graph = TestSupport.BuildFeatures(TestSupport.LegacyEquivalent());

    private static Entity Entity(string objectId) =>
        Graph.Features.SelectMany(f => f.DescribeEntities()).Single(e => e.ObjectId == objectId);

    private static JsonObject Config(string objectId) => Discovery.BuildConfig(Graph.Settings.Current.Mqtt, Entity(objectId));

    private static void AssertContains(JsonObject actual, string expectedJson)
    {
        var expected = JsonNode.Parse(expectedJson)!.AsObject();
        foreach (var (key, value) in expected)
            Assert.True(JsonNode.DeepEquals(value, actual[key]), $"'{key}': expected {value?.ToJsonString()} but got {actual[key]?.ToJsonString()}");
    }

    [Fact]
    public void Every_legacy_entity_still_exists()
    {
        string[] legacy =
        [
            "cpu_temp", "cpu_core_max_temp", "cpu_load", "ram_used_pct", "ram_used_gb", "cpu_power",
            "nvme_1_temp", "nvme_2_temp", "nvme_1_free", "nvme_2_free",
            "gpu_temp", "gpu_load", "gpu_mem_used", "gpu_mem_pct", "gpu_power", "gpu_clock", "igpu_power", "igpu_load",
            "display_device", "active_display", "display_internal", "display_monitor", "display_tv", "display_virtual",
            "audio_device", "audio_sink", "volume", "mute", "away_mode", "power_profile",
            "idle_state", "last_active", "media_playing", "game_streaming", "system_power",
            "pc_sleep", "pc_hibernate", "pc_restart", "pc_shutdown", "sqm", "cooler",
        ];
        var actual = Graph.Features.SelectMany(f => f.DescribeEntities()).Select(e => e.ObjectId).ToHashSet();
        Assert.Equal([], legacy.Where(id => !actual.Contains(id)).ToArray());
    }

    [Fact]
    public void Object_ids_are_unique()
    {
        var ids = Graph.Features.SelectMany(f => f.DescribeEntities()).Select(e => $"{e.Component}/{e.ObjectId}").ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Discovery_topic_matches_legacy() =>
        Assert.Equal("homeassistant/sensor/bedroom_pc/cpu_temp/config", Discovery.ConfigTopic(Graph.Settings.Current.Mqtt, Entity("cpu_temp")));

    [Fact]
    public void Sensor_config_matches_legacy() => AssertContains(Config("cpu_temp"), """
        {
          "name": "CPU Package Temp",
          "unique_id": "bedroom_pc_cpu_temp",
          "availability": [{ "topic": "sensor_bridge/bedroom_pc/status" }, { "topic": "sensor_bridge/bedroom_pc/available/sensor/cpu_temp" }],
          "availability_mode": "all",
          "state_topic": "sensor_bridge/bedroom_pc/sensors/cpu",
          "unit_of_measurement": "°C",
          "device_class": "temperature",
          "state_class": "measurement",
          "value_template": "{{ value_json.package_temp }}"
        }
        """);

    [Fact]
    public void Device_info_matches_legacy()
    {
        var device = Config("cpu_load")["device"]!.AsObject();
        AssertContains(device, """{ "identifiers": ["bedroom_pc"], "name": "Bedroom PC", "model": "HP Omen Max 16", "manufacturer": "HP" }""");
    }

    [Fact]
    public void Text_sensors_have_no_state_class()
    {
        foreach (var id in new[] { "display_device", "audio_device", "idle_state", "last_active", "media_playing", "game_streaming" })
            Assert.Null(Config(id)["state_class"]);
    }

    [Fact]
    public void Select_config_matches_legacy() => AssertContains(Config("active_display"), """
        {
          "options": ["Internal", "Monitor", "TV", "Virtual", "Multiple"],
          "command_topic": "sensor_bridge/bedroom_pc/control/active_display/set",
          "state_topic": "sensor_bridge/bedroom_pc/control/active_display/state",
          "icon": "mdi:monitor-star"
        }
        """);

    [Fact]
    public void Display_switch_matches_legacy() => AssertContains(Config("display_tv"), """
        {
          "name": "Output - TV",
          "command_topic": "sensor_bridge/bedroom_pc/control/display_tv/set",
          "state_topic": "sensor_bridge/bedroom_pc/control/display_tv/state"
        }
        """);

    [Fact]
    public void Number_config_matches_legacy() => AssertContains(Config("volume"), """
        { "min": 0, "max": 100, "step": 1, "unit_of_measurement": "%",
          "command_topic": "sensor_bridge/bedroom_pc/control/volume/set",
          "state_topic": "sensor_bridge/bedroom_pc/control/volume/state" }
        """);

    [Fact]
    public void Button_config_matches_legacy() => AssertContains(Config("pc_sleep"), """
        { "name": "Sleep PC", "command_topic": "sensor_bridge/bedroom_pc/control/pc_sleep/cmd", "payload_press": "PRESS", "icon": "mdi:sleep" }
        """);

    [Fact]
    public void Fan_config_matches_legacy() => AssertContains(Config("cooler"), """
        {
          "name": "Laptop Cooler",
          "command_topic": "sensor_bridge/bedroom_pc/control/cooler/set",
          "state_topic": "sensor_bridge/bedroom_pc/control/cooler/state",
          "percentage_command_topic": "sensor_bridge/bedroom_pc/control/cooler/speed/set",
          "percentage_state_topic": "sensor_bridge/bedroom_pc/control/cooler/speed/state",
          "preset_mode_command_topic": "sensor_bridge/bedroom_pc/control/cooler/preset/set",
          "preset_mode_state_topic": "sensor_bridge/bedroom_pc/control/cooler/preset/state",
          "preset_modes": ["Manual", "Quiet", "Balanced", "Gaming"],
          "speed_range_min": 1,
          "speed_range_max": 100
        }
        """);

    [Fact]
    public void Legacy_command_topics_are_handled()
    {
        string[] legacy =
        [
            "control/away_mode/set", "control/active_display/set", "control/game_streaming/set",
            "control/display_internal/set", "control/display_monitor/set", "control/display_tv/set", "control/display_virtual/set",
            "control/audio_sink/set", "control/volume/set", "control/mute/set", "control/power_profile/set", "control/sqm/set",
            "control/cooler/set", "control/cooler/speed/set", "control/cooler/preset/set",
            "control/pc_sleep/cmd", "control/pc_hibernate/cmd", "control/pc_restart/cmd", "control/pc_shutdown/cmd",
        ];
        var handled = Graph.Features.SelectMany(f => f.DescribeEntities()).SelectMany(e => e.Commands).Select(c => c.TopicSuffix).ToHashSet();
        handled.Add("control/game_streaming/set"); // extra command without an entity
        Assert.Equal([], legacy.Where(t => !handled.Contains(t)).ToArray());
    }

    [Fact]
    public void Commands_use_qos_1() => Assert.Equal(1, (int)Config("cooler")["qos"]!);

    [Fact]
    public void Slug_matches_legacy() => Assert.Equal("tv_room", Discovery.Slug("TV Room"));
}
