using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SensorBridge.Core.Cooling;
using SensorBridge.Core.Displays;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.HomeAssistant;
using SensorBridge.Core.Platform;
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

public class ActiveDisplayStateTests
{
    [Fact]
    public void Multiple_shows_straight_after_picking_a_display() =>
        Assert.Equal("Multiple", DisplayFeature.ActiveName(manualMode: true, settling: "TV", on: ["TV"]));

    [Fact]
    public void A_just_picked_display_shows_while_it_settles() =>
        Assert.Equal("TV", DisplayFeature.ActiveName(manualMode: false, settling: "TV", on: ["Monitor"]));

    [Theory]
    [InlineData(new string[0], "None")]
    [InlineData(new[] { "Monitor" }, "Monitor")]
    [InlineData(new[] { "Monitor", "TV" }, "Multiple")]
    public void Otherwise_shows_what_is_on(string[] on, string expected) =>
        Assert.Equal(expected, DisplayFeature.ActiveName(manualMode: false, settling: null, on: on));
}

public class MultipleModeTests
{
    private static string[]? Plan(bool multiple, string[] on, string target, bool turnOn) =>
        DisplayFeature.PlanOutputs(multiple, on, target, turnOn)?.ToArray();

    /// <summary>A plan that must change something.</summary>
    private static string[] Change(bool multiple, string[] on, string target, bool turnOn) =>
        Assert.IsType<string[]>(Plan(multiple, on, target, turnOn));

    [Fact]
    public void Without_multiple_turning_a_display_on_shows_it_alone() =>
        Assert.Equal(["Monitor"], Change(false, ["TV"], "Monitor", turnOn: true));

    [Fact]
    public void Without_multiple_several_on_collapse_to_the_chosen_one() =>
        Assert.Equal(["TV"], Change(false, ["Monitor", "TV"], "TV", turnOn: true));

    [Fact]
    public void With_multiple_a_display_is_added_alongside() =>
        Assert.Equal(["TV", "Monitor"], Change(true, ["TV"], "Monitor", turnOn: true));

    [Fact]
    public void With_multiple_an_output_switch_removes_one() =>
        Assert.Equal(["TV"], Change(true, ["TV", "Monitor"], "Monitor", turnOn: false));

    [Fact]
    public void The_last_display_on_never_turns_off()
    {
        Assert.Null(Plan(true, ["TV"], "TV", turnOn: false));
        Assert.Null(Plan(false, ["TV"], "TV", turnOn: false));
    }

    [Fact]
    public void Adding_one_that_is_already_on_changes_nothing() =>
        Assert.Null(Plan(true, ["TV", "Monitor"], "Monitor", turnOn: true));

    [Fact]
    public void Leaving_multiple_keeps_the_display_turned_on_last() =>
        Assert.Equal("Monitor", DisplayFeature.KeptAfterMultiple(["TV", "Monitor"], "Monitor"));

    [Fact]
    public void Leaving_multiple_keeps_one_that_is_on_if_the_last_one_was_turned_off() =>
        Assert.Equal("TV", DisplayFeature.KeptAfterMultiple(["TV"], "Monitor"));
}

public class SensorWorkerTests
{
    private static SensorBatch Batch(float value) =>
        new([new("/nvme/0/temperature/0", "/nvme/0", "Predator SSD GM7 1TB", "Storage", "Composite Temperature", "Temperature", value)],
            [new("/nvme/0", "Predator SSD GM7 1TB", 158.84)]);

    private sealed class FakeSource(Func<SensorBatch> read) : ISensorSource
    {
        public int DeviceCount => 1;
        public SensorBatch Read() => read();
        public void Dispose() { }
    }

    private static SensorWorker Worker(Func<SensorBatch> read) =>
        new("Test", () => new FakeSource(read), () => TimeSpan.FromMilliseconds(10), () => false, NullLogger.Instance);

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) Thread.Sleep(5);
        Assert.True(condition());
    }

    [Fact]
    public void A_stuck_read_does_not_hold_up_another_worker_and_recovers_when_it_returns()
    {
        using var release = new ManualResetEventSlim(false);
        var stuck = Worker(() =>
        {
            release.Wait();
            return Batch(40);
        });
        var reads = 0;
        var healthy = Worker(() =>
        {
            Interlocked.Increment(ref reads);
            return Batch(41);
        });
        stuck.Start();
        healthy.Start();

        var seen = Volatile.Read(ref reads);
        WaitFor(() => Volatile.Read(ref reads) > seen + 3);
        Assert.False(stuck.HasRead);
        Assert.True(stuck.IsStuck(DateTime.UtcNow.AddMinutes(2), TimeSpan.FromSeconds(60)));
        Assert.False(stuck.IsStuck(DateTime.UtcNow, TimeSpan.FromSeconds(60)));

        release.Set();
        WaitFor(() => stuck.HasRead);
        Assert.Equal(40f, stuck.Current(DateTime.UtcNow)!.Readings[0].Value);
        healthy.Stop(TimeSpan.FromSeconds(5));
        stuck.Stop(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Old_values_become_unknown_but_the_sensors_stay()
    {
        var worker = Worker(() => Batch(40));
        worker.Start();
        WaitFor(() => worker.HasRead);

        var now = DateTime.UtcNow;
        Assert.Equal(40f, worker.Current(now)!.Readings[0].Value);
        var old = worker.Current(now.AddMinutes(5))!;
        Assert.Null(old.Readings[0].Value);
        Assert.Equal("Composite Temperature", old.Readings[0].Name);
        Assert.Null(old.Drives[0].FreeGb);
        worker.Stop(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Sleeping_is_not_mistaken_for_stuck_or_stale_sensors()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var worker = Worker(() =>
        {
            if (Interlocked.Increment(ref calls) > 1) release.Wait();
            return Batch(40);
        });
        worker.Start();
        WaitFor(() => Volatile.Read(ref calls) > 1);

        var wokeAt = DateTime.UtcNow.AddHours(8);
        Assert.True(worker.IsStuck(wokeAt, TimeSpan.FromSeconds(60)));
        Assert.Null(worker.Current(wokeAt)!.Readings[0].Value);

        worker.ExcuseTimeAway(wokeAt);
        Assert.False(worker.IsStuck(wokeAt, TimeSpan.FromSeconds(60)));
        Assert.Equal(40f, worker.Current(wokeAt)!.Readings[0].Value);
        release.Set();
        worker.Stop(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_failure_opening_sensors_is_reported()
    {
        var worker = new SensorWorker("Test", () => throw new InvalidOperationException("driver missing"),
            () => TimeSpan.FromMilliseconds(10), () => false, NullLogger.Instance);
        worker.Start();
        WaitFor(() => worker.Error == "driver missing");
        worker.Stop(TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public void A_stopped_worker_gives_up_waiting_and_exits_without_more_reads_once_unstuck()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var worker = Worker(() =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return Batch(40);
        });
        worker.Start();
        WaitFor(() => Volatile.Read(ref calls) == 1);

        worker.Stop(TimeSpan.FromMilliseconds(50));
        release.Set();
        Thread.Sleep(100);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public void Drives_keep_their_names_while_their_values_are_unknown()
    {
        var unknown = Batch(40).WithoutValues();
        var cpu = LegacySensorMapper.Map(new(unknown.Readings, unknown.Drives, 32UL << 30, 16UL << 30, 50)).Cpu;
        Assert.Equal("Predator", cpu["nvme_1_name"]);
        Assert.False(cpu.ContainsKey("nvme_1_temp"));
        Assert.False(cpu.ContainsKey("nvme_1_free_gb"));
        Assert.False(cpu.ContainsKey("nvme_temp"));
        Assert.Equal(50.0, cpu["cpu_load"]);
    }

    [Fact]
    public void Lost_cpu_sensors_drop_out_while_load_and_memory_keep_working()
    {
        SensorReading[] cpuSensors =
        [
            new("/intelcpu/0/temperature/0", "/intelcpu/0", "CPU", "Cpu", "CPU Package", "Temperature", 61f),
            new("/intelcpu/0/load/0", "/intelcpu/0", "CPU", "Cpu", "CPU Total", "Load", 7f),
        ];
        var unknown = new SensorBatch(cpuSensors, []).WithoutValues();
        var result = LegacySensorMapper.Map(new(unknown.Readings, unknown.Drives, 32UL << 30, 16UL << 30, 50));
        Assert.False(result.Cpu.ContainsKey("package_temp"));
        Assert.Null(result.CpuTemperature);
        Assert.Equal(50.0, result.Cpu["cpu_load"]);
        Assert.Equal(50.0, result.Cpu["ram_used_pct"]);
    }
}

public class MissingValuesTests
{
    private static readonly DateTime T0 = new(2026, 11, 3, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Keeps_the_output_unchanged_while_every_key_is_present()
    {
        var missing = new MissingValues(TimeSpan.FromSeconds(15));
        var values = new Dictionary<string, object> { ["package_temp"] = 40.0 };
        Assert.Equal("""{"package_temp":40}""", JsonSerializer.Serialize(missing.Fill(values, T0)));
        Assert.Equal("""{"package_temp":40}""", JsonSerializer.Serialize(missing.Fill(values, T0.AddHours(1))));
    }

    [Fact]
    public void A_key_that_stays_away_is_sent_as_null_after_the_grace_period()
    {
        var missing = new MissingValues(TimeSpan.FromSeconds(15));
        missing.Fill(new Dictionary<string, object> { ["package_temp"] = 40.0, ["cpu_load"] = 5.0 }, T0);
        var without = new Dictionary<string, object> { ["cpu_load"] = 6.0 };

        Assert.False(missing.Fill(without, T0.AddSeconds(10)).ContainsKey("package_temp"));
        Assert.Equal("""{"cpu_load":6,"package_temp":null}""", JsonSerializer.Serialize(missing.Fill(without, T0.AddSeconds(16))));
    }

    [Fact]
    public void A_key_that_comes_back_replaces_the_null()
    {
        var missing = new MissingValues(TimeSpan.FromSeconds(15));
        missing.Fill(new Dictionary<string, object> { ["package_temp"] = 40.0 }, T0);
        missing.Fill(new Dictionary<string, object>(), T0.AddMinutes(1));
        Assert.Equal("""{"package_temp":41}""", JsonSerializer.Serialize(missing.Fill(new Dictionary<string, object> { ["package_temp"] = 41.0 }, T0.AddMinutes(2))));
    }

    [Fact]
    public void A_key_never_seen_is_not_invented() =>
        Assert.Empty(new MissingValues(TimeSpan.FromSeconds(15)).Fill(new Dictionary<string, object>(), T0));
}

public class ListOrderTests
{
    private static string[] Options(AppSettings settings, string objectId)
    {
        var graph = TestSupport.BuildFeatures(settings);
        var entity = graph.Features.SelectMany(f => f.DescribeEntities()).Single(e => e.ObjectId == objectId);
        return Discovery.BuildConfig(graph.Settings.Current.Mqtt, entity)["options"]!.AsArray().Select(o => o!.GetValue<string>()).ToArray();
    }

    [Fact]
    public void Display_dropdown_follows_the_list_order_with_multiple_last()
    {
        var s = TestSupport.LegacyEquivalent();
        s.Displays.Displays.Reverse();
        Assert.Equal(["Virtual", "TV", "Monitor", "Internal", "Multiple"], Options(s, "active_display"));
    }

    [Fact]
    public void Audio_dropdown_follows_the_list_order()
    {
        var s = TestSupport.LegacyEquivalent();
        s.Audio.Sinks.Reverse();
        Assert.Equal(["Virtual", "TV", "Monitor", "Internal"], Options(s, "audio_sink"));
    }

    [Fact]
    public void Reordering_counts_as_a_settings_change_so_the_dropdown_is_announced_again()
    {
        var before = TestSupport.LegacyEquivalent();
        var after = TestSupport.LegacyEquivalent();
        after.Displays.Displays.Reverse();
        after.Audio.Sinks.Reverse();
        Assert.False(Json.SameContent(before.Displays, after.Displays));
        Assert.False(Json.SameContent(before.Audio, after.Audio));
    }
}

public class OmenMonGpuPowerTests
{
    // Captured from OmenMon 1.5.0-reborn on the bedroom PC.
    private static string Output(string customTgp, string boost) => $"""
        OmenMon Hardware Monitoring & Control Utility Version 1.5.0-reborn
        BIOS (-Bios)
        - GPU Custom Total Graphics Power (cTGP): 0x00 = 0b00000000 = 0 [{customTgp}]
        - GPU Processing Performance AI Boost (PPAB): 0x01 = 0b00000001 = 1 [{boost}]
        - GPU Device Power State (DState): 0x01 = 0b00000001 = 1 [D1]
        - GPU Peak Temperature Sensor Threshold: 0x57 = 0b01010111 = 87 [C]
        """;

    [Theory]
    [InlineData("Off", "Off", OmenMon.BasePower)]
    [InlineData("On", "Off", OmenMon.ExtraPower)]
    [InlineData("On", "On", OmenMon.ExtraPowerWithBoost)]
    public void Reads_the_level_from_the_output(string customTgp, string boost, string expected)
    {
        Assert.True(OmenMon.TryParseGpuPower(Output(customTgp, boost), out var level));
        Assert.Equal(expected, level);
    }

    [Fact]
    public void Boost_without_custom_tgp_is_not_mistaken_for_a_level()
    {
        Assert.True(OmenMon.TryParseGpuPower(Output("Off", "On"), out var level));
        Assert.Null(level);
    }

    [Fact]
    public void An_error_message_is_not_read_as_a_level() =>
        Assert.False(OmenMon.TryParseGpuPower("OmenMon\nBIOS (-Bios)\nExpected a GPU power preset: Max[imum] | Med[ium]|Mid[dle] | Min[imum]\n", out _));

    [Theory]
    [InlineData(OmenMon.BasePower, "Min")]
    [InlineData(OmenMon.ExtraPower, "Med")]
    [InlineData(OmenMon.ExtraPowerWithBoost, "Max")]
    [InlineData("Turbo", null)]
    public void Each_level_has_its_command(string level, string? expected) => Assert.Equal(expected, OmenMon.CommandValue(level));

    [Fact]
    public void A_missing_configured_path_is_not_replaced_by_another_copy() =>
        Assert.Null(OmenMon.FindExecutable(@"C:\does\not\exist\OmenMon.exe", ""));
}

public class GpuPowerSyncTests
{
    private static readonly DateTime T0 = new(2026, 11, 3, 3, 0, 0, DateTimeKind.Utc);
    private readonly List<string> _sent = [];
    private Exception? _failure;
    private readonly GpuPowerSync _sync;

    public GpuPowerSyncTests() => _sync = new GpuPowerSync(level =>
    {
        if (_failure is not null) throw _failure;
        _sent.Add(level);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task Sends_at_startup_and_on_a_change_but_not_on_every_refresh()
    {
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0);
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(5));
        await _sync.SyncAsync("Balanced", OmenMon.ExtraPower, T0.AddSeconds(10));
        await _sync.SyncAsync("Balanced", OmenMon.ExtraPower, T0.AddHours(1));
        Assert.Equal([OmenMon.BasePower, OmenMon.ExtraPower], _sent);
    }

    [Fact]
    public async Task A_mode_with_no_level_sends_nothing_and_coming_back_sends_again()
    {
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0);
        await _sync.SyncAsync("Custom", "", T0.AddSeconds(5));
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(10));
        Assert.Equal([OmenMon.BasePower, OmenMon.BasePower], _sent);
    }

    [Fact]
    public async Task Waking_sends_again_after_a_pause()
    {
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0);
        _sync.Invalidate(T0.AddSeconds(5));
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(1));
        Assert.Single(_sent);
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(6));
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task A_failure_is_reported_retried_after_a_minute_and_cleared_by_success()
    {
        _failure = new FileNotFoundException("OmenMon wasn't found.");
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0);
        Assert.Equal("OmenMon wasn't found.", _sync.Error);

        _failure = null;
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(30));
        Assert.Empty(_sent);

        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0.AddSeconds(61));
        Assert.Single(_sent);
        Assert.Null(_sync.Error);
    }

    [Fact]
    public async Task Changing_mode_does_not_wait_for_the_retry_of_the_old_one()
    {
        _failure = new TimeoutException("No answer");
        await _sync.SyncAsync("Eco", OmenMon.BasePower, T0);

        _failure = null;
        await _sync.SyncAsync("Performance", OmenMon.ExtraPowerWithBoost, T0.AddSeconds(5));
        Assert.Equal([OmenMon.ExtraPowerWithBoost], _sent);
    }

    [Fact]
    public async Task Stopping_is_not_reported_as_a_failure()
    {
        _failure = new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => _sync.SyncAsync("Eco", OmenMon.BasePower, T0));
        Assert.Null(_sync.Error);
    }
}

public class SettingsMigrationTests
{
    [Fact]
    public void New_settings_have_the_requested_gpu_power_for_each_mode()
    {
        var profiles = new AppSettings().PowerProfiles.Profiles.ToDictionary(p => p.Name, p => p.GpuPower);
        Assert.Equal("Extra Power with Boost", profiles["Performance"]);
        Assert.Equal("Extra Power", profiles["Balanced"]);
        Assert.Equal("Base Power", profiles["Eco"]);
        Assert.False(new AppSettings().Migrate());
    }

    [Fact]
    public void Settings_from_an_older_version_get_gpu_power_and_keep_everything_else()
    {
        const string old = """
            { "schemaVersion": 1, "powerProfiles": { "pollIntervalSeconds": 9, "profiles": [
              { "name": "Performance", "guid": "a" }, { "name": "Balanced", "guid": "b" }, { "name": "Eco", "guid": "c" }, { "name": "Mine", "guid": "d" } ] } }
            """;
        var settings = JsonSerializer.Deserialize<AppSettings>(old, Json.Options)!;

        Assert.True(settings.Migrate());
        Assert.False(settings.Migrate());
        Assert.Equal(["Extra Power with Boost", "Extra Power", "Base Power", ""], settings.PowerProfiles.Profiles.Select(p => p.GpuPower));
        Assert.Equal(["a", "b", "c", "d"], settings.PowerProfiles.Profiles.Select(p => p.Guid));
        Assert.Equal(9, settings.PowerProfiles.PollIntervalSeconds);
    }

    [Fact]
    public void A_level_cleared_by_the_user_stays_cleared()
    {
        var settings = new AppSettings();
        settings.PowerProfiles.Profiles[0].GpuPower = "";
        var reloaded = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, Json.Options), Json.Options)!;

        Assert.False(reloaded.Migrate());
        Assert.Equal("", reloaded.PowerProfiles.Profiles[0].GpuPower);
    }

    [Fact]
    public void An_unknown_level_is_rejected_when_saving()
    {
        var settings = TestSupport.LegacyEquivalent();
        settings.PowerProfiles.Profiles[0].GpuPower = "Turbo";
        Assert.Contains(settings.Validate(), e => e.Contains("'Turbo'"));
    }
}

public class DisplayLockTests
{
    private static readonly DisplayEntry[] Displays =
    [
        new() { Name = "Internal", MonitorId = "BOE0B67" },
        new() { Name = "Monitor", MonitorId = "XXX3400" },
        new() { Name = "Virtual", MonitorId = "TCT0270" },
    ];

    private static MonitorInfo Monitor(string id, bool active, bool available = true) =>
        new(id, id, id, $@"\?\DISPLAY#{id}#5&1", active, available);

    [Fact]
    public void Switches_back_when_a_monitor_comes_on_beside_the_away_display() =>
        Assert.True(DisplayLock.NeedsSwitch(Displays, [Monitor("XXX3400", true), Monitor("TCT0270", true)], Displays[2]));

    [Fact]
    public void Switches_back_when_a_monitor_replaces_the_away_display() =>
        Assert.True(DisplayLock.NeedsSwitch(Displays, [Monitor("XXX3400", true), Monitor("TCT0270", false)], Displays[2]));

    [Fact]
    public void Leaves_it_when_only_the_away_display_is_on() =>
        Assert.False(DisplayLock.NeedsSwitch(Displays, [Monitor("XXX3400", false), Monitor("TCT0270", true)], Displays[2]));

    [Fact]
    public void Leaves_it_when_the_away_display_is_not_connected() =>
        Assert.False(DisplayLock.NeedsSwitch(Displays, [Monitor("XXX3400", true), Monitor("TCT0270", false, available: false)], Displays[2]));
}

public class AwaySinkTests
{
    private static AppSettings Settings(string displaySink) => new()
    {
        Displays = { Displays = [new() { Name = "Virtual", MonitorId = "TCT0270", AudioSink = displaySink }] },
        AwayMode = { Display = "Virtual", AudioSink = "Fallback" },
    };

    [Fact]
    public void Uses_the_away_display_audio_output() =>
        Assert.Equal("Steam", SensorBridge.Core.Features.AwayModeFeature.AwaySink(Settings("Steam")));

    [Fact]
    public void Falls_back_to_the_away_mode_setting_when_the_display_has_none() =>
        Assert.Equal("Fallback", SensorBridge.Core.Features.AwayModeFeature.AwaySink(Settings("")));
}
