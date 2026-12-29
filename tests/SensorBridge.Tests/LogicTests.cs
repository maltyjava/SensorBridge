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

public class CpuLimitTrackerTests
{
    [Fact]
    public void Both_limits_are_set_and_put_back()
    {
        var t = new CpuLimitTracker();
        Assert.False(t.Observe(new(85, 95)));
        Assert.Equal(new CpuLimits(45, 60), t.Target(new(45, 60), pl1IsManaged: false));
        t.Wrote(new(45, 60));
        Assert.False(t.Observe(new(45, 60)));
        Assert.Equal(new CpuLimits(85, 95), t.Restored(new(45, 60)));
    }

    [Fact]
    public void A_managed_pl1_is_followed_and_pl2_holds_the_cpu()
    {
        var t = new CpuLimitTracker();
        t.Observe(new(130, 160));
        Assert.Equal(new CpuLimits(130, 60), t.Target(new(60, 60), pl1IsManaged: true));
        t.Wrote(new(130, 60));

        // Omen Gaming Hub adjusts PL1: nothing to set, as PL2 is still in place.
        t.Observe(new(110, 60));
        Assert.Equal(new CpuLimits(110, 60), t.Target(new(60, 60), pl1IsManaged: true));
        t.Wrote(new(110, 60));
        Assert.Equal(new CpuLimits(110, 160), t.Restored(new(110, 60)));
    }

    [Fact]
    public void Limits_applied_in_the_hub_become_the_ones_to_go_back_to()
    {
        var t = new CpuLimitTracker();
        t.Observe(new(85, 85));
        t.Wrote(new(85, 45));
        Assert.True(t.Observe(new(130, 160)));
        Assert.Equal(new CpuLimits(130, 45), t.Target(new(45, 45), pl1IsManaged: true));
        t.Wrote(new(130, 45));
        Assert.Equal(new CpuLimits(130, 160), t.Restored(new(130, 45)));
    }

    [Fact]
    public void A_pl1_lowered_before_the_hub_started_is_put_back()
    {
        var t = new CpuLimitTracker();
        t.Observe(new(85, 85));
        t.Wrote(new(45, 45));
        t.Observe(new(45, 45));
        Assert.Equal(new CpuLimits(85, 60), t.Target(new(60, 60), pl1IsManaged: true));
    }

    [Fact]
    public void Effective_limits_report_the_lowest_domain()
    {
        Assert.Null(PowerProfileFeature.EffectiveLimits([]));
        Assert.Equal(new CpuLimits(55, 80), PowerProfileFeature.EffectiveLimits([new(120, 120), new(55, 80)]));
    }

    [Fact]
    public void Built_in_fan_curves_reject_reserved_names()
    {
        var s = new AppSettings();
        s.LaptopFans.Curves.Add(new FanCurveEntry { Name = "Auto", Points = "40:40, 80:100" });
        Assert.Contains(s.Validate(), e => e.Contains("Built-in fans"));
    }
}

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

public class StandbyCoolingTests
{
    private static readonly TimeSpan InStandby = TimeSpan.FromMinutes(10);

    private static StandbyAction Decide(bool isOn, double temperature, bool turnedOffHere = false, int samples = StandbyCooling.Samples) =>
        StandbyCooling.Decide(isOn, turnedOffHere, Enumerable.Repeat(temperature, samples).ToArray(), InStandby);

    [Fact]
    public void Turns_off_once_the_pc_has_cooled_down()
    {
        Assert.Equal(StandbyAction.TurnOff, Decide(isOn: true, 55));
        Assert.Equal(StandbyAction.Keep, Decide(isOn: true, 90));
    }

    [Fact]
    public void Waits_for_enough_temperatures() =>
        Assert.Equal(StandbyAction.Keep, Decide(isOn: true, 55, samples: StandbyCooling.Samples - 1));

    [Fact]
    public void Comes_back_on_when_hot_only_if_standby_turned_it_off()
    {
        Assert.Equal(StandbyAction.TurnOn, Decide(isOn: false, 90, turnedOffHere: true));
        Assert.Equal(StandbyAction.Keep, Decide(isOn: false, 90, turnedOffHere: false));
        Assert.Equal(StandbyAction.Keep, Decide(isOn: false, 75, turnedOffHere: true));
    }

    [Fact]
    public void Without_temperatures_turns_off_after_a_while()
    {
        Assert.Equal(StandbyAction.Keep, StandbyCooling.Decide(true, false, [], TimeSpan.FromSeconds(10)));
        Assert.Equal(StandbyAction.TurnOff, StandbyCooling.Decide(true, false, [], InStandby));
    }
}

public class CoolerOffTests
{
    private static readonly CoolerStatus On = new(true, 10);
    private static readonly CoolerStatus Off = new(false, 0);

    /// <summary>Runs it against a cooler that gives these answers in turn, then keeps giving the last one.</summary>
    private static (bool? Result, int Sent) Ensure(bool accepts, params CoolerStatus?[] answers)
    {
        int asked = 0, sent = 0;
        var result = CoolerOff.Ensure(() => answers[Math.Min(asked++, answers.Length - 1)], () => { sent++; return accepts; }, () => { });
        return (result, sent);
    }

    [Fact]
    public void Never_sends_off_to_a_cooler_that_is_off() => Assert.Equal((true, 0), Ensure(true, Off));

    [Fact]
    public void Gives_a_slow_cooler_time_instead_of_sending_off_twice() => Assert.Equal((true, 1), Ensure(true, On, On, On, On, Off));

    [Fact]
    public void Sends_off_again_if_the_cooler_stays_on() => Assert.Equal((false, 2), Ensure(true, On));

    [Fact]
    public void Does_not_repeat_off_when_the_cooler_stops_answering() => Assert.Equal((null, 1), Ensure(true, On, null));

    [Fact]
    public void Reports_a_cooler_that_does_not_take_the_command() => Assert.Equal((false, 1), Ensure(false, On));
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
        Assert.Contains(OperatingSystem.IsWindows() ? "dpapi:" : "aes:", json);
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
        LaptopScreen.Replacement(Displays, monitors, "Internal", "Virtual", multiple: false)?.Select(d => d.Name).ToArray() ?? [];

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
        Assert.Null(LaptopScreen.Replacement(Displays, [Monitor("BOE0B67", true), Monitor("TCT0270", false)], "", "Virtual", multiple: false));

    [Fact]
    public void Keeps_only_the_first_display_unless_multiple_is_selected()
    {
        MonitorInfo[] monitors = [Monitor("BOE0B67", true), Monitor("XXX3400", true), Monitor("TCT0270", true)];
        Assert.Equal(["Monitor"], Replacement(monitors));
        Assert.Equal(["Monitor", "Virtual"], LaptopScreen.Replacement(Displays, monitors, "Internal", "Virtual", multiple: true)!.Select(d => d.Name));
    }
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

public class SensorHistoryTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Min_max_and_average_ignore_missing_readings()
    {
        var h = new SensorHistory(TimeSpan.FromMinutes(5));
        h.Add(T0, 40);
        h.Add(T0.AddSeconds(2), null);
        h.Add(T0.AddSeconds(4), 80);
        h.Add(T0.AddSeconds(6), 60);
        Assert.Equal((40.0, 80.0, 60.0, 60.0), (h.Min!.Value, h.Max!.Value, h.Average!.Value, h.Latest!.Value));
    }

    [Fact]
    public void Old_samples_leave_the_graph_but_not_the_stats()
    {
        var h = new SensorHistory(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 1000; i++) h.Add(T0.AddSeconds(i), i);
        var kept = h.Since(DateTime.MinValue);
        Assert.Equal(989, kept[0].Value);
        Assert.Equal(11, kept.Count);
        Assert.Equal(0, h.Min);
        Assert.Equal(3, h.Since(T0.AddSeconds(997)).Count);
    }

    [Fact]
    public void Reset_starts_the_stats_again()
    {
        var h = new SensorHistory(TimeSpan.FromMinutes(1));
        h.Add(T0, 90);
        h.ResetStats();
        Assert.Null(h.Max);
        h.Add(T0.AddSeconds(1), 50);
        Assert.Equal((50.0, 50.0), (h.Min!.Value, h.Max!.Value));
        Assert.Equal(2, h.Since(DateTime.MinValue).Count);
    }
}

public class DgpuPollingTests
{
    private static readonly DateTime T0 = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_sleeping_gpu_is_never_read()
    {
        var p = new DgpuPolling(TimeSpan.FromSeconds(15));
        Assert.False(p.ShouldRead(asleep: true, T0));
        Assert.False(p.ShouldRead(asleep: true, T0.AddHours(1)));
    }

    [Fact]
    public void A_working_gpu_is_read_every_update_and_an_idle_one_now_and_then()
    {
        var p = new DgpuPolling(TimeSpan.FromSeconds(15));
        Assert.True(p.ShouldRead(false, T0));
        p.Read(T0, 40);
        Assert.True(p.ShouldRead(false, T0.AddSeconds(2)));
        p.Read(T0.AddSeconds(2), 0);
        Assert.False(p.ShouldRead(false, T0.AddSeconds(4)));
        Assert.False(p.ShouldRead(false, T0.AddSeconds(16)));
        Assert.True(p.ShouldRead(false, T0.AddSeconds(17)));
    }

    [Fact]
    public void A_gpu_that_wakes_up_is_read_as_soon_as_it_stays_awake()
    {
        var p = new DgpuPolling(TimeSpan.FromSeconds(15));
        Assert.False(p.CountsAsAsleep(false, T0)); // awake from the start: no need to wait
        p.Read(T0, 0);
        Assert.True(p.CountsAsAsleep(true, T0.AddSeconds(2)));
        Assert.True(p.CountsAsAsleep(false, T0.AddSeconds(4)));
        Assert.False(p.CountsAsAsleep(false, T0.AddSeconds(6)));
        Assert.True(p.ShouldRead(false, T0.AddSeconds(6)));
    }

    [Fact]
    public void A_gpu_that_another_program_wakes_briefly_is_left_alone()
    {
        var p = new DgpuPolling(TimeSpan.FromSeconds(15));
        for (var s = 0; s < 60; s += 4)
        {
            Assert.True(p.CountsAsAsleep(true, T0.AddSeconds(s)));
            Assert.True(p.CountsAsAsleep(false, T0.AddSeconds(s + 2)));
        }
    }

    [Theory]
    [InlineData("GPU Core", "Temperature", 45.0, null)]
    [InlineData("GPU Fan", "Control", 30.0, null)]
    [InlineData("GPU Core", "Load", 12.0, 0.0)]
    [InlineData("GPU Package", "Power", 9.5, 0.0)]
    [InlineData("GPU Core", "Clock", 210.0, 0.0)]
    [InlineData("GPU Memory Used", "SmallData", 700.0, 0.0)]
    [InlineData("GPU Memory Free", "SmallData", 11000.0, 12000.0)]
    [InlineData("GPU Memory Total", "SmallData", 12000.0, 12000.0)]
    public void A_sleeping_gpu_reads_as_idle(string name, string type, double last, double? expected) =>
        Assert.Equal(expected, DgpuPolling.Asleep(name, type, last, 12000));
}

public class MonitorNameCacheTests
{
    private int _asked;
    private readonly MonitorNameCache<string> _names = new(n => !string.IsNullOrEmpty(n));

    private string? Get(bool available = true, bool active = false, string answer = "LG TV") =>
        _names.Get("gpu:1", available, active, () => { _asked++; return answer; });

    [Fact]
    public void A_monitor_is_only_asked_once()
    {
        for (var i = 0; i < 100; i++) Assert.Equal("LG TV", Get());
        Assert.Equal(1, _asked);
    }

    [Fact]
    public void It_is_asked_again_when_it_is_switched_on_or_plugged_in()
    {
        Get();
        Assert.Equal("BenQ", Get(active: true, answer: "BenQ"));
        Get(available: false, answer: "");
        Assert.Equal("AOC", Get(answer: "AOC"));
        Assert.Equal(4, _asked);
    }

    [Fact]
    public void A_monitor_that_does_not_answer_yet_is_asked_again_for_a_while()
    {
        Assert.Equal("", Get(answer: ""));
        Assert.Equal("LG TV", Get());
        Assert.Equal(2, _asked);
        _names.Clear();
        for (var i = 0; i < 100; i++) Get(answer: "");
        Assert.Equal(2 + MonitorNameCache<string>.Attempts, _asked);
    }

    [Fact]
    public void An_empty_connector_is_not_asked_again()
    {
        for (var i = 0; i < 100; i++) Get(available: false, answer: "");
        Assert.Equal(1, _asked);
    }

    [Fact]
    public void A_connector_that_is_gone_is_forgotten()
    {
        Get();
        _names.Keep(new HashSet<string> { "gpu:2" });
        Get();
        Assert.Equal(2, _asked);
    }
}

public class StreamingServerInfoTests
{
    [Fact]
    public void Idle_serverinfo_reports_not_streaming()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <root status_code="200">
              <currentgame>0</currentgame>
              <state>SUNSHINE_SERVER_FREE</state>
              <RustHostSessionCount>0</RustHostSessionCount>
              <RustHostApplicationActive>0</RustHostApplicationActive>
            </root>
            """;
        Assert.Equal(false, StreamingFeature.ParseServerInfo(xml));
    }

    [Theory]
    [InlineData("<root><state>SUNSHINE_SERVER_BUSY</state><currentgame>0</currentgame></root>")]
    [InlineData("<root><state>MJ_SERVER_BUSY</state><currentgame>0</currentgame></root>")]
    [InlineData("<root><state>SUNSHINE_SERVER_FREE</state><currentgame>881448767</currentgame></root>")]
    [InlineData("<root><state>SUNSHINE_SERVER_FREE</state><currentgame>0</currentgame><RustHostSessionCount>1</RustHostSessionCount></root>")]
    [InlineData("<root><state>SUNSHINE_SERVER_FREE</state><currentgame>0</currentgame><RustHostApplicationActive>1</RustHostApplicationActive></root>")]
    public void Active_serverinfo_reports_streaming(string xml) =>
        Assert.Equal(true, StreamingFeature.ParseServerInfo(xml));

    [Theory]
    [InlineData("")]
    [InlineData("<html>not xml or serverinfo</html>")]
    [InlineData("<root status_code=\"200\"><hostname>PC</hostname></root>")]
    public void Unrecognised_payload_returns_null_so_udp_fallback_can_run(string xml) =>
        Assert.Null(StreamingFeature.ParseServerInfo(xml));
}

public class KeepAwakeEntityTests
{
    [Fact]
    public void Keep_awake_switch_is_announced_to_home_assistant()
    {
        var graph = TestSupport.BuildFeatures(new AppSettings());
        var entity = graph.Features.SelectMany(f => f.DescribeEntities()).Single(e => e.ObjectId == "keep_awake");
        var config = Discovery.BuildConfig(graph.Settings.Current.Mqtt, entity);
        Assert.Equal("Keep Awake", config["name"]!.GetValue<string>());
        Assert.Equal("sensor_bridge/my_pc/control/keep_awake/set", config["command_topic"]!.GetValue<string>());
        Assert.Equal("sensor_bridge/my_pc/control/keep_awake/state", config["state_topic"]!.GetValue<string>());
    }
}

public class LayoutAndUiTests
{
    [Fact]
    public void Auto_grid_fills_full_width_and_clamps_to_item_count()
    {
        var (cols6, width6) = SensorBridge.App.Views.AutoGridPanel.ComputeColumns(1300, visibleCount: 11, minColumnWidth: 205, maxColumns: 0, columnSpacing: 12);
        Assert.Equal(6, cols6);
        Assert.Equal(1300, cols6 * width6 + (cols6 - 1) * 12, 6);

        var (cols3, width3) = SensorBridge.App.Views.AutoGridPanel.ComputeColumns(500, visibleCount: 3, minColumnWidth: 92, maxColumns: 0, columnSpacing: 8);
        Assert.Equal(3, cols3);
        Assert.Equal(500, cols3 * width3 + (cols3 - 1) * 8, 6);

        var (colsMax, widthMax) = SensorBridge.App.Views.AutoGridPanel.ComputeColumns(500, visibleCount: 6, minColumnWidth: 94, maxColumns: 3, columnSpacing: 8);
        Assert.Equal(3, colsMax);
        Assert.Equal(500, colsMax * widthMax + (colsMax - 1) * 8, 6);
    }

    [Fact]
    public void Masonry_packs_cards_into_shortest_columns_without_gaps()
    {
        double[] heights = [330, 240, 220, 210, 125, 110];
        var (bounds, totalHeight) = SensorBridge.App.Views.MasonryPanel.ComputeLayout(heights, width: 1200, minColumnWidth: 360, maxColumns: 3, columnSpacing: 14, rowSpacing: 14);
        Assert.Equal(6, bounds.Length);
        // First 3 items sit at y=0 in columns 0, 1, 2
        Assert.Equal(0, bounds[0].Y);
        Assert.Equal(0, bounds[1].Y);
        Assert.Equal(0, bounds[2].Y);
        // 4th item (210) goes under shortest col (col 2, y = 220 + 14 = 234)
        Assert.Equal(bounds[2].X, bounds[3].X);
        Assert.Equal(234, bounds[3].Y);
        // 5th item (125) goes under col 1 (y = 240 + 14 = 254)
        Assert.Equal(bounds[1].X, bounds[4].X);
        Assert.Equal(254, bounds[4].Y);
        // 6th item (110) goes under col 0 (y = 330 + 14 = 344)
        Assert.Equal(bounds[0].X, bounds[5].X);
        Assert.Equal(344, bounds[5].Y);
        Assert.Equal(454, totalHeight);
        // Rightmost column aligns flush with full width
        Assert.Equal(1200, bounds[2].Right, 6);
    }

    [Theory]
    [InlineData("Performance", "ded574b5-45a0-4f42-8737-46345c09c238", "performance")]
    [InlineData("Balanced", "00000000-0000-0000-0000-000000000000", "balanced")]
    [InlineData("Eco", "961cc777-2547-4f9d-8174-7d86181b8a7a", "eco")]
    [InlineData("Custom", "performance", "performance")]
    [InlineData("Custom", "power-saver", "eco")]
    [InlineData("Turbo", null, "performance")]
    [InlineData("Quiet", null, "eco")]
    public void Power_profile_icons_match_windows_guids_and_linux_names(string name, string? guid, string expected) =>
        Assert.Equal(expected, SensorBridge.App.ViewModels.DashboardViewModel.ProfileIconFor(name, guid));
}

public class MqttNotificationGuardTests
{
    private static readonly DateTime T0 = new(2026, 12, 28, 13, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Brief_outage_does_not_notify()
    {
        var g = new SensorBridge.App.Services.MqttNotificationGuard();
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0);
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddSeconds(30)));
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Connected, T0.AddSeconds(45));
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Connected, T0.AddSeconds(70)));
    }

    [Fact]
    public void Sustained_outage_notifies_only_once_across_retries_and_flaps()
    {
        var g = new SensorBridge.App.Services.MqttNotificationGuard();
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0);
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddSeconds(59)));
        Assert.True(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddSeconds(60)));

        // Retrying (Connecting -> Error) must never notify again
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Connecting, T0.AddMinutes(2));
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddMinutes(2).AddSeconds(2));
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddMinutes(5)));

        // Brief flap (connected for 5s then dropped) must still not re-notify even after cooldown
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Connected, T0.AddHours(2));
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddHours(2).AddSeconds(5));
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddHours(2).AddMinutes(2)));
    }

    [Fact]
    public void Notifies_again_only_after_stable_connection_and_cooldown()
    {
        var g = new SensorBridge.App.Services.MqttNotificationGuard();
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0);
        Assert.True(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddMinutes(1)));

        // Stably connected for 10 minutes, then fails within 1h cooldown -> suppressed
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Connected, T0.AddMinutes(5));
        g.OnStateChanged(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddMinutes(15));
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddMinutes(20)));

        // After 1h cooldown, a new sustained outage notifies once
        Assert.True(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddHours(1).AddMinutes(2)));
        Assert.False(g.ShouldNotify(SensorBridge.Core.Mqtt.MqttConnectionState.Error, T0.AddHours(1).AddMinutes(5)));
    }
}

public class CoolerOnTests
{
    private static readonly CoolerStatus On = new(true, 30);
    private static readonly CoolerStatus Off = new(false, 0);
    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    [Fact]
    public async Task Retries_when_cooler_ignores_first_on_report()
    {
        int onSent = 0, speedSent = 0, polls = 0;
        var ok = await CoolerOn.EnsureAsync(
            () => { onSent++; return true; },
            () => { speedSent++; return true; },
            () => ++polls <= 3 ? Off : On,
            NoDelay,
            attempts: 3,
            verifyOn: true,
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(2, onSent);
        Assert.Equal(2, speedSent);
    }

    [Fact]
    public async Task Fails_when_cooler_never_confirms_on()
    {
        var onSent = 0;
        var ok = await CoolerOn.EnsureAsync(
            () => { onSent++; return true; },
            () => true,
            () => Off,
            NoDelay,
            attempts: 2,
            verifyOn: true,
            CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(2, onSent);
    }

    [Fact]
    public async Task Retries_when_speed_send_fails_then_succeeds()
    {
        var speedCalls = 0;
        var ok = await CoolerOn.EnsureAsync(
            () => true,
            () => ++speedCalls >= 2,
            () => On,
            NoDelay,
            attempts: 3,
            verifyOn: true,
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(2, speedCalls);
    }

    [Fact]
    public async Task Steady_state_speed_change_skips_poll_verification()
    {
        var polled = 0;
        var ok = await CoolerOn.EnsureAsync(
            () => true,
            () => true,
            () => { polled++; return On; },
            NoDelay,
            attempts: 1,
            verifyOn: false,
            CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(0, polled);
    }
}
