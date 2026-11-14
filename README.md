# SensorBridge

Windows PC sensors and controls for Home Assistant over MQTT, in one app with a tray icon and a settings GUI.

- **Hardware sensors**: CPU, GPU, iGPU, RAM and NVMe (temperature, load, power, clocks, VRAM, free space). LibreHardwareMonitor is built in; nothing else to install or keep running. Any sensor it sees can be published from the Sensors page.
- **Displays**: switch the active monitor or toggle individual outputs (Windows display API, with the DisplayConfig PowerShell module as a fallback), with an optional audio output per display.
- **Audio**: default playback device, volume and mute.
- **Laptop cooler** (Llano V12 Ultra): on/off, speed and temperature-driven presets with hysteresis. Remembers its state across restarts and sleep.
- **Power mode** (Windows 11 overlay), **PC power** (sleep, hibernate, restart, shutdown, cancel, lock), **idle detection**, **media playing** (with title/artist/app), **game streaming** (Sunshine), **away mode** and **router SQM** (OpenWrt over SSH).
- Home Assistant discovery: entities appear automatically. Topics, entity IDs and payloads are identical to SensorBridge 1.x, so existing dashboards and automations keep working.
- Automatic updates from GitHub Releases.

## Install

1. Download `SensorBridge-Setup.exe` from the latest [release](../../releases) and run it. The wizard lets you:
   - choose the install folder (default `%LocalAppData%\SensorBridge`; any empty folder you can write to without admin rights),
   - turn on **Start with Windows**,
   - install the [PawnIO](https://pawnio.eu/) driver, which CPU temperature and power need (only offered if it isn't installed).

   It then installs SensorBridge per user and starts it. `SensorBridge-win-Setup.exe` is still published as a one-click installer with no options (`SensorBridge-win-Setup.exe --installto D:\Apps\SensorBridge` picks the folder from the command line).
   The installers aren't code-signed, so Windows SmartScreen may ask you to confirm ("More info" → "Run anyway").
   If PawnIO is missing, SensorBridge also offers to install it on startup and on the Dashboard, and restarts itself afterwards (the driver is only picked up when SensorBridge starts).
   On launch SensorBridge asks for administrator rights (needed for some hardware sensors). Once **Start with Windows** is on, it elevates through that task and stops asking.
2. Open SensorBridge from the tray icon → **Settings**:
   - **MQTT & Home Assistant**: broker, credentials, device ID and name.
   - **Displays** / **Audio**: use *Detect monitors* / *Detect devices* to add yours.
   - **General**: turn on **Start with Windows**. This registers a Task Scheduler entry that starts SensorBridge elevated at sign-in without a UAC prompt (needed for CPU temperature/power and NVMe sensors).
3. While the repository is private, updates need a GitHub token: create a [fine-grained token](https://github.com/settings/personal-access-tokens/new) with read-only **Contents** access to this repository and paste it into **Settings → Updates**.

Settings, state and logs live in `%AppData%\SensorBridge`. Secrets (MQTT password, GitHub token) are encrypted with Windows DPAPI.

### Moving from SensorBridge 1.x

Quit the old version first (both use the same MQTT client ID and would keep disconnecting each other; SensorBridge 2 warns if it finds 1.x running). Then turn on **Start with Windows** in SensorBridge 2, which replaces the old startup task. The 1.x code is kept in git under the tag `legacy/python-v1`.

Behaviour changes from 1.x:
- Retained command messages are ignored by default (they made actions re-run on every reconnect). *Settings → MQTT → Clear retained commands* removes any left on the broker.
- GPU load/temperature come from the "GPU Core" sensor; 1.x took the highest matching sensor (e.g. memory-controller load).
- **Sleep PC** really sleeps. 1.x used `rundll32 SetSuspendState`, which hibernates when hibernation is enabled; *Settings → PC power → Sleep method* restores the old behaviour.
- The cooler only skips **OFF** when it is already off (a duplicate OFF puts the firmware in a half-on state); ON is always sent.
- New entities: *Cancel Shutdown*, *Lock PC*, and now-playing attributes on *Media Playing*.

## Using it

- **Tray icon**: quick controls for display, audio, power mode, cooler, SQM, away mode and PC power. Double-click to open the window.
- **Dashboard**: live sensor values and all controls.
- **Features**: turn whole features on or off. Disabling one removes its entities from Home Assistant.
- **Settings**: every option, generated from the settings model. Changes apply immediately after **Save**. Use **Move up** and **Move down** to order a list: the display, audio and cooler preset drop-downs in Home Assistant follow that order. Each power mode can also set [OmenMon](https://github.com/seakyy/OmenMon-Reborn)'s GPU power.
- **Sensors**: everything LibreHardwareMonitor reads; tick **Publish** to create a Home Assistant entity for it.
- **Logs** and **About** (version, updates, data folder).

Command-line options: `--minimized`, `--no-elevate`, `--data-dir <folder>` (use a separate settings/state/log folder, handy for testing), `--enable-autostart` (turn on Start with Windows; used by the installer).

## Development

Requirements: Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet build SensorBridge.slnx
dotnet test SensorBridge.slnx
dotnet run --project src/SensorBridge.App -- --no-elevate --data-dir %TEMP%\sb-dev
```

Tip: in the dev data folder, turn MQTT off (or change the base topic and discovery prefix) so a dev copy never fights the installed one.

### Layout

```
src/SensorBridge.Core        Everything that isn't UI
  Settings/                  AppSettings (the whole settings model), SettingsStore, DPAPI secrets, RuntimeState
  Mqtt/                      MqttConnection: connect, reconnect, takeover detection
  HomeAssistant/             Entity types, discovery payloads, HomeAssistantBridge (publishing + command routing)
  Features/                  One class per feature + FeatureBase/FeatureHost
  Hardware/ Displays/ Audio/ Cooling/ Platform/   Windows integrations used by the features
src/SensorBridge.App         WPF app: tray, window, view models, views, updates, autostart
tests/SensorBridge.Tests     Home Assistant compatibility, fan curves, cooler protocol, sensor mapping, settings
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

3. Register it in `App.xaml.cs` (`AddFeature<MyFeature>(s);`) and add a section in `SettingsViewModel` so it gets a settings page.

Features get start/stop, restart-on-settings-change, serialized commands (`RunCommandAsync`), poll loops with error logging (`RunEvery`), change-only state publishing and Home Assistant discovery for free.

### Releasing

Bump nothing by hand; installed copies update themselves from GitHub Releases. Either:

- **GitHub Actions**: push a tag and the release workflow builds, tests, packages (Velopack) and publishes it.
  ```
  git tag v2.0.1
  git push origin v2.0.1
  ```
- **From this PC** (same output, no Actions minutes needed): `./scripts/release.ps1 -Version 2.0.1`
  Needs the .NET 10 SDK, the Velopack CLI (`dotnet tool install -g vpk`), Inno Setup 6 (`winget install JRSoftware.InnoSetup`) and the GitHub CLI (`gh auth login`).

Both build `SensorBridge-Setup.exe` with `installer/build-installer.ps1`: an Inno Setup wizard (`installer/SensorBridge.iss`) that bundles Velopack's `SensorBridge-win-Setup.exe` and the PawnIO setup, and runs `SensorBridge-win-Setup.exe --silent --installto <folder>`. Velopack still owns the installed app (uninstaller, shortcuts, updates). To update PawnIO, change its version and SHA-256 in `installer/build-installer.ps1` and `src/SensorBridge.App/Services/PawnIoInstaller.cs`.
