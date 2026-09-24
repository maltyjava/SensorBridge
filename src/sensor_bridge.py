"""
sensor-bridge  —  sensor_bridge.py  (Windows)
Main entrypoint. Wires sensors, display, audio, and power
to MQTT with Home Assistant auto-discovery.

Run manually:   python sensor_bridge.py
As a service:   see SETUP.md for Task Scheduler / NSSM instructions
"""

import logging
import logging.handlers
import os
import signal
import sys
import threading
import time

import config
import power
from mqtt_client import MQTTClient
from sensors import audio, cpu, display, gpu, idle, media, streaming, power_control
from sensors import power_events
from sensors import lhm as _lhm

_cooler_available = False
if config.COOLER_ENABLED:
    try:
        from sensors import cooler
        _cooler_available = True
    except Exception as _e:
        logging.getLogger(__name__).warning("Cooler module unavailable: %s", _e)

_sqm_available = False
if getattr(config, "SQM_ENABLED", False):
    try:
        from sensors import sqm
        _sqm_available = True
    except Exception as _e:
        logging.getLogger(__name__).warning("SQM module unavailable: %s", _e)

# ── Logging ────────────────────────────────────────────────────────────────────

_project_root = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
_log_path = os.path.join(os.environ.get("TEMP", "."), "sensor-bridge.log")
_repo_log_path = os.path.join(_project_root, "sensor-bridge.log")

# Rotating file handler keeps the log bounded to ~6 MB total (2 MB × 3 backups).
# Previously the log grew unbounded — a long-running tray process eventually
# filled the temp directory.
_rotating = logging.handlers.RotatingFileHandler(
    _log_path, maxBytes=2_000_000, backupCount=3, encoding="utf-8",
)
_repo_rotating = logging.handlers.RotatingFileHandler(
    _repo_log_path, maxBytes=2_000_000, backupCount=3, encoding="utf-8",
)
logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s  %(levelname)-8s  %(name)s  %(message)s",
    datefmt="%H:%M:%S",
    handlers=[logging.StreamHandler(sys.stdout), _rotating, _repo_rotating],
)
log = logging.getLogger("sensor_bridge")

mqtt: "MQTTClient | None" = None
_stop:          threading.Event         = threading.Event()
_away_mode:     bool                    = False
_bridge_thread: "threading.Thread | None" = None
_power_transition_lock = threading.Lock()
_power_transition_active: bool = False
_power_transition_token: int = 0


def _nvme_sensor_labels() -> tuple[str, str]:
    snap = cpu.snapshot()
    labels: list[str] = []
    for idx in (1, 2):
        label = snap.get(f"nvme_{idx}_name")
        if isinstance(label, str) and label.strip():
            labels.append(label.strip())
        else:
            labels.append(f"NVMe {idx}")
    return labels[0], labels[1]


def _is_power_transition_active() -> bool:
    with _power_transition_lock:
        return _power_transition_active


def _publish_bridge_presence(online: bool):
    mqtt.publish("status", "online" if online else "offline", retain=True)
    mqtt.publish("sensors/bridge_status", "Running" if online else "Offline", retain=True)


def _clear_power_transition(reason: str):
    global _power_transition_active
    with _power_transition_lock:
        was_active = _power_transition_active
        _power_transition_active = False
    if not was_active:
        return
    log.info("Power transition cleared: %s", reason)
    if mqtt is not None:
        _safe("power-transition-clear", _resync_mqtt_state)


def _begin_power_transition(reason: str, recover_after: float | None = None):
    global _power_transition_active, _power_transition_token
    with _power_transition_lock:
        _power_transition_active = True
        _power_transition_token += 1
        token = _power_transition_token
    log.info("Power transition active: %s", reason)
    if mqtt is not None:
        _safe("power-transition-begin", lambda: _publish_bridge_presence(False))

    if recover_after is not None:
        def _watchdog(expected_token: int):
            time.sleep(recover_after)
            with _power_transition_lock:
                if (not _power_transition_active) or _power_transition_token != expected_token:
                    return
            log.warning("Power transition watchdog restoring availability after %.0fs: %s",
                        recover_after, reason)
            _clear_power_transition(f"watchdog:{reason}")

        threading.Thread(target=_watchdog, args=(token,), daemon=True,
                         name=f"power-transition-{reason}").start()


def _handle_system_suspend():
    _begin_power_transition("suspend")


def _handle_system_resume():
    _clear_power_transition("resume")


def sleep_pc() -> bool:
    _begin_power_transition("sleep", recover_after=30.0)
    ok = power_control.sleep_pc()
    if not ok:
        log.warning("Sleep command reported failure; waiting for resume event or watchdog to restore availability")
    return ok


def hibernate_pc() -> bool:
    _begin_power_transition("hibernate", recover_after=45.0)
    ok = power_control.hibernate_pc()
    if not ok:
        log.warning("Hibernate command reported failure; waiting for resume event or watchdog to restore availability")
    return ok


def restart_pc() -> bool:
    _begin_power_transition("restart")
    ok = power_control.restart_pc()
    if not ok:
        _clear_power_transition("restart-failed")
    return ok


def shutdown_pc() -> bool:
    _begin_power_transition("shutdown")
    ok = power_control.shutdown_pc()
    if not ok:
        _clear_power_transition("shutdown-failed")
    return ok


# ── HA entity registration ─────────────────────────────────────────────────────

def register_entities():
    nvme_1_label, nvme_2_label = _nvme_sensor_labels()

    mqtt.clear_discovery("sensor", "nvme_temp")
    mqtt.clear_discovery("sensor", "igpu_temp")

    # ── Bridge Status ─────────────────────────────────────────────────────────
    mqtt.register_sensor("bridge_status", "SensorBridge Status", "sensors/bridge_status",
                         icon="mdi:api", state_class=None)

    # ── CPU / System ─────────────────────────────────────────────────────────
    mqtt.register_sensor("cpu_temp",         "CPU Package Temp",  "sensors/cpu",
                         unit="°C", device_class="temperature",
                         value_template="{{ value_json.package_temp }}")
    mqtt.register_sensor("cpu_core_max_temp", "CPU Core Max Temp",  "sensors/cpu",
                         unit="°C", device_class="temperature",
                         value_template="{{ value_json.core_temp_max }}")
    mqtt.register_sensor("cpu_load",     "CPU Load",          "sensors/cpu",
                         unit="%", icon="mdi:cpu-64-bit",
                         value_template="{{ value_json.cpu_load }}")
    mqtt.register_sensor("ram_used_pct", "RAM Used",          "sensors/cpu",
                         unit="%", icon="mdi:memory",
                         value_template="{{ value_json.ram_used_pct }}")
    mqtt.register_sensor("ram_used_gb",  "RAM Used GB",       "sensors/cpu",
                         unit="GiB", icon="mdi:memory",
                         value_template="{{ value_json.ram_used_gb }}")
    mqtt.register_sensor("cpu_power",    "CPU Power",         "sensors/cpu",
                         unit="W", device_class="power",
                         value_template="{{ value_json.cpu_power }}")
    mqtt.register_sensor("nvme_1_temp",  f"{nvme_1_label} NVMe Temp", "sensors/cpu",
                         unit="°C", device_class="temperature",
                         value_template="{{ value_json.nvme_1_temp }}")
    mqtt.register_sensor("nvme_2_temp",  f"{nvme_2_label} NVMe Temp", "sensors/cpu",
                         unit="°C", device_class="temperature",
                         value_template="{{ value_json.nvme_2_temp }}")
    mqtt.register_sensor("nvme_1_free",  f"{nvme_1_label} Remaining Space", "sensors/cpu",
                         unit="GB", device_class="data_size",
                         value_template="{{ value_json.nvme_1_free_gb }}")
    mqtt.register_sensor("nvme_2_free",  f"{nvme_2_label} Remaining Space", "sensors/cpu",
                         unit="GB", device_class="data_size",
                         value_template="{{ value_json.nvme_2_free_gb }}")

    # ── GPU ───────────────────────────────────────────────────────────────────
    mqtt.register_sensor("gpu_temp",     "GPU Temp",          "sensors/gpu",
                         unit="°C", device_class="temperature",
                         value_template="{{ value_json.gpu_temp }}")
    mqtt.register_sensor("gpu_load",     "GPU Load",          "sensors/gpu",
                         unit="%", icon="mdi:expansion-card",
                         value_template="{{ value_json.gpu_load }}")
    mqtt.register_sensor("gpu_mem_used", "VRAM Used",         "sensors/gpu",
                         unit="MiB", icon="mdi:expansion-card",
                         value_template="{{ value_json.gpu_mem_used_mb }}")
    mqtt.register_sensor("gpu_mem_pct",  "VRAM Used %",       "sensors/gpu",
                         unit="%", icon="mdi:expansion-card",
                         value_template="{{ value_json.gpu_mem_used_pct }}")
    mqtt.register_sensor("gpu_power",    "GPU Power Draw",    "sensors/gpu",
                         unit="W", device_class="power",
                         value_template="{{ value_json.gpu_power_w }}")
    mqtt.register_sensor("gpu_clock",    "GPU Clock",         "sensors/gpu",
                         unit="MHz", icon="mdi:clock-fast",
                         value_template="{{ value_json.gpu_clock_mhz }}")

    # ── iGPU ──────────────────────────────────────────────────────────────────
    mqtt.register_sensor("igpu_power",   "iGPU Power Draw",   "sensors/gpu",
                         unit="W", device_class="power",
                         value_template="{{ value_json.igpu_power_w }}")
    mqtt.register_sensor("igpu_load",    "iGPU Load",         "sensors/gpu",
                         unit="%", icon="mdi:expansion-card",
                         value_template="{{ value_json.igpu_load }}")

    # ── Display ───────────────────────────────────────────────────────────────
    mqtt.register_sensor("display_device", "Display Device", "control/display_device/state",
                         icon="mdi:monitor", state_class=None)
    mqtt.register_select(
        "active_display", "Active Display",
        options=display.DISPLAY_NAMES,
        command_topic_suffix="control/active_display/set",
        state_topic_suffix="control/active_display/state",
        icon="mdi:monitor-star",
    )
    for disp_name in config.DISPLAYS:
        slug = disp_name.lower().replace(" ", "_")
        mqtt.register_switch(
            f"display_{slug}", f"Output - {disp_name}",
            command_topic_suffix=f"control/display_{slug}/set",
            state_topic_suffix=f"control/display_{slug}/state",
            icon="mdi:monitor",
        )

    # ── Audio ─────────────────────────────────────────────────────────────────
    mqtt.register_sensor("audio_device", "Audio Device", "control/audio_device/state",
                         icon="mdi:speaker", state_class=None)
    mqtt.register_select(
        "audio_sink", "Audio Output",
        options=audio.SINK_NAMES,
        command_topic_suffix="control/audio_sink/set",
        state_topic_suffix="control/audio_sink/state",
        icon="mdi:speaker",
    )
    mqtt.register_number(
        "volume", "Volume",
        command_topic_suffix="control/volume/set",
        state_topic_suffix="control/volume/state",
        min_val=0, max_val=100, step=1, unit="%",
        icon="mdi:volume-high",
    )
    mqtt.register_switch(
        "mute", "Mute",
        command_topic_suffix="control/mute/set",
        state_topic_suffix="control/mute/state",
        icon="mdi:volume-mute",
    )

    # ── Away Mode ─────────────────────────────────────────────────────────────
    mqtt.register_switch(
        "away_mode", "Away Mode",
        command_topic_suffix="control/away_mode/set",
        state_topic_suffix="control/away_mode/state",
        icon="mdi:shield-lock",
    )

    # ── Power Profile ─────────────────────────────────────────────────────────
    mqtt.register_select(
        "power_profile", "Power Profile",
        options=power.HA_OPTIONS,
        command_topic_suffix="control/power_profile/set",
        state_topic_suffix="control/power_profile/state",
        icon="mdi:lightning-bolt",
    )

    # ── Idle ──────────────────────────────────────────────────────────────────
    mqtt.register_sensor("idle_state",  "Idle Status",  "sensors/idle_state",
                         icon="mdi:desktop-classic", state_class=None)
    mqtt.register_sensor("last_active", "Last Active",  "sensors/last_active",
                         device_class="timestamp", state_class=None)

    mqtt.register_sensor("media_playing", "Media Playing", "sensors/media_playing",
                         icon="mdi:play-circle", state_class=None)

    # ── Game Streaming ────────────────────────────────────────────────────────
    mqtt.register_sensor("game_streaming", "Game Streaming", "sensors/game_streaming",
                         icon="mdi:gamepad-variant", state_class=None)

    # ── System power ──────────────────────────────────────────────────────────
    mqtt.register_sensor("system_power", "System Power", "sensors/system_power",
                         unit="W", device_class="power", icon="mdi:flash")

    # ── PC Power Control ──────────────────────────────────────────────────────
    mqtt.register_button(
        "pc_sleep", "Sleep PC",
        command_topic_suffix="control/pc_sleep/cmd",
        icon="mdi:sleep",
    )
    mqtt.register_button(
        "pc_hibernate", "Hibernate PC",
        command_topic_suffix="control/pc_hibernate/cmd",
        icon="mdi:power-sleep",
    )
    mqtt.register_button(
        "pc_restart", "Restart PC",
        command_topic_suffix="control/pc_restart/cmd",
        icon="mdi:restart",
    )
    mqtt.register_button(
        "pc_shutdown", "Shutdown PC",
        command_topic_suffix="control/pc_shutdown/cmd",
        icon="mdi:power-off",
    )

    # ── SQM ───────────────────────────────────────────────────────────────────
    if _sqm_available:
        mqtt.register_switch(
            "sqm", "SQM",
            command_topic_suffix="control/sqm/set",
            state_topic_suffix="control/sqm/state",
            icon="mdi:wan",
        )

    # ── USB Cooler ────────────────────────────────────────────────────────────
    if _cooler_available:
        mqtt.register_fan(
            "cooler", "Laptop Cooler",
            command_topic_suffix="control/cooler/set",
            state_topic_suffix="control/cooler/state",
            percentage_command_topic_suffix="control/cooler/speed/set",
            percentage_state_topic_suffix="control/cooler/speed/state",
            preset_mode_command_topic_suffix="control/cooler/preset/set",
            preset_mode_state_topic_suffix="control/cooler/preset/state",
            preset_modes=config.COOLER_PRESET_MODES,
            icon="mdi:fan",
        )

    log.info("HA discovery payloads sent")


# ── Command subscriptions ──────────────────────────────────────────────────────

def _is_away_locked(action: str) -> bool:
    if _away_mode:
        log.warning("Away mode active — ignoring %s command", action)
        return True
    return False


def handle_away_mode(value: str):
    global _away_mode
    enable = value.strip().upper() == "ON"

    if enable and not _away_mode:
        _away_mode = True
        log.info("Away mode ON — locking display=%s audio=%s mute=ON",
                 config.AWAY_DISPLAY, config.AWAY_SINK)
        display.set_manual_mode(False)
        if display.set_exclusive_output(config.AWAY_DISPLAY):
            mqtt.publish("control/active_display/state", config.AWAY_DISPLAY)
            mqtt.publish("control/display_device/state", config.AWAY_DISPLAY)
            _publish_display_switches()
        if audio.set_sink(config.AWAY_SINK):
            mqtt.publish("control/audio_sink/state",   config.AWAY_SINK)
            mqtt.publish("control/audio_device/state", config.AWAY_SINK)
        audio.set_mute(True)
        mqtt.publish("control/mute/state", "ON")
    elif not enable and _away_mode:
        _away_mode = False
        log.info("Away mode OFF — controls unlocked")

    mqtt.publish("control/away_mode/state", "ON" if _away_mode else "OFF")


def handle_active_display(value: str):
    if _is_away_locked("display"):
        return
    if value == "Multiple":
        display.set_manual_mode(True)
        mqtt.publish("control/active_display/state", "Multiple")
        mqtt.publish("control/display_device/state", "Multiple")
        _publish_display_switches()
        return

    display.set_manual_mode(False)
    if display.set_exclusive_output(value):
        mqtt.publish("control/active_display/state", value)
        mqtt.publish("control/display_device/state", value)
        _publish_display_switches()
        audio_sink = config.DISPLAY_AUDIO_MAP.get(value)
        if audio_sink:
            _auto_switch_audio(audio_sink)
        else:
            _refresh_audio_state()


def _auto_switch_audio(sink_name: str):
    def _switch():
        time.sleep(2)
        if not audio.set_sink(sink_name):
            log.warning("Auto-switch audio → %s failed", sink_name)
            _refresh_audio_state()
            return
        mqtt.publish("control/audio_sink/state",   sink_name)
        mqtt.publish("control/audio_device/state", sink_name)
        log.info("Auto-switched audio → %s", sink_name)
    threading.Thread(target=_switch, daemon=True, name="audio-auto").start()


def _publish_display_switches():
    for disp_name in config.DISPLAYS:
        slug  = disp_name.lower().replace(" ", "_")
        state = "ON" if display.is_display_on(disp_name) else "OFF"
        mqtt.publish(f"control/display_{slug}/state", state)


def handle_display_switch(disp_name: str, value: str):
    if _is_away_locked("display switch"):
        return
    fragment = config.DISPLAYS.get(disp_name)
    if not fragment:
        return
    enable = value.strip().upper() == "ON"
    slug   = disp_name.lower().replace(" ", "_")

    if display.set_output(fragment, enable):
        log.info("Display %s → %s", disp_name, "ON" if enable else "OFF")
        mqtt.publish(f"control/display_{slug}/state", "ON" if enable else "OFF")
        active = display.get_active_display()
        mqtt.publish("control/active_display/state", active)
        mqtt.publish("control/display_device/state", active)


def _refresh_audio_state():
    def _report():
        time.sleep(2)
        current = audio.get_current_sink()
        mqtt.publish("control/audio_sink/state",   current)
        mqtt.publish("control/audio_device/state", current)
    threading.Thread(target=_report, daemon=True, name="audio-report").start()


def handle_audio_sink(value: str):
    if _is_away_locked("audio sink"):
        return
    if audio.set_sink(value):
        mqtt.publish("control/audio_sink/state",   value)
        mqtt.publish("control/audio_device/state", value)


def handle_volume(value: str):
    if _is_away_locked("volume"):
        return
    try:
        pct = int(float(value))
        audio.set_volume(pct)
        mqtt.publish("control/volume/state", pct)
    except ValueError:
        log.warning("Invalid volume: %s", value)


def handle_mute(value: str):
    if _is_away_locked("mute"):
        return
    muted = value.strip().upper() == "ON"
    audio.set_mute(muted)
    mqtt.publish("control/mute/state", "ON" if muted else "OFF")


def handle_power_profile(value: str):
    if power.set_profile(value):
        mqtt.publish("control/power_profile/state", value)


def handle_game_streaming(value: str):
    v = value.strip().upper()
    if v == "ON":
        streaming.set_mqtt_state(True)
    elif v == "OFF":
        streaming.set_mqtt_state(False)
    else:
        log.warning("Unknown game_streaming command: %s", value)
        return
    mqtt.publish("sensors/game_streaming", streaming.get_state())


def handle_sqm(value: str):
    enable = value.strip().upper() == "ON"
    if sqm.set_enabled(enable):
        mqtt.publish("control/sqm/state", "ON" if enable else "OFF")


def _is_press(value: str) -> bool:
    """Guard against stale/retained messages triggering destructive PC actions.

    HA button entities publish exactly "PRESS" on the command topic, non-retained.
    Anything else — empty string (topic clear), a stale retained payload from an
    earlier misconfiguration, an unrelated tool publishing to the topic — must
    be ignored, or the PC will randomly hibernate every time the bridge
    reconnects and the broker replays the retained message.
    """
    if value.strip().upper() != "PRESS":
        log.warning("Ignoring PC power command with unexpected payload: %r", value)
        return False
    return True


def handle_pc_sleep(value: str):
    if _is_press(value):
        sleep_pc()


def handle_pc_hibernate(value: str):
    if _is_press(value):
        hibernate_pc()


def handle_pc_restart(value: str):
    if _is_press(value):
        restart_pc()


def handle_pc_shutdown(value: str):
    if _is_press(value):
        shutdown_pc()


def subscribe_commands():
    mqtt.subscribe("control/away_mode/set",      handle_away_mode)
    mqtt.subscribe("control/active_display/set", handle_active_display)
    mqtt.subscribe("control/game_streaming/set", handle_game_streaming)
    for disp_name in config.DISPLAYS:
        slug = disp_name.lower().replace(" ", "_")
        mqtt.subscribe(f"control/display_{slug}/set",
                       lambda v, dn=disp_name: handle_display_switch(dn, v))
    mqtt.subscribe("control/audio_sink/set",    handle_audio_sink)
    mqtt.subscribe("control/volume/set",        handle_volume)
    mqtt.subscribe("control/mute/set",          handle_mute)
    mqtt.subscribe("control/power_profile/set", handle_power_profile)
    if _sqm_available:
        mqtt.subscribe("control/sqm/set", handle_sqm)
    if _cooler_available:
        mqtt.subscribe("control/cooler/set",        cooler.handle_power)
        mqtt.subscribe("control/cooler/speed/set",  cooler.handle_speed)
        mqtt.subscribe("control/cooler/preset/set", cooler.handle_preset)
    mqtt.subscribe("control/pc_sleep/cmd",    handle_pc_sleep)
    mqtt.subscribe("control/pc_hibernate/cmd", handle_pc_hibernate)
    mqtt.subscribe("control/pc_restart/cmd",  handle_pc_restart)
    mqtt.subscribe("control/pc_shutdown/cmd", handle_pc_shutdown)
    log.info("Command subscriptions registered")


# ── Cooler state publishing ────────────────────────────────────────────────────

def _publish_cooler_state(retain: bool = False):
    s = cooler.get_state_dict() if _cooler_available else None
    if s is None:
        return
    mqtt.publish("control/cooler/state",        "ON" if s["is_on"] else "OFF", retain=retain)
    mqtt.publish("control/cooler/speed/state",  str(s.get("reported_speed", s["speed"])), retain=retain)
    mqtt.publish("control/cooler/preset/state", s["preset"], retain=retain)


def _resync_mqtt_state():
    if _is_power_transition_active():
        _publish_bridge_presence(False)
        return
    _publish_bridge_presence(True)
    mqtt.reset_discovery_cache()
    register_entities()
    mqtt.publish("control/away_mode/state", "ON" if _away_mode else "OFF", retain=True)
    if _cooler_available:
        _publish_cooler_state(retain=True)


def _log_hardware_sensor_status():
    cpu_data = cpu.snapshot()
    gpu_data = gpu.snapshot()

    has_cpu_temp = any(k in cpu_data for k in ("package_temp", "core_temp_max"))
    has_cpu_hw   = any(k in cpu_data for k in ("package_temp", "core_temp_max", "cpu_power", "nvme_temp"))
    has_igpu_hw  = any(k in gpu_data for k in ("igpu_temp", "igpu_power_w", "igpu_load"))

    if not has_cpu_hw or not has_igpu_hw:
        missing = []
        if not has_cpu_hw:
            missing.append("CPU temp/power and NVMe")
        if not has_igpu_hw:
            missing.append("iGPU")
        log.warning(
            "Hardware sensor data unavailable for %s. "
            "Ensure the process is running as Administrator so the WinRing0 "
            "driver used by LibreHardwareMonitorLib can be installed and started.",
            " and ".join(missing),
        )

    if _cooler_available and not has_cpu_temp:
        log.warning(
            "Cooler preset modes need a CPU temperature source. Manual cooler "
            "speed still works until hardware sensor data is available."
        )


# ── Sensor publish loop ────────────────────────────────────────────────────────

def _safe(section: str, fn, *args, **kwargs):
    """Run a publish step with isolated error handling.

    Previously the whole tick was wrapped in one try/except, so a transient
    failure in (say) display enumeration would suppress every later publish
    for the same tick.  Each section now fails independently.
    """
    try:
        fn(*args, **kwargs)
    except Exception:
        log.exception("Sensor section '%s' failed", section)


def _publish_cpu_gpu():
    cpu_data = cpu.snapshot()
    gpu_data = gpu.snapshot()
    mqtt.publish("sensors/cpu", cpu_data)
    mqtt.publish("sensors/gpu", gpu_data)
    cpu_w = cpu_data.get("cpu_power")
    gpu_w = gpu_data.get("gpu_power_w")
    if cpu_w is not None or gpu_w is not None:
        mqtt.publish("sensors/system_power", round((cpu_w or 0) + (gpu_w or 0), 1))


def _publish_audio():
    current_sink = audio.get_current_sink()
    mqtt.publish("control/audio_sink/state",    current_sink)
    mqtt.publish("control/audio_device/state",  current_sink)
    mqtt.publish("control/volume/state",        audio.get_volume())
    mqtt.publish("control/mute/state",          "ON" if audio.get_muted() else "OFF")


def _publish_displays():
    active = display.get_active_display()
    mqtt.publish("control/display_device/state", active)
    mqtt.publish("control/active_display/state", active)
    for disp_name in config.DISPLAYS:
        slug = disp_name.lower().replace(" ", "_")
        mqtt.publish(f"control/display_{slug}/state",
                     "ON" if display.is_display_on(disp_name) else "OFF")


def publish_state_loop():
    sqm_counter    = 0
    sqm_poll_every = max(1, 30 // config.SENSOR_INTERVAL)

    while not _stop.is_set():
        if _is_power_transition_active():
            _safe("mqtt-keepalive", lambda: _publish_bridge_presence(False))
            _stop.wait(config.SENSOR_INTERVAL)
            continue
        _safe("mqtt-keepalive",
              lambda: (mqtt.ensure_connected(),
                       _publish_bridge_presence(True)))
        _safe("cpu/gpu",  _publish_cpu_gpu)
        _safe("audio",    _publish_audio)
        _safe("displays", _publish_displays)
        _safe("idle",     lambda: (mqtt.publish("sensors/idle_state", idle.get_state()),
                                   mqtt.publish("sensors/last_active", idle.get_last_active_iso())))
        _safe("media",    lambda: mqtt.publish("sensors/media_playing", media.get_state()))
        _safe("power",    lambda: mqtt.publish("control/power_profile/state", power.get_profile()))
        _safe("stream",   lambda: mqtt.publish("sensors/game_streaming", streaming.get_state()))
        _safe("away",     lambda: mqtt.publish("control/away_mode/state",
                                               "ON" if _away_mode else "OFF"))

        if _sqm_available:
            sqm_counter += 1
            if sqm_counter >= sqm_poll_every:
                sqm_counter = 0
                def _pub_sqm():
                    state = sqm.get_enabled()
                    if state is not None:
                        mqtt.publish("control/sqm/state", "ON" if state else "OFF")
                _safe("sqm", _pub_sqm)

        if _cooler_available:
            _safe("cooler", _publish_cooler_state)

        _stop.wait(config.SENSOR_INTERVAL)



# ── Bridge lifecycle API ──────────────────────────────────────────────────────

def is_running() -> bool:
    """Return True if the sensor bridge is currently active."""
    return _bridge_thread is not None and _bridge_thread.is_alive()


def start() -> bool:
    """Start the sensor bridge in background threads.

    Returns True if started, False if already running.
    """
    global mqtt, _stop, _away_mode, _bridge_thread, _power_transition_active
    if is_running():
        return False
    # Wait for any previous bridge thread to fully exit before restarting.
    if _bridge_thread is not None:
        _bridge_thread.join(timeout=8)
    _stop      = threading.Event()
    _away_mode = False
    _power_transition_active = False
    mqtt       = MQTTClient()
    _bridge_thread = threading.Thread(
        target=_run_bridge, daemon=True, name="bridge-main"
    )
    _bridge_thread.start()
    return True


def stop():
    """Signal the bridge to stop gracefully."""
    _stop.set()


def _run_bridge():
    """Bridge main lifecycle — runs inside bridge-main thread."""
    log.info("Starting sensor-bridge (Windows)")
    log.info("Log file: %s", _log_path)
    log.info("Project log file: %s", _repo_log_path)

    mqtt.add_on_connect_callback(_resync_mqtt_state)
    mqtt.connect()

    for _ in range(30):
        if mqtt.connected:
            break
        time.sleep(0.5)
    else:
        log.error("MQTT did not connect within 15 s — check broker settings")
        return

    register_entities()
    subscribe_commands()
    idle.start()
    _log_hardware_sensor_status()

    mqtt.publish("control/away_mode/state", "OFF", retain=True)
    if _sqm_available:
        def _init_sqm_state():
            state = sqm.get_enabled()
            if state is not None:
                mqtt.publish("control/sqm/state", "ON" if state else "OFF", retain=True)
        threading.Thread(target=_init_sqm_state, daemon=True, name="sqm-init").start()

    # Warm up the DisplayConfig ID map.  Running this at startup ensures we have
    # the short_id → DisplayId mapping cached before the first display switch,
    # and while all displays are likely to be active (best discovery conditions).
    threading.Thread(target=display._get_dc_id_map, daemon=True,
                     name="dc-id-discovery").start()

    if _cooler_available:
        def _cooler_temp() -> "float | None":
            t = cpu.snapshot()
            return t.get("package_temp") if t.get("package_temp") is not None else t.get("core_temp_max")
        cooler.start(
            get_temp_fn=_cooler_temp,
            publish_fn=_publish_cooler_state,
        )

    # Wire Windows power notifications so sensors and the cooler can react
    # cleanly to suspend/resume.  Without this the cooler USB handle is left
    # stale across sleep and the in-process LHM driver context is not refreshed.
    power_events.on_resume(_lhm.on_resume)
    power_events.on_suspend(_handle_system_suspend)
    power_events.on_resume(_handle_system_resume)
    if _cooler_available:
        power_events.on_suspend(cooler.on_suspend)
        power_events.on_resume(cooler.on_resume)
    power_events.start()

    threading.Thread(
        target=publish_state_loop, daemon=True, name="sensor-loop"
    ).start()

    _resync_mqtt_state()
    log.info("sensor-bridge running")
    _stop.wait()

    mqtt.publish("sensors/bridge_status", "Offline", retain=True)
    log.info("Bridge stopping")
    mqtt.disconnect()


# ── Standalone entry point ────────────────────────────────────────────────────

def main():
    signal.signal(signal.SIGTERM, lambda s, f: stop())
    signal.signal(signal.SIGINT,  lambda s, f: stop())
    if start():
        _stop.wait()
    log.info("Stopped")


if __name__ == "__main__":
    main()
