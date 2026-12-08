# SensorBridge (Linux)

Linux PC sensors and controls for Home Assistant over MQTT, in one app with a tray icon and a settings GUI. This is the `linux` branch; the Windows version is on `main`. Topics, entity IDs and payloads are the same, so a dual-boot PC can use the same device ID on both.

| Feature | How it works on Linux |
| --- | --- |
| Hardware sensors | hwmon, RAPL, DRM and cpufreq (sysfs), NVML for NVIDIA |
| Displays | `kscreen-doctor` (KDE Plasma), `wlr-randr` (wlroots compositors) or `xrandr` (X11). GNOME on Wayland isn't supported |
| Audio, media level | `pactl`, and `pw-record` (PipeWire) or `parec` (PulseAudio) |
| Now playing | MPRIS |
| Idle detection | Wayland `ext-idle-notify`, Mutter (GNOME) or `xprintidle` (X11) |
| Power mode | power-profiles-daemon; GPU power through HP's firmware (acpi_call); CPU PL1/PL2 through powercap |
| PC power, sleep and resume | systemd-logind |
| Game streaming | Sunshine's UDP video port (47998), and/or process names |
| Laptop cooler, away mode, router SQM | As on Windows |

Differences from Windows:
- **GPU power** (HP OMEN laptops) uses the same firmware call as OmenMon: Base Power, Extra Power (custom TGP) or Extra Power with Boost (adds Dynamic Boost; needs `nvidia-powerd` running). It follows the power mode, or stays at a level you choose when 'Follow power mode' is off. It needs the `acpi_call` kernel module (Arch: `acpi_call-dkms`).
- **CPU power limit** (Intel) sets PL1 and PL2 on both RAPL copies (MSR and MMIO) and sets them again when the firmware changes them. Turned off, the earlier limits are put back.
- **Hibernate** needs a swap partition or file; zram alone isn't enough.
- **Secrets** are encrypted with a key in `secret.key` beside `settings.json`, readable only by you. That protects a copied settings file, not a copied folder (Windows uses DPAPI).
- **Audio devices** have different names, and sensors published from the Sensors page have different IDs, so pick those again.
- **iGPU load (Intel)** is the share of time the GPU was awake (not in RC6), which reads higher than Windows' 3D load.
- **Free space** only counts mounted file systems.

## Install

Needs `busctl`, `lsblk` (systemd, util-linux), `gdbus` (glib2), `pactl`/`parec` (libpulse), `pw-record` (PipeWire), and optionally `notify-send`.

1. Download **Install-SensorBridge.desktop** from the newest `linux-v…` [release](../../releases) and open it (if your file manager asks, choose to trust or run it). It downloads the newest AppImage, which copies itself to `~/.local/bin/SensorBridge.AppImage`, adds SensorBridge to your app menu, turns on **Start at sign-in** and opens. The same from a terminal:
   ```
   curl -fsSL https://raw.githubusercontent.com/maltyjava/SensorBridge/linux/install/install.sh | sh
   ```
   Or download the AppImage itself, make it executable and run it: it installs itself the same way. Updates replace `~/.local/bin/SensorBridge.AppImage` in place.
2. If SensorBridge says it needs access to hardware, click **Grant access**. It asks for the administrator password once and installs `/etc/udev/rules.d/70-sensorbridge.rules`, which lets your user read CPU power, set the CPU power limit and use the cooler. On HP laptops it also installs `/usr/local/libexec/sensorbridge-gpu-power` (a helper that accepts only the three GPU power levels), a polkit rule `/etc/polkit-1/rules.d/49-sensorbridge.rules` that lets your user run it without a password, and `/etc/modules-load.d/sensorbridge.conf` to load acpi_call at boot. SensorBridge itself never runs as root. Delete those files to undo.
3. **Settings → General → Start at sign-in** installs a systemd user service.

To reuse Windows settings, copy `%AppData%\SensorBridge\settings.json` to `~/.config/SensorBridge/` and enter the MQTT password and GitHub token again.

Settings, state and logs live in `~/.config/SensorBridge`. Command-line options: `--minimized`, `--data-dir <folder>`, `--enable-autostart`.

## Development

Requirements: the .NET 10 SDK.

```
dotnet build SensorBridge.slnx
dotnet test SensorBridge.slnx
dotnet run --project src/SensorBridge.App -- --data-dir /tmp/sb-dev
```

Tip: in the dev data folder, turn MQTT off (or change the base topic and discovery prefix) so a dev copy never fights the installed one.

### Layout

```
src/SensorBridge.Core        Everything that isn't UI
src/SensorBridge.App         Avalonia app: tray, window, view models, views, updates, autostart
tests/SensorBridge.Tests     Home Assistant compatibility, fan curves, cooler protocol, Linux tool parsing, settings
```

### Adding a setting

Add a property with a `[Setting]` attribute to the relevant section in `Core/Settings/AppSettings.cs`:

```csharp
[Setting("Poll interval (seconds)", Min = 1, Max = 60, Description = "How often to check.")]
public int PollIntervalSeconds { get; set; } = 5;
```

The Settings page shows it automatically (bool → toggle, number → number box, enum → drop-down, `List<T>` → table, `[Secret]` → password box, `[Choices("displays")]` → drop-down of display names). Saving restarts the feature that owns the section.

### Adding a feature

1. Add a settings section deriving from `FeatureSettings` and a property for it on `AppSettings`.
2. Create `Core/Features/MyFeature.cs`:

```csharp
public sealed partial class MyFeature(FeatureContext context) : FeatureBase<MySettings>(context)
{
    public override string Id => "myfeature";
    public override string DisplayName => "My feature";
    public override string Description => "What it does.";

    protected override MySettings SelectSettings(AppSettings s) => s.MyFeature;

    protected override Task OnStartAsync(CancellationToken ct)
    {
        RunEvery(() => TimeSpan.FromSeconds(Settings.PollIntervalSeconds), _ =>
        {
            Publish("sensors/my_value", ReadSomething());
            return Task.CompletedTask;
        }, "My poll");
        return Task.CompletedTask;
    }

    public Task SetAsync(bool on) => RunCommandAsync($"My switch → {on}", () => { /* do it */ return Task.CompletedTask; });

    protected override IEnumerable<Entity> BuildEntities()
    {
        yield return new SensorEntity("my_value", "My Value", "sensors/my_value") { Unit = "%" };
        yield return new SwitchEntity("my_switch", "My Switch", "control/my_switch/set", "control/my_switch/state", SetAsync);
    }
}
```

3. Register it in `App.axaml.cs` (`AddFeature<MyFeature>(s);`) and add a section in `SettingsViewModel` so it gets a settings page.

Features get start/stop, restart-on-settings-change, serialized commands (`RunCommandAsync`), poll loops with error logging (`RunEvery`), change-only state publishing and Home Assistant discovery for free.

### Releasing

Push a tag such as `linux-v2.1.0`. The release workflow builds, tests, packages an AppImage (Velopack) and publishes it. Plain `v*` tags are for Windows releases from `main`.
