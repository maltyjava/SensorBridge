# SensorBridge — Setup Guide

Publishes Windows PC sensors to Home Assistant via MQTT with auto-discovery.

## Requirements

- Windows 10/11
- MQTT broker reachable on your LAN (e.g. Mosquitto on your Home Assistant host)
- .NET 10 runtime (already present if you use LibreHardwareMonitor 0.9.6+, otherwise `winget install Microsoft.DotNet.Runtime.10`)
- Optional: PowerShell module `DisplayConfig` for granular per-display switching — `Install-Module DisplayConfig -Scope AllUsers -Force` from an elevated PowerShell

## Installing (end user)

1. Build or download `dist/sensorbridge/`.
2. Copy that whole folder anywhere on the machine — e.g. `C:\Tools\SensorBridge\`.
3. Right-click `sensorbridge.exe` → **Run as administrator** the first time. On first launch it will create `config.py` next to the exe (from `config.example.py`) and open a dialog telling you to edit it.
4. Edit `config.py` — set your MQTT broker, credentials, displays, and audio devices.
5. Launch `sensorbridge.exe` again. A tray icon appears in the system tray.
6. Right-click the tray icon → **Start with Windows** to register a Task Scheduler entry that autostarts the exe elevated on login. First-run admin is needed so LibreHardwareMonitorLib's `WinRing0` kernel driver can install its service.

## Building sensorbridge.exe from source (developer)

1. Install Python 3.11+ (check *Add Python to PATH*).
2. Install dependencies:
   ```
   pip install -r requirements.txt pyinstaller
   ```
3. Build:
   ```
   python build.py
   ```
   Output: `dist/sensorbridge/sensorbridge.exe` plus its `_internal/` folder.

## Running from source (developer)

```
cd src
python tray.py            # with console for debugging
pythonw tray.py           # background, no console window
```

Requires `src/config.py` to exist (create it by copying `config.example.py`).

## Configuration (`config.py`)

| Setting | Description |
|---|---|
| `MQTT_HOST` / `MQTT_PORT` / `MQTT_USER` / `MQTT_PASSWORD` | MQTT broker connection |
| `DEVICE_ID` / `DEVICE_INFO` | HA device name and metadata |
| `DISPLAYS` | Display name → EDID hardware ID fragment |
| `DISPLAY_AUDIO_MAP` | Auto-switch audio when a display is selected |
| `SINKS` | Audio output name → Windows device name substring |
| `POWER_PROFILES` | Power mode name → Windows overlay GUID |
| `COOLER_ENABLED` | Enable/disable USB cooler control (Llano V12 Ultra) |
| `SQM_ENABLED` / `SQM_SSH_HOST` | Enable SQM control via SSH to router |

### Discover display IDs

```
cd src
python -c "from sensors import display; display.list_outputs()"
```

### Discover audio device names

```
cd src
python -c "from sensors import audio; audio.list_devices()"
```

## Usage

Tray icon menu (right-click, near the clock):

| Menu item | Action |
|---|---|
| Start / Stop / Restart | Control the bridge |
| Active Display | Switch monitor output |
| Audio Output | Switch Windows audio device |
| Power Mode | Set Windows 11 power mode (Eco / Balanced / Performance) |
| Laptop Cooler | Toggle cooler on/off; set fan preset |
| SQM | Toggle router SQM on/off via SSH |
| Start with Windows | Register/remove Task Scheduler autostart (elevated) |
| Quit | Exit the tray app and stop the bridge |

## Sensors published via MQTT discovery

- CPU package temperature, per-core max/avg
- CPU load %, RAM used GB / %
- CPU power draw
- NVMe temperature and free space
- GPU temperature, load, VRAM, power, clock
- iGPU load / power / temperature (Intel or AMD integrated)
- Active display output
- Current audio device / volume / mute
- Power mode
- Idle state
- Media playing (title, artist, app)
- Away mode
- Streaming active (Sunshine)
- USB cooler state (fan entity)
- PC power buttons (sleep / hibernate / restart / shutdown)

### Hardware sensor coverage

CPU temperature, CPU power, NVMe temperature, iGPU sensors and cooler preset fan curves come from `LibreHardwareMonitorLib.dll` (bundled in `LibreHardwareMonitor/`), loaded **in-process** via pythonnet. There is no separate LibreHardwareMonitor.exe to launch, no WMI provider to depend on, and no web server to poll.

The library needs Administrator privileges the first time so its `WinRing0` kernel driver can install its Windows service. After that the service persists and unprivileged reads succeed, but running elevated is still safer because the driver is restarted on demand.

## Project layout

```
SensorBridge\
    build.py             Build sensorbridge.exe (calls PyInstaller)
    sensorbridge.spec    PyInstaller build spec
    requirements.txt     Python dependencies
    icon.png / icon.ico  Tray + exe icon
    config.example.py    Template copied to config.py on first run
    SETUP.md             This file
    LibreHardwareMonitor\
        LibreHardwareMonitorLib.dll  and dependencies
    src\
        paths.py         Frozen-build path helpers
        tray.py          System tray app (entry point)
        sensor_bridge.py Bridge (MQTT, HA discovery, sensor polling)
        mqtt_client.py   MQTT wrapper
        power.py         Windows 11 power mode overlay API
        sensors\
            audio.py         Audio devices (pycaw)
            cooler.py        Llano V12 Ultra USB cooler HID control
            cpu.py           CPU / NVMe / RAM
            display.py       Display output switching (DisplayConfig API)
            gpu.py           GPU sensors (LHM + nvidia-smi fallback)
            idle.py          User idle detection
            lhm.py           LibreHardwareMonitorLib.dll in-process bridge
            media.py         Now-playing (Windows MediaSession)
            power_control.py Sleep / hibernate / restart / shutdown
            power_events.py  Windows suspend/resume notifications
            sqm.py           Router SQM control via SSH
            streaming.py     Sunshine / streaming detection
```
