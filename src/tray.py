"""
sensor-bridge  —  tray.py  (Windows)
System tray icon and quick-control panel.

Run this instead of sensor_bridge.py directly:
    pythonw tray.py          # background (no console window)
    python tray.py           # with console for debugging

Right-click the tray icon to start/stop/restart the bridge, switch
displays, change audio output, adjust power mode, control the USB
cooler, and toggle SQM on the router.
"""

import ctypes
import atexit
import os
import shutil
import subprocess
import sys
import threading
import time

# ── Frozen-build bootstrap ────────────────────────────────────────────────────
# Under PyInstaller the user's editable config.py lives next to sensorbridge.exe
# rather than inside the bundle.  Add that directory to sys.path *before* any
# other import so `import config` finds the external file.  On first run, if
# no config.py exists yet, copy the shipped config.example.py so the user has
# something to edit instead of seeing an ImportError.
if getattr(sys, "frozen", False):
    _EXE_DIR = os.path.dirname(sys.executable)
    if _EXE_DIR not in sys.path:
        sys.path.insert(0, _EXE_DIR)
    _cfg = os.path.join(_EXE_DIR, "config.py")
    if not os.path.exists(_cfg):
        _example = os.path.join(sys._MEIPASS, "config.example.py")
        if os.path.exists(_example):
            shutil.copy(_example, _cfg)
            ctypes.windll.user32.MessageBoxW(
                0,
                f"SensorBridge first-run setup:\n\n"
                f"A default config.py was created at:\n{_cfg}\n\n"
                f"Edit it with your MQTT broker, displays and audio devices, "
                f"then launch SensorBridge again.",
                "SensorBridge", 0x40,
            )
            sys.exit(0)

# Declare per-monitor DPI awareness before any window is created so the tray
# icon and its right-click menu are rendered at native resolution (not scaled).
try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)  # PROCESS_PER_MONITOR_DPI_AWARE
except Exception:
    try:
        ctypes.windll.user32.SetProcessDPIAware()
    except Exception:
        pass

# Ensure only one tray process can run at a time.
_ERROR_ALREADY_EXISTS = 183
_TRAY_MUTEX_NAME = "Local\\sensor-bridge-tray-singleton"
_kernel32 = ctypes.windll.kernel32
_mutex_handle = _kernel32.CreateMutexW(None, False, _TRAY_MUTEX_NAME)
_already_running = (_kernel32.GetLastError() == _ERROR_ALREADY_EXISTS)


def _release_mutex() -> None:
    if _mutex_handle:
        _kernel32.CloseHandle(_mutex_handle)


atexit.register(_release_mutex)

# ── ensure the windows/ directory is on the path ─────────────────────────────
_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)

import config
import power
import sensor_bridge
from paths import bundle_dir
from sensors import audio, display, power_control

_cooler_available = sensor_bridge._cooler_available
_sqm_available    = sensor_bridge._sqm_available

if _cooler_available:
    from sensors import cooler

if _sqm_available:
    from sensors import sqm

import pystray
from PIL import Image, ImageDraw

# ── tray icon image ───────────────────────────────────────────────────────────

_ICON_PATH = os.path.join(bundle_dir(), "icon.png")
_icon_base: "Image.Image | None" = None

try:
    _icon_base = Image.open(_ICON_PATH).convert("RGBA")
except Exception:
    _icon_base = None


def _make_icon(_running: bool = True) -> Image.Image:
    """Return the tray icon from icon.png as-is (32×32)."""
    SIZE = 32
    if _icon_base is not None:
        return _icon_base.resize((SIZE, SIZE), Image.LANCZOS)

    # Fallback: simple white circle if icon.png is missing
    img = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    d   = ImageDraw.Draw(img)
    d.ellipse([2, 2, SIZE - 3, SIZE - 3], fill=(255, 255, 255, 255))
    return img


# ── Autostart via Task Scheduler (RunLevel=Highest = elevated at logon) ────────
# The HKCU Run key cannot elevate. Task Scheduler with RunLevel=Highest starts
# the process as administrator at logon without showing a UAC prompt each time.
# Registering/removing the task requires admin; if the process isn't already
# elevated we use ShellExecuteW(runas) to request elevation once.

import tempfile

_TASK_NAME = "SensorBridge"


def _pythonw() -> str:
    """Return pythonw.exe path (no console window) for the current interpreter."""
    exe = sys.executable
    pyw = exe.replace("python.exe", "pythonw.exe").replace("Python.exe", "pythonw.exe")
    return pyw if os.path.exists(pyw) else exe


def _is_admin() -> bool:
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def _run_ps_elevated(ps_command: str) -> None:
    """Run a PowerShell command with admin rights, elevating via UAC if needed."""
    ps_args = ["powershell", "-NoProfile", "-NonInteractive",
               "-ExecutionPolicy", "Bypass", "-Command", ps_command]
    if _is_admin():
        subprocess.run(ps_args, capture_output=True,
                       creationflags=subprocess.CREATE_NO_WINDOW)
        return

    # Write the command to a temp .ps1 so we avoid argument-escaping hell when
    # passing it through ShellExecuteW → powershell -File.
    fd, tmp = tempfile.mkstemp(suffix=".ps1", prefix="sb_task_")
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(ps_command)

    ctypes.windll.shell32.ShellExecuteW(
        None, "runas", "powershell.exe",
        f'-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{tmp}"',
        None, 1,  # SW_SHOWNORMAL
    )
    # Clean up the temp file after the elevated process has had time to read it.
    threading.Timer(10.0, lambda: os.unlink(tmp) if os.path.exists(tmp) else None).start()


def is_autostart_enabled() -> bool:
    r = subprocess.run(
        ["schtasks", "/Query", "/TN", _TASK_NAME],
        capture_output=True,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    return r.returncode == 0


def set_autostart(enable: bool) -> None:
    if enable:
        # In a frozen build we register sensorbridge.exe directly with no
        # argument.  In dev we launch pythonw against src/tray.py.
        if getattr(sys, "frozen", False):
            exe_action = f"$a = New-ScheduledTaskAction -Execute '{sys.executable}'; "
        else:
            pythonw   = _pythonw()
            tray_path = os.path.join(_HERE, "tray.py")
            exe_action = f"$a = New-ScheduledTaskAction -Execute '{pythonw}' -Argument '\"{tray_path}\"'; "
        ps = (
            exe_action +
            f"$t = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME; "
            f"$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 "
            f"     -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries; "
            f"$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME "
            f"     -RunLevel Highest -LogonType Interactive; "
            f"Register-ScheduledTask -TaskName '{_TASK_NAME}' "
            f"-Action $a -Trigger $t -Settings $s -Principal $p -Force | Out-Null"
        )
    else:
        ps = f"Unregister-ScheduledTask -TaskName '{_TASK_NAME}' -Confirm:$false"

    _run_ps_elevated(ps)


# ── cached SQM state (SSH call is slow — don't call on every menu open) ───────

_sqm_cache: "bool | None" = None  # None = unknown


def _sqm_is_on() -> bool:
    return _sqm_cache is True


# ── async helpers ─────────────────────────────────────────────────────────────

def _bg(fn, *args):
    """Run fn(*args) in a short-lived daemon thread so the UI doesn't block."""
    threading.Thread(target=fn, args=args, daemon=True).start()


# ── bridge lifecycle menu actions ─────────────────────────────────────────────

def _update_icon(icon: pystray.Icon):
    running       = sensor_bridge.is_running()
    icon.icon     = _make_icon(running)
    icon.title    = f"sensor-bridge \u2014 {'Running' if running else 'Stopped'}"
    try:
        icon.update_menu()
    except Exception:
        pass


def _watch_bridge_state(icon: pystray.Icon):
    last_running = None
    while True:
        running = sensor_bridge.is_running()
        if running != last_running:
            _update_icon(icon)
            last_running = running
        time.sleep(0.5)


def _cmd_start(icon: pystray.Icon):
    if not sensor_bridge.is_running():
        sensor_bridge.start()
        _update_icon(icon)


def _cmd_stop(icon: pystray.Icon):
    if sensor_bridge.is_running():
        sensor_bridge.stop()
        # Update icon once the bridge thread finishes.
        def _wait():
            for _ in range(30):
                time.sleep(0.5)
                if not sensor_bridge.is_running():
                    break
            _update_icon(icon)
        threading.Thread(target=_wait, daemon=True).start()


def _cmd_restart(icon: pystray.Icon):
    def _do():
        sensor_bridge.stop()
        for _ in range(30):
            time.sleep(0.5)
            if not sensor_bridge.is_running():
                break
        sensor_bridge.start()
        _update_icon(icon)
    threading.Thread(target=_do, daemon=True).start()


def _cmd_quit(icon: pystray.Icon):
    sensor_bridge.stop()

    def _wait_and_quit():
        for _ in range(30):
            if not sensor_bridge.is_running():
                break
            time.sleep(0.2)
        icon.stop()

    threading.Thread(target=_wait_and_quit, daemon=True).start()


# ── PC power control actions ──────────────────────────────────────────────────

def _cmd_sleep():
    """Put PC to sleep."""
    _bg(sensor_bridge.sleep_pc)


def _cmd_hibernate():
    """Hibernate the PC."""
    _bg(sensor_bridge.hibernate_pc)


def _cmd_restart_pc():
    """Restart the PC (30 second countdown)."""
    _bg(sensor_bridge.restart_pc)


def _cmd_shutdown_pc():
    """Shutdown the PC (30 second countdown)."""
    _bg(sensor_bridge.shutdown_pc)


# ── sensor control actions ────────────────────────────────────────────────────

def _set_display(name: str):
    def _do():
        if name == "Multiple":
            display.set_manual_mode(True)
        else:
            display.set_manual_mode(False)
            display.set_exclusive_output(name)
    _bg(_do)


def _set_audio(name: str):
    # Call synchronously so the menu re-renders with the correct checked state.
    # Pystray rebuilds the menu immediately after this callback returns, so if
    # set_sink ran in a background thread it would still be pending and the old
    # device would appear checked — causing the next click to undo the switch.
    audio.set_sink(name)


def _set_power(name: str):
    _bg(power.set_profile, name)


def _set_cooler_power(on: bool):
    if _cooler_available:
        _bg(cooler.handle_power, "ON" if on else "OFF")


def _set_cooler_preset(preset: str):
    if _cooler_available:
        _bg(cooler.handle_preset, preset)


def _set_sqm(enable: bool):
    global _sqm_cache
    _sqm_cache = enable  # optimistic update so menu reflects the change immediately
    if _sqm_available:
        _bg(sqm.set_enabled, enable)


# ── menu ──────────────────────────────────────────────────────────────────────

def _act(fn, *args):
    """Return a pystray-compatible (icon, item) action that calls fn(*args)."""
    def _call(icon, item):
        fn(*args)
    return _call


def _icon_act(fn):
    """Return a pystray-compatible (icon, item) action that passes icon to fn."""
    def _call(icon, item):
        fn(icon)
    return _call


def _build_menu() -> pystray.Menu:

    # ── Active Display submenu ────────────────────────────────────────────────
    disp_items = []
    for name in list(config.DISPLAYS.keys()) + ["Multiple"]:
        disp_items.append(pystray.MenuItem(
            name,
            _act(_set_display, name),
            checked=lambda item, n=name: display.get_active_display() == n,
            radio=True,
        ))

    # ── Audio Output submenu ──────────────────────────────────────────────────
    audio_items = []
    for name in audio.SINK_NAMES:
        audio_items.append(pystray.MenuItem(
            name,
            _act(_set_audio, name),
            checked=lambda item, n=name: audio.get_current_sink() == n,
            radio=True,
        ))

    # ── Power Mode submenu ────────────────────────────────────────────────────
    power_items = []
    for name in power.HA_OPTIONS:
        power_items.append(pystray.MenuItem(
            name,
            _act(_set_power, name),
            checked=lambda item, n=name: power.get_profile() == n,
            radio=True,
        ))

    # ── Laptop Cooler submenu ─────────────────────────────────────────────────
    cooler_items = []
    if _cooler_available:
        cooler_items = [
            pystray.MenuItem(
                "On",
                _act(_set_cooler_power, True),
                checked=lambda item: cooler.state.is_on,
                radio=True,
            ),
            pystray.MenuItem(
                "Off",
                _act(_set_cooler_power, False),
                checked=lambda item: not cooler.state.is_on,
                radio=True,
            ),
            pystray.Menu.SEPARATOR,
        ]
        for preset in config.COOLER_PRESET_MODES:
            cooler_items.append(pystray.MenuItem(
                preset,
                _act(_set_cooler_preset, preset),
                checked=lambda item, p=preset: cooler.state.preset == p,
                radio=True,
            ))

    # ── SQM submenu ───────────────────────────────────────────────────────────
    sqm_items = []
    if _sqm_available:
        sqm_items = [
            pystray.MenuItem(
                "On",
                _act(_set_sqm, True),
                checked=lambda item: _sqm_is_on(),
                radio=True,
            ),
            pystray.MenuItem(
                "Off",
                _act(_set_sqm, False),
                checked=lambda item: not _sqm_is_on(),
                radio=True,
            ),
        ]

    # ── Assemble root menu ────────────────────────────────────────────────────
    items: list = [
        # Dynamic status line (non-clickable header)
        pystray.MenuItem(
            lambda item: "Running" if sensor_bridge.is_running() else "Stopped",
            None,
            enabled=False,
        ),
        pystray.Menu.SEPARATOR,
        pystray.MenuItem(
            "Start",
            _icon_act(_cmd_start),
            enabled=lambda item: not sensor_bridge.is_running(),
        ),
        pystray.MenuItem(
            "Stop",
            _icon_act(_cmd_stop),
            enabled=lambda item: sensor_bridge.is_running(),
        ),
        pystray.MenuItem("Restart", _icon_act(_cmd_restart)),
        pystray.Menu.SEPARATOR,
        pystray.MenuItem("Active Display", pystray.Menu(*disp_items)),
        pystray.MenuItem("Audio Output",   pystray.Menu(*audio_items)),
        pystray.MenuItem("Power Mode",     pystray.Menu(*power_items)),
    ]

    if _cooler_available:
        items.append(pystray.MenuItem("Laptop Cooler", pystray.Menu(*cooler_items)))

    if _sqm_available:
        items.append(pystray.MenuItem("SQM", pystray.Menu(*sqm_items)))

    # ── PC Power Control ──────────────────────────────────────────────────────
    items += [
        pystray.Menu.SEPARATOR,
        pystray.MenuItem("Sleep", _act(_cmd_sleep)),
        pystray.MenuItem("Hibernate", _act(_cmd_hibernate)),
        pystray.MenuItem("Restart PC", _act(_cmd_restart_pc)),
        pystray.MenuItem("Shutdown", _act(_cmd_shutdown_pc)),
    ]

    items += [
        pystray.Menu.SEPARATOR,
        pystray.MenuItem(
            "Start with Windows",
            _act(lambda: set_autostart(not is_autostart_enabled())),
            checked=lambda item: is_autostart_enabled(),
        ),
        pystray.Menu.SEPARATOR,
        pystray.MenuItem("Quit", _icon_act(_cmd_quit)),
    ]

    return pystray.Menu(*items)


# ── entry point ───────────────────────────────────────────────────────────────

def main():
    if _already_running:
        return

    icon = pystray.Icon(
        name  = "sensor-bridge",
        icon  = _make_icon(False),
        title = "sensor-bridge \u2014 Starting\u2026",
        menu  = _build_menu(),
    )

    def _setup(ico: pystray.Icon):
        ico.visible = True
        sensor_bridge.start()
        _update_icon(ico)
        threading.Thread(target=_watch_bridge_state, args=(ico,), daemon=True).start()
        # Prime SQM cache in background so it's ready before first menu open.
        if _sqm_available:
            def _prime_sqm():
                global _sqm_cache
                try:
                    _sqm_cache = sqm.get_enabled()
                except Exception:
                    pass
            threading.Thread(target=_prime_sqm, daemon=True).start()

    icon.run(setup=_setup)


if __name__ == "__main__":
    main()
