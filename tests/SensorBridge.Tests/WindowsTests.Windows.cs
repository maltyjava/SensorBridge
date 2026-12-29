using System.Runtime.InteropServices;
using System.Text.Json;
using SensorBridge.Core.Platform;
using SensorBridge.Core.Settings;

namespace SensorBridge.Tests;

public class WindowsSecretTests
{
    [Fact]
    public void Secrets_are_encrypted_with_dpapi()
    {
        var s = new AppSettings();
        s.Mqtt.Password = "hunter2";
        var json = JsonSerializer.Serialize(s, Json.Options);
        Assert.DoesNotContain("hunter2", json);
        Assert.Contains("dpapi:", json);
        Assert.Equal("hunter2", JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!.Mqtt.Password);
    }

    [Fact]
    public void A_secret_encrypted_on_linux_has_to_be_entered_again() =>
        Assert.Equal("", JsonSerializer.Deserialize<AppSettings>("""{ "mqtt": { "password": "aes:AAAA" } }""", Json.Options)!.Mqtt.Password);
}

public class WindowsSettingsTests
{
    [Fact]
    public void Linux_settings_are_hidden_and_linux_values_mean_automatic()
    {
        var s = JsonSerializer.Deserialize<AppSettings>("""{ "displays": { "backend": "KScreen" } }""", Json.Options)!;
        Assert.Equal(DisplayBackend.Auto, s.Displays.Backend);
        Assert.False(OnlyOnAttribute.Shows(typeof(DisplayBackend).GetField(nameof(DisplayBackend.KScreen))));
        Assert.True(OnlyOnAttribute.Shows(typeof(GeneralSettings).GetProperty(nameof(GeneralSettings.RunAsAdministrator))));
    }

    [Theory]
    [InlineData("performance", "ded574b5")]
    [InlineData("balanced", "00000000-0000-0000-0000-000000000000")]
    [InlineData("power-saver", "961cc777-2547-4f9d-8174-7d86181b8a7a")]
    public void Linux_power_profiles_map_to_windows_power_modes(string profile, string guidStart) =>
        Assert.StartsWith(guidStart, PowerProfiles.Resolve(profile));
}

public class PackageLimitTests
{
    private const ulong Firmware = 0x004282A800DF82A8; // HP OMEN MAX 16, 85 W / 85 W in 1/8 W units
    private const int Unit = 3;

    [Fact]
    public void Limits_are_read_in_watts() => Assert.Equal(new CpuLimits(85, 85), PackageLimit.Decode(Firmware, Unit));

    [Fact]
    public void Only_the_two_limits_change()
    {
        var value = PackageLimit.With(Firmware, new CpuLimits(45, 120), Unit);
        Assert.Equal(new CpuLimits(45, 120), PackageLimit.Decode(value, Unit));
        Assert.Equal(0UL, (value ^ Firmware) & 0xFFFF8000FFFF8000);
        Assert.Equal(Firmware, PackageLimit.With(value, new CpuLimits(85, 85), Unit));
    }

    [Fact]
    public void The_firmware_lock_is_seen()
    {
        Assert.False(PackageLimit.IsLocked(Firmware));
        Assert.True(PackageLimit.IsLocked(Firmware | 1UL << 63));
    }
}

public class ModernStandbyTests
{
    [Fact]
    public void Standby_lasts_from_screen_off_to_screen_on()
    {
        using var standby = new ModernStandby(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.Null(standby.Since);
        standby.SetDisplay(on: false);
        Assert.NotNull(standby.Since);
        standby.SetDisplay(on: true);
        Assert.Null(standby.Since);
    }

    [Fact]
    public void The_start_of_standby_is_kept_until_the_cooler_loop_runs()
    {
        // Frozen right after the screen goes off, then awake only briefly before sleeping again.
        using var power = new PowerEvents(Microsoft.Extensions.Logging.Abstractions.NullLogger<PowerEvents>.Instance);
        var start = new SensorBridge.Core.Cooling.StandbyStart();
        power.StandbyBegan += start.Note;
        power.Standby.SetDisplay(on: false);
        var first = power.StandbySince;
        power.Standby.SetDisplay(on: true);
        Thread.Sleep(5);
        power.Standby.SetDisplay(on: false);
        power.Standby.SetDisplay(on: true);
        Assert.NotNull(first);
        Assert.Equal(first, start.Take());
        Assert.Null(start.Take());
    }

    [Fact]
    public void The_windows_calls_work()
    {
        // Does nothing on PCs without Modern Standby, such as the build server.
        var log = new WarningLog();
        using (var standby = new ModernStandby(log))
        {
            standby.Start();
            standby.KeepRunning(true);
            standby.KeepRunning(false);
        }
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task Sleep_lasts_until_standby_ends()
    {
        // Not saved: the settings file is shared by all tests.
        var settings = new SettingsStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<SettingsStore>.Instance);
        settings.Current.Mqtt.Enabled = false;
        settings.Current.Mqtt.OfflineDuringPowerTransitions = true;
        using var power = new PowerEvents(Microsoft.Extensions.Logging.Abstractions.NullLogger<PowerEvents>.Instance);
        var bridge = new SensorBridge.Core.HomeAssistant.HomeAssistantBridge(
            new SensorBridge.Core.Mqtt.MqttConnection(settings, Microsoft.Extensions.Logging.Abstractions.NullLogger<SensorBridge.Core.Mqtt.MqttConnection>.Instance),
            power, settings, new RuntimeStateStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<RuntimeStateStore>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SensorBridge.Core.HomeAssistant.HomeAssistantBridge>.Instance);
        bridge.Start();
        var failures = 0;
        bridge.SleepFailed += _ => Interlocked.Increment(ref failures);

        // Asleep: longer than the recovery time, but still offline until the screen comes on.
        bridge.BeginPowerTransition("sleep", TimeSpan.FromMilliseconds(100));
        power.Standby.SetDisplay(on: false);
        await Task.Delay(500);
        Assert.True(bridge.InPowerTransition);
        power.Standby.SetDisplay(on: true);
        Assert.False(bridge.InPowerTransition);
        Assert.Equal(0, failures);

        // Never went to sleep: back online after the recovery time.
        bridge.BeginPowerTransition("sleep", TimeSpan.FromMilliseconds(100));
        for (var i = 0; i < 100 && bridge.InPowerTransition; i++) await Task.Delay(50);
        Assert.False(bridge.InPowerTransition);
        for (var i = 0; i < 100 && failures == 0; i++) await Task.Delay(20);
        Assert.Equal(1, failures);

        // A shutdown that is cancelled or times out is not a failed sleep.
        bridge.BeginPowerTransition("shutdown", TimeSpan.FromMilliseconds(50));
        for (var i = 0; i < 100 && bridge.InPowerTransition; i++) await Task.Delay(50);
        await Task.Delay(50);
        Assert.Equal(1, failures);
        await bridge.StopAsync();
    }

    [Fact]
    public async Task Sleep_options_match_windows()
    {
        var (sleep, hibernate) = await Native.SuspendOptionsAsync();
        Assert.True(sleep || !ModernStandby.IsSupported);
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
        if (key?.GetValue("HibernateEnabled") is 0) Assert.False(hibernate);
    }

    private sealed class WarningLog : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (level >= Microsoft.Extensions.Logging.LogLevel.Warning) Warnings.Add(format(state, ex));
        }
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
        Assert.True(OmenMonCli.TryParseGpuPower(Output(customTgp, boost), out var level));
        Assert.Equal(expected, level);
    }

    [Fact]
    public void Boost_without_custom_tgp_is_not_mistaken_for_a_level()
    {
        Assert.True(OmenMonCli.TryParseGpuPower(Output("Off", "On"), out var level));
        Assert.Null(level);
    }

    [Fact]
    public void An_error_message_is_not_read_as_a_level() =>
        Assert.False(OmenMonCli.TryParseGpuPower("OmenMon\nBIOS (-Bios)\nExpected a GPU power preset: Max[imum] | Med[ium]|Mid[dle] | Min[imum]\n", out _));

    [Theory]
    [InlineData(OmenMon.BasePower, "Min")]
    [InlineData(OmenMon.ExtraPower, "Med")]
    [InlineData(OmenMon.ExtraPowerWithBoost, "Max")]
    [InlineData("Turbo", null)]
    public void Each_level_has_its_command(string level, string? expected) => Assert.Equal(expected, OmenMonCli.CommandValue(level));

    [Fact]
    public void A_missing_configured_path_is_not_replaced_by_another_copy() =>
        Assert.Null(OmenMonCli.FindExecutable(@"C:\does\not\exist\OmenMon.exe", ""));
}

public class KeepAwakeWindowsTests
{
    [Fact]
    public void Power_request_toggles_cleanly()
    {
        using var keepAwake = new KeepAwakeLock(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.False(keepAwake.IsActive);
        keepAwake.Set(true, keepScreenOn: true);
        Assert.True(keepAwake.IsActive);
        keepAwake.Set(true, keepScreenOn: false);
        Assert.True(keepAwake.IsActive);
        keepAwake.Set(false, keepScreenOn: false);
        Assert.False(keepAwake.IsActive);
    }

    [Fact]
    public void Dgpu_state_query_completes_without_throwing()
    {
        var state = SensorBridge.Core.Hardware.DgpuPower.QueryState();
        Assert.True(Enum.IsDefined(state));
    }
}
