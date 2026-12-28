# SensorBridge

PC sensors and controls for Home Assistant over MQTT, for Windows and Linux, in one app with a tray icon and a settings GUI.

- **Hardware sensors**: CPU, GPU, iGPU, RAM and NVMe (temperature, load, power, clocks, VRAM, free space). Any sensor it sees can be published from the Sensors page.
- **Displays**: switch the active monitor or toggle individual outputs, with an optional audio output per display.
- **Audio**: default playback device, volume and mute.
- **Laptop cooler** (Llano V12 Ultra): on/off, speed and temperature-driven presets with hysteresis. Remembers its state across restarts and sleep, and turns off when the PC shuts down or (if you choose) sleeps, including Modern Standby.
- **Built-in laptop fans** (Linux): Auto, Max, Manual speed and temperature-driven fan curves with hysteresis through the kernel's `hwmon` PWM interface (such as `hp-wmi` on HP OMEN laptops), automatically restoring BIOS Auto on sleep, shutdown, stop or sensor loss.
- **Power mode**, with GPU power on HP OMEN laptops, **PC power** (sleep, hibernate, restart, shutdown, cancel, lock), **keep awake**, **idle detection**, **media playing** (with title/artist/app), **game streaming** (Sunshine / Apollo / Butterpollo), **away mode** and **router SQM** (OpenWrt over SSH).
- Home Assistant discovery: entities appear automatically. Topics, entity IDs and payloads are the same on both systems and identical to SensorBridge 1.x, so a dual-boot PC can use one device ID, and existing dashboards and automations keep working.
- Automatic updates from GitHub Releases. Each release has both the Windows and the Linux packages.

| Feature | Windows | Linux |
| --- | --- | --- |
| Hardware sensors | LibreHardwareMonitor (built in) with the PawnIO driver | hwmon, RAPL, DRM and cpufreq (sysfs), NVML for NVIDIA |
| Displays | Windows display API, DisplayConfig PowerShell module as a fallback | `kscreen-doctor` (KDE Plasma), `wlr-randr` (wlroots) or `xrandr` (X11). GNOME on Wayland isn't supported |
| Audio, media level | Core Audio | `pactl`, and `pw-record` (PipeWire) or `parec` (PulseAudio) |
| Now playing | Windows media sessions | MPRIS |
| Idle detection | Last input time | Wayland `ext-idle-notify`, Mutter (GNOME) or `xprintidle` (X11) |
| Power mode | Windows 11 power mode; GPU power through [OmenMon](https://github.com/seakyy/OmenMon-Reborn); CPU PL1/PL2 through the PawnIO driver | power-profiles-daemon; GPU power through HP's firmware (acpi_call); CPU PL1/PL2 through powercap |
| PC power, sleep and resume | Windows power APIs | systemd-logind |
| Keep awake | Windows power request (`PowerSetRequest`) | `systemd-inhibit` |
| Game streaming | Sunshine / Apollo / Butterpollo `/serverinfo` HTTP endpoint (47989), UDP video port (47998) fallback, and/or process names | The same |
| Start at sign-in | Task Scheduler task (elevated, no UAC prompt) | systemd user service |
| Secrets | DPAPI | A key in `secret.key` beside `settings.json`, readable only by you |

## Install on Windows

1. Download `SensorBridge-Setup.exe` from the latest [release](../../releases) and run it. The wizard lets you:
   - choose the install folder (default `%LocalAppData%\SensorBridge`; any empty folder you can write to without admin rights),
   - turn on **Start with Windows**,
   - install the [PawnIO](https://pawnio.eu/) driver, which CPU temperature and power need (only offered if it isn't installed).

   It then installs SensorBridge per user and starts it. `SensorBridge-win-Setup.exe` is still published as a one-click installer with no options (`SensorBridge-win-Setup.exe --installto D:\Apps\SensorBridge` picks the folder from the command line).
   The installers aren't code-signed, so Windows SmartScreen may ask you to confirm ("More info" → "Run anyway").
   If PawnIO is missing, SensorBridge also offers to install it on startup and on the Dashboard, and restarts itself afterwards (the driver is only picked up when SensorBridge starts).
   On launch SensorBridge asks for administrator rights (needed for some hardware sensors). Once **Start with Windows** is on, it elevates through that task and stops asking.
2. Open SensorBridge from the tray icon → **Settings**: set up **MQTT & Home Assistant**, then **Displays** / **Audio** (*Detect monitors* / *Detect devices* adds yours).
3. While the repository is private, updates need a GitHub token: create a [fine-grained token](https://github.com/settings/personal-access-tokens/new) with read-only **Contents** access to this repository and paste it into **Settings → Updates**.

Settings, state and logs live in `%AppData%\SensorBridge`.

### Moving from SensorBridge 1.x

Quit the old version first (both use the same MQTT client ID and would keep disconnecting each other; SensorBridge 2 warns if it finds 1.x running). Then turn on **Start with Windows** in SensorBridge 2, which replaces the old startup task. The 1.x code is kept in git under the tag `legacy/python-v1`.

Behaviour changes from 1.x:
- Retained command messages are ignored by default (they made actions re-run on every reconnect). *Settings → MQTT → Clear retained commands* removes any left on the broker.
- GPU load/temperature come from the "GPU Core" sensor; 1.x took the highest matching sensor (e.g. memory-controller load).
- **Sleep PC** really sleeps. 1.x used `rundll32 SetSuspendState`, which hibernates when hibernation is enabled; *Settings → PC power → Sleep method* restores the old behaviour. On PCs with Modern Standby it turns the screen off, which is how standby starts there. Sleep and Hibernate are only offered (dashboard, tray and Home Assistant) if the PC can do them; after `powercfg /hibernate on` Hibernate comes back within a minute.
- The cooler only skips **OFF** when it is already off (a duplicate OFF puts the firmware in a half-on state); ON is always sent.
- New entities: *Cancel Shutdown*, *Lock PC*, and now-playing attributes on *Media Playing*.

## Install on Linux

Needs `busctl`, `lsblk` (systemd, util-linux), `gdbus` (glib2), `pactl`/`parec` (libpulse), `pw-record` (PipeWire), and optionally `notify-send`.

1. Download **Install-SensorBridge.desktop** from the latest [release](../../releases) and open it (if your file manager asks, choose to trust or run it). It downloads the newest AppImage, which copies itself to `~/.local/bin/SensorBridge.AppImage`, adds SensorBridge to your app menu, turns on **Start at sign-in** and opens. The same from a terminal:
   ```
   curl -fsSL https://raw.githubusercontent.com/maltyjava/SensorBridge/main/install/install.sh | sh
   ```
   Or download `SensorBridge.AppImage` itself, make it executable and run it: it installs itself the same way. Updates replace `~/.local/bin/SensorBridge.AppImage` in place.
2. If SensorBridge says it needs access to hardware, click **Grant access**. It asks for the administrator password once and installs `/etc/udev/rules.d/70-sensorbridge.rules`, which lets your user read CPU power, set the CPU power limit, control built-in HP laptop fans and use the cooler. On HP laptops it also installs `/usr/local/libexec/sensorbridge-gpu-power` (a helper that sets the three GPU power levels and triggers CPU PL1/PL2 actualization), a polkit rule `/etc/polkit-1/rules.d/49-sensorbridge.rules` that lets your user run it without a password, the `acpi_call` kernel module if it's missing, and `/etc/modules-load.d/sensorbridge.conf` to load it at boot. SensorBridge itself never runs as root. Delete those files to undo.

Settings, state and logs live in `~/.config/SensorBridge`. To reuse Windows settings, copy `%AppData%\SensorBridge\settings.json` there and enter the MQTT password and GitHub token again (secrets are encrypted per system).

Linux differences:
- **GPU power** (HP OMEN laptops) uses the same firmware call as OmenMon: Base Power, Extra Power (custom TGP) or Extra Power with Boost (adds Dynamic Boost; needs `nvidia-powerd` running).
- **CPU power limit** (Intel) sets PL1 and PL2 on both RAPL copies (MSR and MMIO). On Windows only the MSR copy can be set, so limits above the firmware's MMIO copy have no effect there.
- **Hibernate** needs a swap partition or file; zram alone isn't enough.
- **Audio devices** have different names, and sensors published from the Sensors page have different IDs, so pick those again.
- **iGPU load (Intel)** is the share of time the GPU was awake (not in RC6), which reads higher than Windows' 3D load.
- **Free space** only counts mounted file systems.

## CPU power limit (PL1/PL2)

On Intel CPUs, SensorBridge can hold the sustained (PL1) and boost (PL2) package power limits, and sets them again when the firmware changes them. Turned off, the earlier limits are put back; a restart also brings the firmware's own back.

PL1 is an average over the firmware's time window (often about a minute), so a lower PL1 alone takes a while to show. Set PL2 to the same value for a limit that applies at once. On Windows it needs SensorBridge to run as administrator (the default) and the PawnIO driver.

**With Omen Gaming Hub:** it keeps putting its own PL1 back, so while it runs SensorBridge leaves PL1 alone and holds the CPU with PL2 instead. There is then one limit to set (changing PL1 or PL2 in Home Assistant sets both). Set PL1 and PL2 in Omen Gaming Hub as high as you ever want them, and lower the CPU from SensorBridge; it can't go above Omen Gaming Hub's PL1.

**GPU power** on Windows is only shown while OmenMon is found (running, seen before, or set in Settings).

## Two PCs, one device

To use two PCs as the same device in Home Assistant, give them the same **Device ID** (and leave **Client ID** blank, or the same) in *Settings → MQTT*, keep the MQTT protocol version at 5.0, and use the same names for displays and audio outputs. The PC that connects last is the one Home Assistant sees and controls; the other stays offline until you use its keyboard or mouse. Entities that only one of the PCs has (say, a display the other doesn't use) are unavailable while the other is connected, and come back with the PC that has them. Update SensorBridge on both PCs and connect each one once for this to work.

## Using it

- **Tray icon**: quick controls for display, audio, power mode, cooler, SQM, away mode, keep awake and PC power. Double-click to open the window.
- **Dashboard**: live sensor values and all controls.
- **Features**: turn whole features on or off. Disabling one makes its entities unavailable in Home Assistant; *Settings → MQTT → Remove unavailable entities* deletes them.
- **Settings**: every option, generated from the settings model. Settings that only mean something on the other system are hidden. Use **Move up** and **Move down** to order a list: the display, audio and cooler preset drop-downs in Home Assistant follow that order. For displays it is also the priority: when one is switched on while Multiple is off, only the highest one stays on.
- **Sensors**: everything the hardware monitor reads; tick **Publish** to create a Home Assistant entity for it.
- **Logs** and **About** (version, updates, data folder).

Command-line options: `--minimized`, `--data-dir <folder>` (a separate settings/state/log folder, handy for testing), `--enable-autostart` (turn on start at sign-in; used by the installers), and on Windows `--no-elevate`.

## Development

Requirements: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Both versions build on either system; each one's tests and app run on its own system.

```
dotnet build SensorBridge.slnx
dotnet test SensorBridge.slnx -f net10.0                        # Linux
dotnet test SensorBridge.slnx -f net10.0-windows10.0.19041.0    # Windows
dotnet run --project src/SensorBridge.App -f net10.0 -- --data-dir /tmp/sb-dev
```

The projects target `net10.0` (Linux) and `net10.0-windows10.0.19041.0` (Windows). A class that works differently per system has a `Name.Windows.cs` and a `Name.Linux.cs` half with the same API; each build only compiles its own (`Directory.Build.targets`), and `#if WINDOWS` covers the few spots in shared code. Mark a setting or enum value `[OnlyOn(OnlyOn.Windows)]` (or `Linux`) to hide it on the other system; it is still stored, so one settings file works on both.

Tip: in the dev data folder, turn MQTT off (or change the base topic and discovery prefix) so a dev copy never fights the installed one.

### Layout

```
src/SensorBridge.Core        Everything that isn't UI
src/SensorBridge.App         Avalonia app: tray, window, view models, views, updates, autostart
tests/SensorBridge.Tests     Home Assistant compatibility, fan curves, cooler protocol, Windows and Linux parsing, settings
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

Bump nothing by hand; installed copies update themselves from GitHub Releases. Push a tag from `main`:

```
git tag v2.2.0
git push origin v2.2.0
```

The release workflow tests and packages (Velopack) the Windows version, creates the release, then adds the Linux AppImage to the same release. On Windows it also builds `SensorBridge-Setup.exe` with `installer/build-installer.ps1`: an Inno Setup wizard (`installer/SensorBridge.iss`) that bundles Velopack's `SensorBridge-win-Setup.exe` and the PawnIO setup, and runs `SensorBridge-win-Setup.exe --silent --installto <folder>`. Velopack still owns the installed app (uninstaller, shortcuts, updates). To update PawnIO, change its version and SHA-256 in `installer/build-installer.ps1` and `src/SensorBridge.Core/Platform/HardwareAccess.Windows.cs`.
