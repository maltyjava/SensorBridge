using System.Text.Json;
using SensorBridge.Core.Audio;
using SensorBridge.Core.Displays;
using SensorBridge.Core.Features;
using SensorBridge.Core.Hardware;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

public class WindowsSettingsTests
{
    [Fact]
    public void A_settings_file_from_windows_loads()
    {
        var s = JsonSerializer.Deserialize<AppSettings>("""
            {
              "general": { "runAsAdministrator": true },
              "mqtt": { "deviceId": "bedroom_pc", "password": "dpapi:AQAAANCMnd8=" },
              "displays": { "backend": "PowerShellModule", "displays": [ { "name": "Monitor", "monitorId": "XXX3400" } ] },
              "pcPower": { "sleepMethod": "LegacyRundll32" },
              "powerProfiles": { "omenMonPath": "C:\\OmenMon.exe", "profiles": [ { "name": "Eco", "guid": "961cc777-2547-4f9d-8174-7d86181b8a7a", "gpuPower": "Base Power" } ] }
            }
            """, Json.Options)!;
        Assert.Equal("bedroom_pc", s.Mqtt.DeviceId);
        Assert.Equal("", s.Mqtt.Password); // Windows encrypted it; it has to be entered again
        Assert.Equal(DisplayBackend.Auto, s.Displays.Backend);
        Assert.Equal("Base Power", s.PowerProfiles.Profiles.Single().GpuPower);
        Assert.Equal("power-saver", PowerProfiles.Resolve(s.PowerProfiles.Profiles.Single().Guid));
        Assert.Empty(s.Validate());
    }

    [Theory]
    [InlineData("ded574b5-45a0-4f42-8737-46345c09c238", "performance")]
    [InlineData("00000000-0000-0000-0000-000000000000", "balanced")]
    [InlineData(" Balanced ", "balanced")]
    public void Power_modes_resolve(string setting, string expected) => Assert.Equal(expected, PowerProfiles.Resolve(setting));

    [Fact]
    public void Secrets_survive_a_save_and_are_not_stored_in_plain_text()
    {
        TestSupport.EnsureInitialized();
        var s = new AppSettings();
        s.Mqtt.Password = "hunter2 ü";
        var json = JsonSerializer.Serialize(s, Json.Options);
        Assert.DoesNotContain("hunter2", json);
        Assert.Equal("hunter2 ü", JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!.Mqtt.Password);
    }

    [Fact]
    public void A_damaged_secret_reads_as_empty()
    {
        TestSupport.EnsureInitialized();
        var s = JsonSerializer.Deserialize<AppSettings>("""{ "mqtt": { "password": "aes:AAAA" } }""", Json.Options)!;
        Assert.Equal("", s.Mqtt.Password);
    }
}

public class DisplayToolTests
{
    private static readonly Output[] Outputs = [new("DP-3", true, true), new("eDP-1", true, false)];

    [Fact]
    public void Kscreen_outputs_are_read() => Assert.Equal(Outputs, DisplayService.ParseKScreen("""
        { "outputs": [ { "name": "DP-3", "connected": true, "enabled": true }, { "name": "eDP-1", "connected": true, "enabled": false } ] }
        """));

    [Fact]
    public void Xrandr_outputs_are_read() => Assert.Equal(
        [new Output("eDP-1", true, true), new Output("HDMI-1", true, false), new Output("DP-1", false, false)],
        DisplayService.ParseXrandr("""
            Screen 0: minimum 320 x 200, current 2560 x 1440, maximum 16384 x 16384
            eDP-1 connected primary 2560x1440+0+0 (normal left inverted right x axis y axis) 382mm x 215mm
               2560x1440    165.00*+
            HDMI-1 connected (normal left inverted right x axis y axis)
            DP-1 disconnected (normal left inverted right x axis y axis)
            """));

    [Fact]
    public void Switching_turns_on_before_off()
    {
        var (file, args) = DisplayService.Commands(DisplayBackend.KScreen, Outputs, new HashSet<string> { "eDP-1" }).Single();
        Assert.Equal("kscreen-doctor", file);
        Assert.Equal(["output.eDP-1.enable", "output.DP-3.disable"], args);
    }

    [Fact]
    public void Xrandr_leaves_a_display_that_is_on_alone()
    {
        var (_, args) = DisplayService.Commands(DisplayBackend.XRandr, Outputs, new HashSet<string> { "DP-3", "eDP-1" }).Single();
        Assert.Equal(["--output", "eDP-1", "--auto", "--right-of", "DP-3"], args);
    }

    [Fact]
    public void Edid_gives_the_same_id_as_windows()
    {
        var edid = new byte[128];
        (edid[8], edid[9]) = (0x09, 0xE5); // BOE
        (edid[10], edid[11]) = (0x67, 0x0B);
        edid[54 + 3] = 0xFC;
        "Panel\n       "u8.ToArray().AsSpan(0, 13).CopyTo(edid.AsSpan(54 + 5));
        Assert.Equal(("BOE0B67", "Panel"), DisplayService.ParseEdid(edid));
        "Monitor\0\0\0\0\0\0"u8.CopyTo(edid.AsSpan(54 + 5));
        Assert.Equal(("BOE0B67", "Monitor"), DisplayService.ParseEdid(edid));
    }

    [Fact]
    public void Nul_characters_never_survive_in_settings()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """{ "displays": { "displays": [ { "name": "Monitor\\u0000", "monitorId": "XXX3400" } ] }, "mqtt": { "password": "p" } }""".Replace("\\\\", "\\"), Json.Options)!;
        Assert.Equal("Monitor", settings.Displays.Displays.Single(d => d.MonitorId == "XXX3400").Name);
        settings.Displays.Displays[0].Name = "A\0";
        Assert.Equal("A", Json.Clone(settings).Displays.Displays[0].Name);
    }
}

public class AudioToolTests
{
    [Fact]
    public void PipeWire_meter_is_hidden_and_never_uses_a_microphone()
    {
        var (file, args) = AudioService.MeterCommand(42, pipeWire: true);
        Assert.Equal("pw-record", file);
        Assert.Contains("42", args);
        Assert.Contains(args, a => a.Contains("Stream/Input/Audio/Internal") && a.Contains("node.dont-fallback=true"));
        Assert.Equal("parec", AudioService.MeterCommand(42, pipeWire: false).File);
    }

    [Fact]
    public void Sinks_with_an_unplugged_port_are_inactive()
    {
        var sinks = AudioService.ParseSinks("""
            [ { "name": "a", "description": "HDMI", "active_port": "p", "ports": [ { "name": "p", "availability": "not available" } ] },
              { "name": "b", "description": "Speaker", "active_port": null, "ports": [] } ]
            """);
        Assert.Equal([new AudioDevice("a", "HDMI", false), new AudioDevice("b", "Speaker", true)], sinks);
    }

    [Fact]
    public void Paused_muted_and_system_sounds_are_not_media() => Assert.Equal([4], AudioService.ParseStreams("""
        [ { "index": 1, "corked": true, "mute": false, "properties": {} },
          { "index": 2, "corked": false, "mute": true, "properties": {} },
          { "index": 3, "corked": false, "mute": false, "properties": { "media.role": "event" } },
          { "index": 4, "corked": false, "mute": false, "properties": { "media.role": "music" } } ]
        """));

    [Fact]
    public void Volume_is_the_loudest_channel() =>
        Assert.Equal(46, AudioService.ParseVolume("Volume: front-left: 30147 /  46% / -20.23 dB,   front-right: 26214 /  40% / -23.88 dB"));

    [Theory]
    [InlineData("Event 'change' on sink #54", true)]
    [InlineData("Event 'change' on server", true)]
    [InlineData("Event 'new' on sink-input #90", false)]
    public void Only_device_events_count(string line, bool expected) => Assert.Equal(expected, AudioService.SinkEvent().IsMatch(line));
}

public class MprisTests
{
    [Fact]
    public void Player_properties_are_read() => Assert.Equal(
        new MediaInfo("Song", "A, B", "Album", "firefox", "playing"),
        Mpris.Parse("""
            {"type":"a{sv}","data":[{"PlaybackStatus":{"type":"s","data":"Playing"},"Metadata":{"type":"a{sv}","data":{
              "xesam:title":{"type":"s","data":"Song"},"xesam:artist":{"type":"as","data":["A","B"]},"xesam:album":{"type":"s","data":"Album"}}}}]}
            """, "firefox.instance_1_2"));

    [Fact]
    public void Only_players_are_listed() => Assert.Equal(["org.mpris.MediaPlayer2.vlc"],
        Mpris.ParseNames("""{"type":"as","data":[["org.kde.x","org.mpris.MediaPlayer2.playerctld","org.mpris.MediaPlayer2.vlc"]]}"""));
}

public class SystemFileTests
{
    [Theory]
    [InlineData("/org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (true,)", true)]
    [InlineData("/org/freedesktop/login1: org.freedesktop.login1.Manager.PrepareForSleep (false,)", false)]
    [InlineData("/org/freedesktop/login1: org.freedesktop.login1.Manager.SessionNew ('3', objectpath '/x')", null)]
    public void Sleep_signals_are_recognised(string line, bool? expected) => Assert.Equal(expected, PowerEvents.PreparingForSleep(line));

    [Fact]
    public void Sunshine_port_is_found_by_its_hex_number()
    {
        string[] lines = ["  sl  local_address rem_address", "  12: 00000000:BB7E 00000000:0000 07"];
        Assert.True(StreamingFeature.HasUdpPort(lines, 47998));
        Assert.False(StreamingFeature.HasUdpPort(lines, 47999));
    }

    [Fact]
    public void Energy_counters_may_wrap()
    {
        Assert.Equal(10, CoreSource.RatePerSecond(100, 120, 1000, 2));
        Assert.Equal(10, CoreSource.RatePerSecond(990, 10, 1000, 2));
        Assert.Null(CoreSource.RatePerSecond(990, 10, 0, 2));
    }

    [Fact]
    public void Free_space_counts_each_file_system_once_and_skips_zram()
    {
        var disks = DiskSpace.Parse("""
            {"blockdevices":[
              {"name":"zram0","type":"disk","fsavail":null},
              {"name":"nvme1n1","type":"disk","model":"BIWIN","fsavail":null,"children":[{"name":"nvme1n1p1","type":"part","uuid":"z","fsavail":null}]},
              {"name":"nvme0n1","type":"disk","model":"Predator","fsavail":null,"children":[
                {"name":"nvme0n1p1","type":"part","uuid":"a","fsavail":1073741824},
                {"name":"nvme0n1p2","type":"part","uuid":"b","fsavail":"2147483648"}]}]}
            """);
        Assert.Equal([new DiskInfo("/nvme/0", "Predator", 3), new DiskInfo("/nvme/1", "BIWIN", null)], disks);
    }

    [Fact]
    public void Access_rules_only_contain_the_given_ids()
    {
        var script = HardwareAccess.Script(0x374A, 0xB101);
        Assert.Contains("ATTRS{idVendor}==\"374a\", ATTRS{idProduct}==\"b101\"", script);
        Assert.Contains("\nRULES\n", script);
    }

    [Fact]
    public void Wayland_strings_are_padded_to_four_bytes()
    {
        byte[] global = [11, 0, 0, 0, .. WaylandIdle.Str("wl_seat"), 9, 0, 0, 0];
        Assert.Equal((11u, "wl_seat", 9u), WaylandIdle.ParseGlobal(global));
        Assert.Equal((11u, "ext_idle_notifier_v1", 2u), WaylandIdle.ParseGlobal([11, 0, 0, 0, .. WaylandIdle.Str("ext_idle_notifier_v1"), 2, 0, 0, 0]));
    }

    /// <summary>A fake /proc and /sys, so this doesn't depend on the PC running the test.</summary>
    [Fact]
    public void Sensors_map_to_the_same_values_as_on_windows()
    {
        var root = Directory.CreateTempSubdirectory("sb").FullName;
        try
        {
            void F(string path, string text)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
                File.WriteAllText(Path.Combine(root, path), text + "\n");
            }
            F("proc/cpuinfo", "vendor_id\t: GenuineIntel\nmodel name\t: Test CPU");
            F("proc/stat", "cpu  100 0 0 100 0 0 0 0 0 0");
            F("sys/class/hwmon/hwmon0/name", "coretemp");
            F("sys/class/hwmon/hwmon0/temp1_label", "Package id 0");
            F("sys/class/hwmon/hwmon0/temp1_input", "61000");
            F("sys/class/hwmon/hwmon0/temp2_label", "Core 0");
            F("sys/class/hwmon/hwmon0/temp2_input", "55000");
            F("sys/class/powercap/intel-rapl:0/name", "package-0");
            F("sys/class/powercap/intel-rapl:0/energy_uj", "1000000");
            F("sys/class/powercap/intel-rapl:0/max_energy_range_uj", "900000000");
            using var source = new CoreSource(new HardwareSettings(), root);
            source.Read();
            F("proc/stat", "cpu  150 0 0 150 0 0 0 0 0 0");
            F("sys/class/powercap/intel-rapl:0/energy_uj", "9000000");
            var cpu = LegacySensorMapper.Map(new(source.Read().Readings, [], 0, 0, 0)).Cpu;
            Assert.Equal(61.0, cpu["package_temp"]);
            Assert.Equal(55.0, cpu["core_temp_max"]);
            Assert.Equal(50.0, cpu["cpu_load"]);
            Assert.True((double)cpu["cpu_power"] > 0);
        }
        finally { Directory.Delete(root, true); }
    }
}
