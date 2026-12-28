using System.ComponentModel;
using System.Text.Json.Serialization;

namespace SensorBridge.Core.Settings;

/// <summary>
/// Everything a user can configure. Persisted to settings.json.
/// Treat instances held by <see cref="SettingsStore.Current"/> as read-only: to change settings,
/// clone, modify and pass the clone to <see cref="SettingsStore.Save"/>.
/// </summary>
public sealed class AppSettings
{
    private const int CurrentSchemaVersion = 3;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public GeneralSettings General { get; set; } = new();
    public MqttSettings Mqtt { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public HardwareSettings Hardware { get; set; } = new();
    public DisplaySettings Displays { get; set; } = new();
    public AudioSettings Audio { get; set; } = new();
    public MediaSettings Media { get; set; } = new();
    public IdleSettings Idle { get; set; } = new();
    public PowerProfileSettings PowerProfiles { get; set; } = new();
    public PcPowerSettings PcPower { get; set; } = new();
    public KeepAwakeSettings KeepAwake { get; set; } = new();
    public StreamingSettings Streaming { get; set; } = new();
    public AwayModeSettings AwayMode { get; set; } = new();
    public SqmSettings Sqm { get; set; } = new();
    public CoolerSettings Cooler { get; set; } = new();
    public LaptopFanSettings LaptopFans { get; set; } = new();

    /// <summary>Brings settings saved by an older version up to date. Returns true if anything changed.</summary>
    public bool Migrate()
    {
        if (SchemaVersion >= CurrentSchemaVersion) return false;
        if (SchemaVersion < 2)
        {
            foreach (var profile in PowerProfiles.Profiles)
                profile.GpuPower = PowerProfileSettings.DefaultGpuPower(profile.Name);
        }
        else if (SchemaVersion < 3 && !OperatingSystem.IsWindows())
        {
            // GPU power used to be Windows only, so a blank level meant nothing. Now it's applied, so fill in the defaults.
            foreach (var profile in PowerProfiles.Profiles.Where(p => string.IsNullOrWhiteSpace(p.GpuPower)))
                profile.GpuPower = PowerProfileSettings.DefaultGpuPower(profile.Name);
        }
        SchemaVersion = CurrentSchemaVersion;
        return true;
    }

    public IEnumerable<string> Validate()
    {
        if (Mqtt.Enabled && string.IsNullOrWhiteSpace(Mqtt.Host))
            yield return "MQTT: broker host is required.";
        if (string.IsNullOrWhiteSpace(Mqtt.DeviceId) || Mqtt.DeviceId.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-')))
            yield return "MQTT: device ID may only contain letters, digits, '_' and '-'.";

        foreach (var dup in Duplicates(Displays.Displays.Select(d => d.Name)))
            yield return $"Displays: name '{dup}' is used more than once.";
        foreach (var d in Displays.Displays.Where(d => string.IsNullOrWhiteSpace(d.Name) || string.IsNullOrWhiteSpace(d.MonitorId)))
            yield return $"Displays: every display needs a name and a monitor ID (check '{d.Name}').";
        foreach (var name in new[] { Displays.LaptopDisplay, Displays.FallbackDisplay }.Where(n => !string.IsNullOrWhiteSpace(n)))
            if (!Displays.Displays.Any(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
                yield return $"Displays: '{name}' is not one of the configured displays.";
        foreach (var dup in Duplicates(Audio.Sinks.Select(s => s.Name)))
            yield return $"Audio: output name '{dup}' is used more than once.";

        foreach (var curve in Cooler.Curves)
        {
            if (string.IsNullOrWhiteSpace(curve.Name) || curve.Name.Equals("Manual", StringComparison.OrdinalIgnoreCase))
                yield return "Cooler: curve names must be non-empty and cannot be 'Manual'.";
            if (!Cooling.FanCurve.TryParse(curve.Points, out _, out var error))
                yield return $"Cooler: curve '{curve.Name}' is invalid: {error}";
        }
        foreach (var curve in LaptopFans.Curves)
        {
            if (string.IsNullOrWhiteSpace(curve.Name)
                || curve.Name.Equals("Auto", StringComparison.OrdinalIgnoreCase)
                || curve.Name.Equals("Max", StringComparison.OrdinalIgnoreCase)
                || curve.Name.Equals("Manual", StringComparison.OrdinalIgnoreCase))
                yield return "Built-in fans: curve names must be non-empty and cannot be 'Auto', 'Max' or 'Manual'.";
            if (!Cooling.FanCurve.TryParse(curve.Points, out _, out var error))
                yield return $"Built-in fans: curve '{curve.Name}' is invalid: {error}";
        }
        if (!HexId.TryParse(Cooler.VendorId, out _) || !HexId.TryParse(Cooler.ProductId, out _))
            yield return "Cooler: vendor and product IDs must be hex values such as 0x374A.";

        foreach (var p in PowerProfiles.Profiles.Where(p => string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Guid)))
            yield return $"Power profiles: '{p.Name}' needs a name and a profile.";
        if (!string.IsNullOrWhiteSpace(PowerProfiles.ManualGpuPower) && !Platform.OmenMon.IsLevel(PowerProfiles.ManualGpuPower))
            yield return $"Power mode: GPU power '{PowerProfiles.ManualGpuPower}' isn't one of {string.Join(", ", Platform.OmenMon.GpuPowerLevels)}.";
        if (PowerProfiles.CpuPl2Watts < PowerProfiles.CpuPl1Watts)
            yield return "Power mode: the CPU boost limit (PL2) can't be lower than the sustained limit (PL1).";
        foreach (var p in PowerProfiles.Profiles.Where(p => !string.IsNullOrWhiteSpace(p.GpuPower) && !Platform.OmenMon.IsLevel(p.GpuPower)))
            yield return $"Power profiles: '{p.GpuPower}' is not a GPU power level (check '{p.Name}').";
    }

    private static IEnumerable<string> Duplicates(IEnumerable<string> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n))
             .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
             .Where(g => g.Count() > 1)
             .Select(g => g.Key);
}

public abstract class FeatureSettings
{
    [Setting("Enabled", Order = -100)]
    public bool Enabled { get; set; } = true;
}

public enum AppTheme { [Description("Follow the desktop")] System, Light, Dark }
public enum LogVerbosity { [Description("Debug (very detailed)")] Debug, Information, Warning, Error }

public sealed class GeneralSettings
{
    [Setting("Run as administrator", Order = 1,
        Description = "Relaunches elevated on startup. Needed for CPU temperature/power and NVMe sensors. Uses the autostart task when available so no UAC prompt appears.")]
    [OnlyOn(OnlyOn.Windows)]
    public bool RunAsAdministrator { get; set; } = true;

    [Setting("Start minimised to tray", Order = 2,
        Description = "After an update or restart. At sign-in SensorBridge always starts in the tray, and opening it yourself always shows the window.")]
    public bool StartMinimized { get; set; } = true;

    [Setting("Close button minimises to tray", Order = 3, Description = "Use Quit in the tray menu to exit.")]
    public bool CloseToTray { get; set; } = true;

    [Setting("Show tray notifications", Order = 4)]
    public bool ShowNotifications { get; set; } = true;

    [Setting("Notify on MQTT connection errors", Order = 5,
        Description = "Show a notification if MQTT stays unreachable for a minute. Off by default; status is always shown in the app and tray menu.")]
    public bool NotifyOnMqttErrors { get; set; }

    [Setting("Theme", Order = 6)]
    public AppTheme Theme { get; set; } = AppTheme.System;

    [Setting("Log level", Order = 7)]
    public LogVerbosity LogLevel { get; set; } = LogVerbosity.Information;
}

public enum MqttProtocol { [Description("MQTT 3.1.1")] V311, [Description("MQTT 5.0")] V500 }

public sealed class MqttSettings
{
    [Setting("Connect to MQTT", Order = 0, Description = "Turn off to use SensorBridge locally without Home Assistant.")]
    public bool Enabled { get; set; } = true;

    [Setting("Broker host", Order = 1)]
    public string Host { get; set; } = "homeassistant.local";

    [Setting("Port", Order = 2, Min = 1, Max = 65535)]
    public int Port { get; set; } = 1883;

    [Setting("Username", Order = 3)]
    public string Username { get; set; } = "";

    [Setting("Password", Order = 4), Secret]
    [JsonConverter(typeof(SecretStringConverter))]
    public string Password { get; set; } = "";

    [Setting("Use TLS", Order = 5)]
    public bool UseTls { get; set; }

    [Setting("Allow untrusted TLS certificates", Order = 6)]
    public bool AllowUntrustedCertificates { get; set; }

    [Setting("MQTT protocol version", Order = 7, Description = "5.0 lets SensorBridge tell you when another client with the same ID takes over the connection.")]
    public MqttProtocol Protocol { get; set; } = MqttProtocol.V500;

    [Setting("Device ID", Order = 10, Description = "Used in topics and entity IDs. Changing it creates a new device in Home Assistant.")]
    public string DeviceId { get; set; } = "my_pc";

    [Setting("Device name", Order = 11)]
    public string DeviceName { get; set; } = "My PC";

    [Setting("Model", Order = 12)]
    public string Model { get; set; } = "";

    [Setting("Manufacturer", Order = 13)]
    public string Manufacturer { get; set; } = "";

    [Setting("Client ID", Order = 14, Description = "Blank = device ID. PCs that share a device in Home Assistant need the same one: the PC you are using takes over the connection.")]
    public string ClientId { get; set; } = "";

    [Setting("Base topic", Order = 15, Description = "{device_id} is replaced with the device ID.")]
    public string BaseTopic { get; set; } = "sensor_bridge/{device_id}";

    [Setting("Discovery prefix", Order = 16)]
    public string DiscoveryPrefix { get; set; } = "homeassistant";

    [Setting("Publish interval (seconds)", Order = 20, Min = 1, Max = 300,
        Description = "Changed values are published at most this often. Command results are published immediately.")]
    public int PublishIntervalSeconds { get; set; } = 5;

    [Setting("Full refresh interval (seconds)", Order = 21, Min = 10, Max = 3600,
        Description = "Republishes every state even when nothing changed.")]
    public int FullRefreshSeconds { get; set; } = 60;

    [Setting("Accept retained command messages", Order = 22,
        Description = "Home Assistant never sends retained commands. Retained ones are usually left over from scripts or tools and re-trigger actions on every reconnect.")]
    public bool AcceptRetainedCommands { get; set; }

    [Setting("Show as offline while sleeping", Order = 23,
        Description = "Marks the device unavailable in Home Assistant during sleep, hibernate, restart and shutdown.")]
    public bool OfflineDuringPowerTransitions { get; set; } = true;

    [JsonIgnore] public string EffectiveClientId => string.IsNullOrWhiteSpace(ClientId) ? DeviceId : ClientId.Trim();
    [JsonIgnore] public string ResolvedBaseTopic => BaseTopic.Replace("{device_id}", DeviceId).TrimEnd('/');
}

public sealed class UpdateSettings
{
    [Setting("Check for updates automatically", Order = 1)]
    public bool CheckAutomatically { get; set; } = true;

    [Setting("Install updates automatically", Order = 2, Description = "Downloads new versions and restarts into them without asking.")]
    public bool InstallAutomatically { get; set; }

    [Setting("Check interval (hours)", Order = 3, Min = 1, Max = 168)]
    public int CheckIntervalHours { get; set; } = 6;

    [Setting("Include pre-releases", Order = 4)]
    public bool IncludePrereleases { get; set; }

    [Setting("Repository URL", Order = 5)]
    public string RepositoryUrl { get; set; } = "https://github.com/maltyjava/SensorBridge";

    [Setting("GitHub access token", Order = 6, Description = "Needed while the repository is private: a fine-grained token with read-only 'Contents' access to this repository."), Secret]
    [JsonConverter(typeof(SecretStringConverter))]
    public string GitHubToken { get; set; } = "";
}

public sealed class HardwareSettings : FeatureSettings
{
    [Setting("Update interval (seconds)", Order = 1, Min = 1, Max = 60)]
    public int UpdateIntervalSeconds { get; set; } = 2;

    [Setting("CPU sensors", Order = 2)] public bool Cpu { get; set; } = true;
    [Setting("GPU sensors", Order = 3)] public bool Gpu { get; set; } = true;
    [Setting("Memory sensors", Order = 4)] public bool Memory { get; set; } = true;
    [Setting("Storage sensors", Order = 5)] public bool Storage { get; set; } = true;
    [Setting("Motherboard sensors", Order = 6, Description = "Fans and voltages on some boards. Only needed for extra sensors.")] public bool Motherboard { get; set; }

    [Setting("Drive update interval (seconds)", Order = 7, Min = 5, Max = 600, Description = "How often to read NVMe temperature and free space. These queries go to the drives themselves, so they run less often than the other sensors.")]
    public int DriveIntervalSeconds { get; set; } = 30;

    [Setting("Re-open sensors after resume", Order = 10, Description = "Looks for sensors again after sleep, which avoids stale readings on some machines.")]
    public bool ReopenAfterResume { get; set; } = true;

    [Setting("Use nvidia-smi when GPU data is missing", Order = 11)]
    public bool NvidiaSmiFallback { get; set; } = true;

    /// <summary>Extra sensors chosen on the Sensors page. Each one becomes its own Home Assistant entity.</summary>
    public List<CustomSensor> CustomSensors { get; set; } = [];
}

public sealed class CustomSensor
{
    public string SensorId { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Sensor type (Temperature, Power, …); picks the unit and device class.</summary>
    public string Type { get; set; } = "";
}

/// <summary>Auto is for both; Native and PowerShellModule are Windows ways, the others Linux ones (see <see cref="OnlyOnAttribute"/>).</summary>
public enum DisplayBackend
{
    [Description("Automatic")] Auto,
    [Description("Windows display API only"), OnlyOn(OnlyOn.Windows)] Native,
    [Description("DisplayConfig PowerShell module"), OnlyOn(OnlyOn.Windows)] PowerShellModule,
    [Description("KDE Plasma (kscreen-doctor)"), OnlyOn(OnlyOn.Linux)] KScreen,
    [Description("wlroots compositors (wlr-randr)"), OnlyOn(OnlyOn.Linux)] WlrRandr,
    [Description("X11 (xrandr)"), OnlyOn(OnlyOn.Linux)] XRandr,
}

public sealed class DisplaySettings : FeatureSettings
{
    [Setting("Displays", Order = 1, Description = "Monitor ID is part of the EDID hardware ID (e.g. GSM5BBF). Use 'Detect monitors' to fill it in. The order here is the order of the Home Assistant drop-down, and the priority when a display is switched on: unless Multiple is selected, only the highest one stays on.")]
    public List<DisplayEntry> Displays { get; set; } = [];

    [Setting("Laptop screen", Order = 2, Description = "Kept off whenever another display is connected: if the desktop turns it on (e.g. because the active monitor was switched off), SensorBridge switches to the fallback display instead."), Choices(ChoiceSources.OptionalDisplays)]
    public string LaptopDisplay { get; set; } = "";

    [Setting("Fallback display", Order = 3, Description = "Used instead of the laptop screen, and when a requested display isn't connected (e.g. a virtual display dongle). If it isn't connected either, any other connected display is used."), Choices(ChoiceSources.OptionalDisplays)]
    public string FallbackDisplay { get; set; } = "";

    [Setting("Switching method", Order = 4, Description = "Automatic picks the tool for the desktop you are using.",
        WindowsDescription = "Automatic uses the Windows display API and falls back to the DisplayConfig PowerShell module if it is installed.")]
    [JsonConverter(typeof(LenientEnumConverter<DisplayBackend>))]
    public DisplayBackend Backend
    {
        get;
        // A method from the other system (a settings file copied across) means Automatic here.
        set => field = OnlyOnAttribute.Shows(typeof(DisplayBackend).GetField(value.ToString())) ? value : DisplayBackend.Auto;
    } = DisplayBackend.Auto;

    [Setting("Settle time after switching (seconds)", Order = 5, Min = 0, Max = 120,
        Description = "Keeps reporting the requested display while slow outputs (HDMI TVs) negotiate.")]
    public int SwitchSettleSeconds { get; set; } = 30;

    [Setting("Audio switch delay (ms)", Order = 6, Min = 0, Max = 30000)]
    public int AudioSwitchDelayMs { get; set; } = 2000;

    [Setting("Poll interval (seconds)", Order = 7, Min = 1, Max = 60)]
    public int PollIntervalSeconds { get; set; } = 5;
}

public sealed class DisplayEntry
{
    [Setting("Name")] public string Name { get; set; } = "";
    [Setting("Monitor ID")] public string MonitorId { get; set; } = "";
    [Setting("Audio output"), Choices(ChoiceSources.AudioSinks)] public string AudioSink { get; set; } = "";
}

public sealed class AudioSettings : FeatureSettings
{
    [Setting("Outputs", Order = 1, Description = "'Device name contains' is matched against the playback device name. Use 'Detect devices'. The order here is the order of the Home Assistant drop-down.")]
    public List<AudioSinkEntry> Sinks { get; set; } = [];

    [Setting("Poll interval (seconds)", Order = 2, Min = 1, Max = 60, Description = "Changes are also picked up instantly.")]
    public int PollIntervalSeconds { get; set; } = 10;
}

public sealed class AudioSinkEntry
{
    [Setting("Name")] public string Name { get; set; } = "";
    [Setting("Device name contains")] public string Match { get; set; } = "";
}

public enum MediaDetection { [Description("Any app making sound")] AudioLevel, [Description("Media apps reporting 'playing'")] MediaSession, [Description("Either")] Either }

public sealed class MediaSettings : FeatureSettings
{
    [Setting("Detection", Order = 1, Description = "Audio level: any app producing sound. Media session: an app reporting 'playing' over MPRIS.",
        WindowsDescription = "Audio level: any app producing sound. Media session: an app reporting 'playing' to Windows.")]
    public MediaDetection Detection { get; set; } = MediaDetection.AudioLevel;

    [Setting("Audio level threshold", Order = 2, Min = 0, Max = 1)]
    public double PeakThreshold { get; set; } = 0.001;

    [Setting("Publish now playing (title, artist, app)", Order = 3)]
    public bool PublishNowPlaying { get; set; } = true;

    [Setting("Poll interval (seconds)", Order = 4, Min = 1, Max = 60)]
    public int PollIntervalSeconds { get; set; } = 2;
}

public sealed class IdleSettings : FeatureSettings
{
    [Setting("Active threshold (seconds)", Order = 1, Min = 1, Max = 3600, Description = "Reported as Active if there was keyboard or mouse input within this time.")]
    public int ActiveThresholdSeconds { get; set; } = 4;
}

public sealed class PowerProfileSettings : FeatureSettings
{
    [Setting("Power modes", Order = 1, Description = "power-profiles-daemon profiles: performance, balanced or power-saver. Windows power mode GUIDs are understood too. GPU power (HP OMEN laptops) is set with each mode while 'GPU power follows the power mode' is on.",
        WindowsDescription = "Windows 11 power mode overlay GUIDs. A GUID prefix is resolved from the registry. GPU power (HP OMEN laptops, through OmenMon) is set with each mode while 'GPU power follows the power mode' is on; leave it empty to not change it.")]
    public List<PowerProfileEntry> Profiles { get; set; } = OperatingSystem.IsWindows()
        ?
        [
            new() { Name = "Performance", Guid = "ded574b5-45a0-4f42-8737-46345c09c238", GpuPower = DefaultGpuPower("Performance") },
            new() { Name = "Balanced", Guid = "00000000-0000-0000-0000-000000000000", GpuPower = DefaultGpuPower("Balanced") },
            new() { Name = "Eco", Guid = "961cc777-2547-4f9d-8174-7d86181b8a7a", GpuPower = DefaultGpuPower("Eco") },
        ]
        :
        [
            new() { Name = "Performance", Guid = "performance", GpuPower = DefaultGpuPower("Performance") },
            new() { Name = "Balanced", Guid = "balanced", GpuPower = DefaultGpuPower("Balanced") },
            new() { Name = "Eco", Guid = "power-saver", GpuPower = DefaultGpuPower("Eco") },
        ];

    [Setting("Poll interval (seconds)", Order = 2, Min = 1, Max = 60)]
    public int PollIntervalSeconds { get; set; } = 5;

    [Setting("GPU power follows the power mode", Order = 3, Description = "HP OMEN laptops: each power mode sets its own GPU power. Off: the GPU power below is kept whatever the mode.")]
    public bool GpuFollowsPowerMode { get; set; } = true;

    [Setting("GPU power", Order = 4, Description = "Used while GPU power doesn't follow the power mode. Base Power is the lowest, Extra Power raises the GPU's power limit (custom TGP), Extra Power with Boost adds Dynamic Boost on top."), Choices(ChoiceSources.GpuPowerLevels)]
    public string ManualGpuPower { get; set; } = Platform.OmenMon.ExtraPowerWithBoost;

    [Setting("Limit CPU power", Order = 5, Description = "Intel CPUs: sets the package power limits below, and sets them again whenever the firmware changes them (HP laptops do on every power mode change). Turned off, the firmware's limits are put back. On Windows this needs administrator rights and the PawnIO driver. While Omen Gaming Hub runs, PL1 below is the one limit used, and it can only lower the CPU below what Omen Gaming Hub allows.")]
    public bool CpuLimitEnabled { get; set; }

    [Setting("CPU sustained limit, PL1 (W)", Order = 6, Min = 5, Max = 300)]
    public int CpuPl1Watts { get; set; } = 80;

    [Setting("CPU boost limit, PL2 (W)", Order = 7, Min = 5, Max = 300)]
    public int CpuPl2Watts { get; set; } = 80;

    [Setting("OmenMon.exe path", Order = 8, Description = "Leave empty to use the copy of OmenMon that's running, or the one last seen running."), OnlyOn(OnlyOn.Windows)]
    public string OmenMonPath { get; set; } = "";

    internal static string DefaultGpuPower(string modeName) => modeName switch
    {
        "Performance" => Platform.OmenMon.ExtraPowerWithBoost,
        "Balanced" => Platform.OmenMon.ExtraPower,
        "Eco" => Platform.OmenMon.BasePower,
        _ => "",
    };
}

public sealed class PowerProfileEntry
{
    [Setting("Name")] public string Name { get; set; } = "";
    [Setting("Profile")] public string Guid { get; set; } = "";
    [Setting("GPU power"), Choices(ChoiceSources.GpuPowerLevels)] public string GpuPower { get; set; } = "";
}

public enum SleepMethod { [Description("Sleep")] Native, [Description("Legacy rundll32 (as in 1.x)")] LegacyRundll32 }

public sealed class PcPowerSettings : FeatureSettings
{
    [Setting("Sleep method", Order = 1,
        Description = "Sleep starts standby the way this PC supports. Legacy rundll32 matches SensorBridge 1.x, which hibernates instead of sleeping when hibernation is enabled.")]
    [OnlyOn(OnlyOn.Windows)]
    public SleepMethod SleepMethod { get; set; } = SleepMethod.Native;

    [Setting("Restart delay (seconds)", Order = 2, Min = 0, Max = 600)]
    public int RestartDelaySeconds { get; set; } = 30;

    [Setting("Shutdown delay (seconds)", Order = 3, Min = 0, Max = 600)]
    public int ShutdownDelaySeconds { get; set; } = 30;

    [Setting("Back online after failed sleep (seconds)", Order = 4, Min = 5, Max = 600,
        Description = "If the PC doesn't actually sleep, availability is restored after this long.")]
    public int SleepRecoverySeconds { get; set; } = 30;

    [Setting("Back online after failed hibernate (seconds)", Order = 5, Min = 5, Max = 600)]
    public int HibernateRecoverySeconds { get; set; } = 45;
}

public sealed class KeepAwakeSettings : FeatureSettings
{
    [Setting("Keep screen on", Order = 1,
        Description = "Also stops the display from turning off while Keep awake is on.",
        WindowsDescription = "Also stops the display from turning off while Keep awake is on. Recommended on Modern Standby laptops, which enter standby when the screen turns off.")]
    public bool KeepScreenOn { get; set; } = true;

    [Setting("Remember across restarts", Order = 2,
        Description = "Restores Keep awake when SensorBridge starts again.")]
    public bool RestoreOnStartup { get; set; }
}

public sealed class StreamingSettings : FeatureSettings
{
    [Setting("Streaming processes", Order = 1, Description = "Streaming is also Active while any of these processes run (one per line).",
        WindowsDescription = "Streaming is also Active while any of these processes run (one per line, without .exe).")]
    public List<string> ProcessNames { get; set; } = ["sunshine_wgc_capture"];

    [Setting("Sunshine HTTP port", Order = 2, Min = 0, Max = 65535,
        Description = "Queries http://127.0.0.1:<port>/serverinfo on Sunshine, Apollo or Butterpollo to check whether a session is active. 0 = don't check.")]
    public int HttpPort { get; set; } = 47989;

    [Setting("Sunshine video port", Order = 3, Min = 0, Max = 65535,
        Description = "Fallback UDP port check when the HTTP port isn't reachable (base port + 9). 0 = don't check.")]
    public int VideoPort { get; set; } = 47998;

    [Setting("Grace period after remote ON (seconds)", Order = 4, Min = 0, Max = 600)]
    public int GraceSeconds { get; set; } = 30;

    [Setting("Auto-clear remote ON after (seconds)", Order = 5, Min = 0, Max = 3600)]
    public int WatchdogSeconds { get; set; } = 60;

    [Setting("Poll interval (seconds)", Order = 6, Min = 1, Max = 60)]
    public int PollIntervalSeconds { get; set; } = 8;
}

public sealed class AwayModeSettings : FeatureSettings
{
    [Setting("Display", Order = 1), Choices(ChoiceSources.Displays)]
    public string Display { get; set; } = "Virtual";

    [Setting("Audio output", Order = 2, Description = "Only used when the away display has no audio output of its own (set under Displays)."), Choices(ChoiceSources.AudioSinks)]
    public string AudioSink { get; set; } = "Virtual";

    [Setting("Mute audio", Order = 3)]
    public bool MuteAudio { get; set; } = true;

    [Setting("Restore display and audio when turned off", Order = 4)]
    public bool RestoreOnExit { get; set; }
}

public sealed class SqmSettings : FeatureSettings
{
    public SqmSettings() => Enabled = false;

    [Setting("SSH host", Order = 1, Description = "Host or alias from ~/.ssh/config. Key-based login is required.",
        WindowsDescription = "Host or alias from %USERPROFILE%\\.ssh\\config. Key-based login is required.")]
    public string SshHost { get; set; } = "router";

    [Setting("Status command", Order = 2)]
    public string StatusCommand { get; set; } = "tc qdisc show dev pppoe-wan";

    [Setting("Enabled when output contains", Order = 3)]
    public string EnabledMarker { get; set; } = "cake";

    [Setting("Enable commands", Order = 4, Description = "Run in order, one per line.")]
    public List<string> EnableCommands { get; set; } =
        ["uci set sqm.@queue[0].enabled='1' && uci commit sqm", "/etc/init.d/sqm restart"];

    [Setting("Disable commands", Order = 5, Description = "Run in order, one per line.")]
    public List<string> DisableCommands { get; set; } =
        ["uci set sqm.@queue[0].enabled='0' && uci commit sqm", "/etc/init.d/sqm stop"];

    [Setting("Poll interval (seconds)", Order = 6, Min = 10, Max = 3600)]
    public int PollIntervalSeconds { get; set; } = 30;

    [Setting("Command timeout (seconds)", Order = 7, Min = 2, Max = 120)]
    public int CommandTimeoutSeconds { get; set; } = 10;
}

public enum CoolerStartup { [Description("Restore last state")] RestoreLast, [Description("Leave as it is")] KeepDeviceState, [Description("Turn off")] TurnOff, [Description("Start the default preset")] StartPreset }
public enum CoolerResume { [Description("Restore the state before sleep")] RestoreBeforeSleep, [Description("Leave as it is")] KeepDeviceState, [Description("Start the default preset")] StartPreset }
public enum CoolerTemperatureSource { [Description("CPU package")] CpuPackage, [Description("Hottest CPU core")] CpuCoreMax, [Description("Hottest of CPU and GPU")] Hottest }

public sealed class CoolerSettings : FeatureSettings
{
    public CoolerSettings() => Enabled = false;

    [Setting("Vendor ID", Order = 1)] public string VendorId { get; set; } = "0x374A";
    [Setting("Product ID", Order = 2)] public string ProductId { get; set; } = "0xB101";

    [Setting("Fan curves", Order = 3, Description = "Points are temperature:speed pairs, e.g. '40:20, 60:40, 80:70'. Each curve becomes a preset.")]
    public List<FanCurveEntry> Curves { get; set; } =
    [
        new() { Name = "Quiet", Points = "0:1, 40:1, 50:1, 60:1, 70:5, 80:5, 90:10, 100:20" },
        new() { Name = "Balanced", Points = "0:10, 10:12, 20:13, 40:14, 50:18, 60:21, 70:25, 80:28, 90:32, 100:36" },
        new() { Name = "Gaming", Points = "0:15, 40:20, 50:30, 60:40, 70:55, 80:70, 90:85, 100:100" },
    ];

    [Setting("Smooth between curve points", Order = 4, Description = "Off = step to each point's speed (SensorBridge 1.x behaviour).")]
    public bool InterpolateCurve { get; set; }

    [Setting("Temperature source", Order = 5)]
    public CoolerTemperatureSource TemperatureSource { get; set; } = CoolerTemperatureSource.CpuPackage;

    [Setting("Curve update interval (seconds)", Order = 6, Min = 1, Max = 60)]
    public int CurveIntervalSeconds { get; set; } = 3;

    [Setting("Temperature samples to average", Order = 7, Min = 1, Max = 60)]
    public int TemperatureSamples { get; set; } = 5;

    [Setting("Hysteresis (°C)", Order = 8, Min = 0, Max = 20, Description = "The fan speeds up immediately but only slows down once the temperature has dropped this far.")]
    public double HysteresisCelsius { get; set; } = 3;

    [Setting("Default manual speed (%)", Order = 9, Min = 1, Max = 100)]
    public int DefaultManualSpeed { get; set; } = 30;

    [Setting("On startup", Order = 10)]
    public CoolerStartup StartupBehavior { get; set; } = CoolerStartup.RestoreLast;

    [Setting("Default preset", Order = 11, Description = "Started at startup and after waking when those are set to 'Start the default preset'."), Choices(ChoiceSources.CoolerPresets)]
    public string StartupPreset { get; set; } = "Balanced";

    [Setting("Turn off when the PC sleeps", Order = 12, Description = "On Windows laptops with Modern Standby, sleep begins whenever the screen goes off. The cooler stops right away, and comes back on if something is still working and the PC gets hot.")]
    public bool TurnOffOnSleep { get; set; }

    [Setting("Turn off when the PC shuts down", Order = 13, Description = "Also when you sign out or restart. Laptops keep their USB ports powered when they're off, which would keep the cooler running.")]
    public bool TurnOffOnShutdown { get; set; } = true;

    [Setting("After the PC wakes", Order = 14, Description = "Restoring returns the cooler to the state it was in before sleep; if it was switched off less than 30 seconds before sleeping (e.g. by a Home Assistant sleep script), it returns to the state before that. A command received after waking always wins.")]
    public CoolerResume ResumeBehavior { get; set; } = CoolerResume.RestoreBeforeSleep;

    /// <summary>Settings files from before <see cref="ResumeBehavior"/> had this on/off switch instead.</summary>
    [JsonPropertyName("restoreAfterResume"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyRestoreAfterResume
    {
        get => null;
        set { if (value == false) ResumeBehavior = CoolerResume.KeepDeviceState; }
    }
}

public enum LaptopFanStartup { [Description("Restore last mode")] RestoreLast, [Description("BIOS Auto")] Auto, [Description("Start the default preset")] StartPreset }

public sealed class LaptopFanSettings : FeatureSettings
{
    public LaptopFanSettings() => Enabled = !OperatingSystem.IsWindows();

    [Setting("Fan curves", Order = 1, Description = "Points are temperature:speed pairs, e.g. '50:35, 75:70, 90:100'. Each curve becomes a preset."), OnlyOn(OnlyOn.Linux)]
    public List<FanCurveEntry> Curves { get; set; } =
    [
        new() { Name = "Quiet", Points = "0:20, 55:30, 70:45, 80:65, 90:85, 95:100" },
        new() { Name = "Balanced", Points = "0:25, 50:35, 65:50, 75:65, 85:85, 92:100" },
        new() { Name = "Performance", Points = "0:35, 50:45, 60:60, 70:75, 80:90, 88:100" },
    ];

    [Setting("Smooth between curve points", Order = 2, Description = "Blends fan speed smoothly between curve points."), OnlyOn(OnlyOn.Linux)]
    public bool InterpolateCurve { get; set; } = true;

    [Setting("Temperature source", Order = 3), OnlyOn(OnlyOn.Linux)]
    public CoolerTemperatureSource TemperatureSource { get; set; } = CoolerTemperatureSource.Hottest;

    [Setting("Curve update interval (seconds)", Order = 4, Min = 1, Max = 60), OnlyOn(OnlyOn.Linux)]
    public int CurveIntervalSeconds { get; set; } = 2;

    [Setting("Temperature samples to average", Order = 5, Min = 1, Max = 60), OnlyOn(OnlyOn.Linux)]
    public int TemperatureSamples { get; set; } = 3;

    [Setting("Hysteresis (°C)", Order = 6, Min = 0, Max = 20, Description = "Fans ramp up immediately but only slow down once the temperature drops this far."), OnlyOn(OnlyOn.Linux)]
    public double HysteresisCelsius { get; set; } = 3;

    [Setting("Default manual speed (%)", Order = 7, Min = 1, Max = 100), OnlyOn(OnlyOn.Linux)]
    public int DefaultManualSpeed { get; set; } = 60;

    [Setting("On startup", Order = 8), OnlyOn(OnlyOn.Linux)]
    public LaptopFanStartup StartupBehavior { get; set; } = LaptopFanStartup.RestoreLast;

    [Setting("Default preset", Order = 9, Description = "Used on first launch and when 'On startup' is set to 'Start the default preset'."), Choices(ChoiceSources.LaptopFanPresets), OnlyOn(OnlyOn.Linux)]
    public string StartupPreset { get; set; } = "Balanced";
}

public sealed class FanCurveEntry
{
    [Setting("Name")] public string Name { get; set; } = "";
    [Setting("Points (°C:%)")] public string Points { get; set; } = "";
}

public static class HexId
{
    public static bool TryParse(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out value) && value is >= 0 and <= 0xFFFF;
    }
}
