using System.Runtime.InteropServices;
using SensorBridge.Core.Cooling;
using SensorBridge.Core.Displays;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

public class FanCurveTests
{
    private static FanCurve Parse(string text)
    {
        Assert.True(FanCurve.TryParse(text, out var curve, out var error), error);
        return curve;
    }

    [Fact]
    public void Step_lookup_matches_legacy()
    {
        var curve = Parse("0:10, 40:14, 50:18, 60:21");
        Assert.Equal(10, curve.Evaluate(-5, false));
        Assert.Equal(14, curve.Evaluate(45, false));
        Assert.Equal(18, curve.Evaluate(50, false));
        Assert.Equal(21, curve.Evaluate(95, false));
    }

    [Fact]
    public void Interpolation_blends_between_points()
    {
        var curve = Parse("40:20, 60:40");
        Assert.Equal(30, curve.Evaluate(50, true));
    }

    [Fact]
    public void Speeds_up_immediately_but_slows_down_only_after_hysteresis()
    {
        var curve = Parse("0:10, 50:20, 60:30");
        Assert.Equal(30, curve.NextSpeed(20, 61, 3, false));   // rising: immediate
        Assert.Equal(30, curve.NextSpeed(30, 58, 3, false));   // just below 60: hold
        Assert.Equal(20, curve.NextSpeed(30, 56.9, 3, false)); // 3° below: drop
        Assert.Equal(20, curve.NextSpeed(-1, 55, 3, false));   // unknown current speed: take the curve
    }

    [Theory]
    [InlineData("")]
    [InlineData("40-20")]
    [InlineData("40:120")]
    public void Rejects_invalid_curves(string text) => Assert.False(FanCurve.TryParse(text, out _, out _));
}

public class SleepRestoreTests
{
    private static readonly DateTime Sleep = new(2026, 10, 27, 18, 38, 11, DateTimeKind.Utc);
    private static readonly CoolerSnapshot On = new(true, "Quiet", 30);
    private static readonly CoolerSnapshot Off = new(false, "Quiet", 30);

    [Fact]
    public void Off_just_before_sleep_counts_as_going_to_sleep() =>
        Assert.Equal(On, SleepRestore.StateBeforeSleep(Off, On, Sleep.AddSeconds(-7), Sleep));

    [Fact]
    public void Off_long_before_sleep_is_respected() =>
        Assert.Equal(Off, SleepRestore.StateBeforeSleep(Off, On, Sleep.AddMinutes(-5), Sleep));

    [Fact]
    public void Running_cooler_is_restored_as_is() =>
        Assert.Equal(On, SleepRestore.StateBeforeSleep(On, null, null, Sleep));

    [Fact]
    public void A_command_after_waking_wins_over_the_restore()
    {
        var woke = Sleep.AddMinutes(1);
        Assert.False(SleepRestore.ShouldRestore(true, woke, woke.AddSeconds(2)));
        Assert.True(SleepRestore.ShouldRestore(true, woke, Sleep.AddSeconds(-7)));
        Assert.True(SleepRestore.ShouldRestore(true, woke, null));
        Assert.False(SleepRestore.ShouldRestore(false, woke, null));
    }

    [Theory]
    [InlineData("""{"restoreAfterResume": false}""", CoolerResume.KeepDeviceState)]
    [InlineData("""{"restoreAfterResume": true}""", CoolerResume.RestoreBeforeSleep)]
    [InlineData("""{"resumeBehavior": "StartPreset"}""", CoolerResume.StartPreset)]
    public void Old_restore_after_resume_switch_is_migrated(string json, CoolerResume expected)
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<CoolerSettings>(json, Json.Options)!;
        Assert.Equal(expected, settings.ResumeBehavior);
        Assert.DoesNotContain("restoreAfterResume", System.Text.Json.JsonSerializer.Serialize(settings, Json.Options));
    }
}

public class LlanoProtocolTests
{
    [Fact]
    public void Fixed_commands_have_valid_checksums()
    {
        foreach (var cmd in new[] { LlanoProtocol.On, LlanoProtocol.Off, LlanoProtocol.Poll })
            Assert.Equal(LlanoProtocol.Checksum(cmd.AsSpan(0, 7)), cmd[7]);
    }

    [Fact]
    public void Speed_command_matches_legacy_bytes() =>
        Assert.Equal(new byte[] { 0x01, 30, 0x00, 0x82, 0x00, 0x00, 0x00, 0x5E }, LlanoProtocol.Speed(30));

    [Fact]
    public void Parses_status_report()
    {
        var status = LlanoProtocol.Parse([0x03, 0x00, 42, 0x00, 0x00, 0, 0, 0, 0]);
        Assert.Equal(new CoolerStatus(true, 42), status);
        Assert.False(LlanoProtocol.Parse([0x03, 0x00, 0, 0x01, 0x00])!.Value.IsOn);
    }
}

public class LegacySensorMapperTests
{
    private const string Nv = "/gpu-nvidia/0";
    private const string Igpu = "/gpu-intel-integrated/x";

    private static SensorReading R(string hw, string type, string hwType, string name, float? value) =>
        new($"{hw}/{type.ToLowerInvariant()}/{name}", hw, hwType == "Storage" ? "Predator SSD GM7 1TB" : hwType, hwType, name, type, value);

    // Readings captured from the bedroom PC (RTX 4080 Laptop, i7-13700HX, Intel UHD).
    private static readonly SensorReading[] Sample =
    [
        R("/intelcpu/0", "Load", "Cpu", "CPU Total", 7f),
        R("/intelcpu/0", "Temperature", "Cpu", "CPU Package", 61.4f),
        R("/intelcpu/0", "Temperature", "Cpu", "Core Max", 66f),
        R("/intelcpu/0", "Temperature", "Cpu", "Core Average", 55f),
        R("/intelcpu/0", "Temperature", "Cpu", "P-Core #1 Distance to TjMax", 34f),
        R("/intelcpu/0", "Power", "Cpu", "CPU Package", 24.3f),
        R("/intelcpu/0", "Power", "Cpu", "CPU Cores", 18f),
        R(Nv, "Temperature", "GpuNvidia", "GPU Core", 35f),
        R(Nv, "Temperature", "GpuNvidia", "GPU Hot Spot", 38.7f),
        R(Nv, "Load", "GpuNvidia", "GPU Core", 13f),
        R(Nv, "Load", "GpuNvidia", "GPU Memory Controller", 19f),
        R(Nv, "Power", "GpuNvidia", "GPU Package", 4.51f),
        R(Nv, "Clock", "GpuNvidia", "GPU Core", 210f),
        R(Nv, "SmallData", "GpuNvidia", "GPU Memory Used", 962f),
        R(Nv, "SmallData", "GpuNvidia", "GPU Memory Total", 12282f),
        R(Igpu, "Power", "GpuIntel", "GPU Power", 1.2f),
        R(Igpu, "Load", "GpuIntel", "D3D 3D", 4f),
        R("/nvme/0", "Temperature", "Storage", "Composite Temperature", 41f),
    ];

    private static LegacySensorMapper.Result Map() => LegacySensorMapper.Map(new LegacySensorMapper.Inputs(
        Sample, [new("/nvme/0", "Predator SSD GM7 1TB", 158.84)], 32UL << 30, 16UL << 30, 50));

    [Fact]
    public void Cpu_values()
    {
        var cpu = Map().Cpu;
        Assert.Equal(61.4, cpu["package_temp"]);
        Assert.Equal(66.0, cpu["core_temp_max"]);
        Assert.Equal(55.0, cpu["core_temp_avg"]);
        Assert.Equal(24.3, cpu["cpu_power"]);
        Assert.Equal(7.0, cpu["cpu_load"]);
        Assert.Equal(50.0, cpu["ram_used_pct"]);
        Assert.Equal(16.0, cpu["ram_used_gb"]);
    }

    [Fact]
    public void Gpu_prefers_core_sensors_over_highest_match()
    {
        var gpu = Map().Gpu;
        Assert.Equal(35.0, gpu["gpu_temp"]);
        Assert.Equal(13.0, gpu["gpu_load"]);
        Assert.Equal(4.5, gpu["gpu_power_w"]);
        Assert.Equal(962.0, gpu["gpu_mem_used_mb"]);
        Assert.Equal(7.8, gpu["gpu_mem_used_pct"]);
        Assert.Equal(1.2, gpu["igpu_power_w"]);
        Assert.Equal(4.0, gpu["igpu_load"]);
    }

    [Fact]
    public void Drives_get_short_names_temperature_and_free_space()
    {
        var cpu = Map().Cpu;
        Assert.Equal("Predator", cpu["nvme_1_name"]);
        Assert.Equal(41.0, cpu["nvme_1_temp"]);
        Assert.Equal(158.8, cpu["nvme_1_free_gb"]);
    }

    [Fact]
    public void Cpu_temperature_for_the_cooler_falls_back_to_core_max()
    {
        var withoutPackage = Sample.Where(s => s.Name != "CPU Package" || s.Type != "Temperature").ToList();
        var result = LegacySensorMapper.Map(new(withoutPackage, [], 0, 0, 0));
        Assert.Equal(66.0, result.CpuTemperature);
    }

    [Fact]
    public void Nvidia_smi_output_is_parsed()
    {
        var data = NvidiaSmi.Parse("45, 12, 900, 12282, 20.5, 1500, [N/A]\n");
        Assert.Equal(45.0, data["gpu_temp"]);
        Assert.False(data.ContainsKey("gpu_fan_pct"));
        Assert.Equal(7.3, data["gpu_mem_used_pct"]);
    }
}

public class CommandFilterTests
{
    private static readonly CommandBinding Button = new("control/pc_sleep/cmd", _ => Task.CompletedTask, "PRESS");
    private static readonly CommandBinding Switch = new("control/mute/set", _ => Task.CompletedTask);

    [Fact]
    public void Retained_commands_are_ignored_by_default() =>
        Assert.Equal(CommandDecision.IgnoreRetained, CommandFilter.Decide(Switch, "ON", retained: true, acceptRetained: false));

    [Fact]
    public void Retained_commands_can_be_allowed() =>
        Assert.Equal(CommandDecision.Run, CommandFilter.Decide(Switch, "ON", retained: true, acceptRetained: true));

    [Theory]
    [InlineData("")]
    [InlineData("ON")]
    [InlineData("1")]
    public void Buttons_need_press(string payload) =>
        Assert.Equal(CommandDecision.IgnoreWrongPayload, CommandFilter.Decide(Button, payload, false, false));

    [Fact]
    public void Buttons_run_on_press() => Assert.Equal(CommandDecision.Run, CommandFilter.Decide(Button, "PRESS", false, false));
}

public class SettingsTests
{
    [Fact]
    public void Secrets_are_encrypted_on_disk_and_round_trip()
    {
        TestSupport.EnsureInitialized();
        var s = new AppSettings();
        s.Mqtt.Password = "hunter2";
        var json = System.Text.Json.JsonSerializer.Serialize(s, Json.Options);
        Assert.DoesNotContain("hunter2", json);
        Assert.Contains("dpapi:", json);
        Assert.Equal("hunter2", Json.Clone(s).Mqtt.Password);
    }

    [Fact]
    public void Settings_with_secrets_compare_equal_to_their_copy()
    {
        var s = new AppSettings();
        s.Mqtt.Password = "hunter2";
        s.Updates.GitHubToken = "token";
        Assert.True(Json.SameContent(s, Json.Clone(s)));
        Assert.True(Json.SameContent(s.Mqtt, Json.Clone(s).Mqtt));
    }

    [Fact]
    public void Plain_text_secret_is_accepted()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{ "mqtt": { "password": "plain" } }""", Json.Options)!;
        Assert.Equal("plain", s.Mqtt.Password);
    }

    [Fact]
    public void Defaults_are_valid() => Assert.Empty(new AppSettings().Validate());

    [Fact]
    public void Invalid_curve_is_reported()
    {
        var s = new AppSettings();
        s.Cooler.Curves.Add(new FanCurveEntry { Name = "Broken", Points = "hot:fast" });
        Assert.Contains(s.Validate(), e => e.Contains("Broken"));
    }

    [Fact]
    public void Base_topic_template_is_resolved()
    {
        var m = new MqttSettings { DeviceId = "bedroom_pc" };
        Assert.Equal("sensor_bridge/bedroom_pc", m.ResolvedBaseTopic);
        Assert.Equal("bedroom_pc", m.EffectiveClientId);
    }
}

public class DisplayInteropTests
{
    [Fact]
    public void Ccd_struct_sizes_match_windows()
    {
        var ccd = typeof(SensorBridge.Core.Displays.DisplayService).Assembly.GetType("SensorBridge.Core.Displays.Ccd")!;
        int Size(string name) => Marshal.SizeOf(ccd.GetNestedType(name)!);
        Assert.Equal(72, Size("DISPLAYCONFIG_PATH_INFO"));
        Assert.Equal(64, Size("DISPLAYCONFIG_MODE_INFO"));
        Assert.Equal(420, Size("DISPLAYCONFIG_TARGET_DEVICE_NAME"));
    }
}

public class LaptopScreenTests
{
    private static readonly DisplayEntry[] Displays =
    [
        new() { Name = "Internal", MonitorId = "BOE0B67" },
        new() { Name = "Monitor", MonitorId = "XXX3400" },
        new() { Name = "Virtual", MonitorId = "TCT0270" },
    ];

    private static MonitorInfo Monitor(string id, bool active, bool available = true) =>
        new(id, id, id, $@"\?\DISPLAY#{id}#5&1", active, available);

    private static string[] Replacement(params MonitorInfo[] monitors) =>
        LaptopScreen.Replacement(Displays, monitors, "Internal", "Virtual")?.Select(d => d.Name).ToArray() ?? [];

    [Fact]
    public void Switches_to_the_fallback_when_windows_turns_the_laptop_screen_on() =>
        Assert.Equal(["Virtual"], Replacement(Monitor("BOE0B67", true), Monitor("XXX3400", false, available: false), Monitor("TCT0270", false)));

    [Fact]
    public void Uses_another_connected_display_when_the_fallback_is_missing() =>
        Assert.Equal(["Monitor"], Replacement(Monitor("BOE0B67", true), Monitor("XXX3400", false)));

    [Fact]
    public void Keeps_other_displays_that_are_already_on() =>
        Assert.Equal(["Monitor"], Replacement(Monitor("BOE0B67", true), Monitor("XXX3400", true), Monitor("TCT0270", false)));

    [Fact]
    public void Leaves_the_laptop_screen_on_when_nothing_else_is_connected() =>
        Assert.Empty(Replacement(Monitor("BOE0B67", true), Monitor("TCT0270", false, available: false)));

    [Fact]
    public void Does_nothing_while_the_laptop_screen_is_off() =>
        Assert.Empty(Replacement(Monitor("BOE0B67", false), Monitor("TCT0270", true)));

    [Fact]
    public void Does_nothing_without_a_laptop_screen_configured() =>
        Assert.Null(LaptopScreen.Replacement(Displays, [Monitor("BOE0B67", true), Monitor("TCT0270", false)], "", "Virtual"));
}
