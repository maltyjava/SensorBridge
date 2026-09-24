"""
sensor-bridge  —  sensors/cooler.py  (Windows)
Llano V12 Ultra USB cooler control via HID.

Provides on/off, speed %, and preset fan-curve modes driven by CPU temp.

On Windows the HID report ID is 0x03 (unlike Linux where it is 0x00).
The rest of the protocol is identical.

Requires:
    pip install hidapi
    Cooler USB IDs configured in config.py
"""

import logging
import threading
import time

import config

log = logging.getLogger(__name__)

try:
    import hid
except ImportError:
    hid = None
    log.error("hidapi not installed — cooler disabled (pip install hidapi)")

# ── HID constants ──────────────────────────────────────────────────────────────

_REPORT_ID = 0x03   # Windows HID driver includes the report ID in the payload
_VENDOR    = config.COOLER_VENDOR_ID
_PRODUCT   = config.COOLER_PRODUCT_ID


# ── State ──────────────────────────────────────────────────────────────────────

class _State:
    def __init__(self):
        self.is_on: bool = False
        self.speed: int  = 0
        self.last_manual_speed: int = 30
        self.last_nonzero_speed: int = 0
        self.preset: str = "Manual"
        self.curve_active: bool = False
        self.lock = threading.Lock()


state = _State()


# ── HID device handle ──────────────────────────────────────────────────────────

_STALE_HANDLE_SECONDS = 30.0   # reopen HID if no successful poll in this window


class _HIDDevice:
    """Persistent HID handle with auto-reconnect and stale-handle detection.

    Tracks the timestamp of the last successful round-trip; if more time than
    _STALE_HANDLE_SECONDS has passed (e.g. after USB re-enumerates on resume
    from sleep) the next call reopens the handle proactively, before the write
    silently fails into a dead endpoint.
    """

    def __init__(self):
        self._dev          = None
        self._lock         = threading.RLock()
        self._last_success = 0.0

    def _open(self) -> bool:
        if self._dev is not None:
            return True
        if hid is None:
            return False
        try:
            self._dev = hid.device()
            self._dev.open(_VENDOR, _PRODUCT)
            self._dev.set_nonblocking(True)
            self._last_success = time.monotonic()
            log.info("Cooler HID device opened")
            return True
        except OSError as e:
            log.error("Cooler HID open error: %s", e)
            self._dev = None
            return False

    def _reconnect(self) -> bool:
        self.close()
        time.sleep(0.5)
        return self._open()

    def close(self):
        with self._lock:
            if self._dev is not None:
                try:
                    self._dev.close()
                except Exception:
                    pass
                self._dev = None

    def force_reset(self):
        """Drop the handle so the next call reopens.  Called on resume."""
        with self._lock:
            self.close()
            self._last_success = 0.0

    def _maybe_refresh_stale(self):
        if (self._dev is not None
                and self._last_success
                and time.monotonic() - self._last_success > _STALE_HANDLE_SECONDS):
            log.info("Cooler HID handle stale (>%ds since last OK) — reopening",
                     int(_STALE_HANDLE_SECONDS))
            self._reconnect()

    def send_feature_report(self, data: bytes) -> bool:
        with self._lock:
            self._maybe_refresh_stale()
            for attempt in range(2):
                if not self._open():
                    return False
                try:
                    report = bytes([_REPORT_ID]) + data
                    n = self._dev.send_feature_report(report)
                    if n > 0:
                        self._last_success = time.monotonic()
                        return True
                    log.warning("Cooler HID send returned %d (attempt %d) — reconnecting", n, attempt + 1)
                    self._reconnect()
                except OSError as e:
                    log.error("Cooler HID send error (attempt %d): %s", attempt + 1, e)
                    self._reconnect()
            return False

    def get_feature_report(self, report_id: int, size: int):
        with self._lock:
            self._maybe_refresh_stale()
            for attempt in range(2):
                if not self._open():
                    return None
                try:
                    r = self._dev.get_feature_report(report_id, size)
                    if r:
                        self._last_success = time.monotonic()
                    return r
                except OSError as e:
                    log.error("Cooler HID read error (attempt %d): %s", attempt + 1, e)
                    self._reconnect()
            return None


_hid = _HIDDevice()


# ── HID commands ───────────────────────────────────────────────────────────────

def _checksum(data: bytes) -> int:
    return (0xFF - sum(data)) & 0xFF


def _build_speed(pct: int) -> bytes:
    pct     = max(0, min(100, pct))
    payload = bytes([0x01, pct, 0x00, 0x82, 0x00, 0x00, 0x00])
    return payload + bytes([_checksum(payload)])


_CMD_ON  = bytes([0x00, 0x03, 0x00, 0x82, 0x00, 0x00, 0x00, 0x7A])
_CMD_OFF = bytes([0x00, 0x03, 0x01, 0x82, 0x00, 0x00, 0x00, 0x79])


def _send(cmd: bytes) -> bool:
    return _hid.send_feature_report(cmd)


def set_fan_speed(speed: int) -> bool:
    """Turn on the fan and set speed %. If speed == 0, turn off.

    Sends ON only when the device is currently off; sends OFF only when the
    device is currently on.  The Llano V12 firmware misbehaves (lights off but
    fan still running — a "half-on" state) when an OFF command arrives while
    already off, and similarly produces unreliable speeds when a redundant ON
    precedes every speed write.  Guard against both by polling first.
    """
    if speed <= 0:
        dev = poll_device_state()
        if dev is not None and not dev["is_on"]:
            log.debug("Cooler: OFF requested but already off — no-op")
            return True
        return _send(_CMD_OFF)

    dev = poll_device_state()
    if dev is None or not dev["is_on"]:
        if not _send(_CMD_ON):
            log.warning("Cooler: failed to power on before setting speed=%d%%", speed)
            return False
        time.sleep(0.05)
    ok = _send(_build_speed(speed))
    if not ok:
        log.warning("Cooler: failed to set speed=%d%%", speed)
    return ok


def poll_device_state() -> dict | None:
    """Poll cooler for current on/off state and speed."""
    poll_cmd = bytes([0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7F])
    if not _hid.send_feature_report(poll_cmd):
        return None
    r = _hid.get_feature_report(_REPORT_ID, 9)
    if r and len(r) >= 5:
        return {"is_on": r[3] == 0, "speed": r[2]}
    return None


# ── Fan curve helpers ──────────────────────────────────────────────────────────

def _lookup_curve_speed(temp: float, curve: list) -> int:
    curve   = sorted(curve, key=lambda p: p[0])
    if temp <= curve[0][0]:
        return int(curve[0][1])
    if temp >= curve[-1][0]:
        return int(curve[-1][1])
    result = int(curve[0][1])
    for t, s in curve:
        if temp >= t:
            result = int(s)
        else:
            break
    return result


def _initial_preset_speed(preset: str) -> int | None:
    curve = config.COOLER_FAN_CURVES.get(preset)
    if not curve:
        return None

    if _get_temp_fn is not None:
        try:
            temp = _get_temp_fn()
        except Exception:
            log.exception("Cooler: failed to read CPU temperature for preset=%s", preset)
            temp = None
        if temp is not None:
            return _lookup_curve_speed(temp, curve)

    return max(1, int(curve[0][1]))


# ── Curve mode thread ──────────────────────────────────────────────────────────

_publish_cb  = None
_get_temp_fn = None


def _curve_loop(get_temp):
    log.info("Cooler curve mode started: %s", state.preset)
    last_speed      = -1
    temp_history: list[float] = []
    max_samples     = max(1, getattr(config, "COOLER_TEMP_SAMPLES", 5))
    _null_temp_warn = 0   # throttle "no temp" log to once every 10 cycles

    while state.curve_active:
        try:
            dev = poll_device_state()
            publish_needed = False
            if dev and not dev["is_on"]:
                with state.lock:
                    if state.is_on:
                        state.is_on = False
                        state.speed = 0
                        log.info("Cooler turned off physically")
                        publish_needed = True
                if publish_needed and _publish_cb:
                    _publish_cb()

            raw_temp = get_temp()
            if raw_temp is None:
                _null_temp_warn += 1
                if _null_temp_warn % 10 == 1:
                    log.warning("Cooler curve: CPU temperature unavailable — "
                                "curve paused until temp reading succeeds")
                time.sleep(config.COOLER_CURVE_INTERVAL)
                continue
            _null_temp_warn = 0

            temp_history.append(raw_temp)
            if len(temp_history) > max_samples:
                temp_history.pop(0)
            temp = sum(temp_history) / len(temp_history)

            curve = config.COOLER_FAN_CURVES.get(state.preset)
            if curve is None:
                break

            target_speed = _lookup_curve_speed(temp, curve)

            if target_speed != last_speed:
                should_change = False
                if last_speed == -1:
                    should_change = True
                else:
                    sorted_curve = sorted(curve, key=lambda p: p[0])
                    if target_speed > last_speed:
                        target_threshold = 0
                        for t, s in sorted_curve:
                            if s == target_speed:
                                target_threshold = t
                                break
                        if temp >= target_threshold + config.COOLER_TEMP_HYSTERESIS:
                            should_change = True
                    else:
                        current_threshold = 0
                        for t, s in sorted_curve:
                            if s == last_speed:
                                current_threshold = t
                                break
                        if temp < current_threshold - config.COOLER_TEMP_HYSTERESIS:
                            should_change = True

                if should_change:
                    with state.lock:
                        if not state.curve_active:
                            break
                        if not set_fan_speed(target_speed):
                            continue
                        state.speed = target_speed
                        state.is_on = target_speed > 0
                        if target_speed > 0:
                            state.last_nonzero_speed = target_speed
                    last_speed = target_speed
                    log.info("Cooler curve (%s): %.0f°C → %d%%", state.preset, temp, target_speed)
                    if _publish_cb:
                        _publish_cb()

        except Exception:
            log.exception("Cooler curve loop error")

        time.sleep(config.COOLER_CURVE_INTERVAL)

    log.info("Cooler curve mode stopped")


def _start_curve(get_temp):
    if get_temp is None:
        log.warning("Cooler: no temperature function set — curve mode skipped")
        return
    if state.curve_active:
        return
    state.curve_active = True
    threading.Thread(target=_curve_loop, args=(get_temp,), daemon=True,
                     name="cooler-curve").start()


def _stop_curve():
    state.curve_active = False
    time.sleep(0.5)


def get_state_dict() -> dict:
    with state.lock:
        reported_speed = state.speed
        if not state.is_on and state.last_nonzero_speed > 0:
            reported_speed = state.last_nonzero_speed
        return {
            "is_on": state.is_on,
            "speed": state.speed,
            "reported_speed": reported_speed,
            "preset": state.preset,
        }


# ── MQTT command handlers ──────────────────────────────────────────────────────

def handle_power(value: str):
    on = value.strip().upper() == "ON"
    publish_needed = False
    with state.lock:
        # Trust the device's reported state over the cached in-process state.
        # After a Home Assistant sleep automation the cached state can lie
        # ("we sent OFF, so it must be off") while the cooler is still running
        # or in a half-on state.  Polling first lets us no-op correctly and
        # avoids the firmware-toggle bug on duplicate OFFs.
        dev = poll_device_state()
        currently_on = dev["is_on"] if dev else state.is_on

        if on == currently_on:
            log.info("Cooler power: already %s — no-op", "ON" if on else "OFF")
            state.is_on = currently_on
            if dev:
                state.speed = dev["speed"]
                if state.speed > 0:
                    state.last_nonzero_speed = state.speed
            publish_needed = True
        elif on:
            if state.preset != "Manual":
                _stop_curve()
                state.is_on = True
                _start_curve(_get_temp_fn)
            else:
                speed = state.last_manual_speed if state.last_manual_speed > 0 else 30
                if not set_fan_speed(speed):
                    return
                state.is_on = True
                state.speed = speed
                state.last_nonzero_speed = speed
        else:
            _stop_curve()
            if not _send(_CMD_OFF):
                return
            state.is_on = False
            state.speed = 0

    if publish_needed and _publish_cb:
        _publish_cb()
        return
    if _publish_cb:
        _publish_cb()


def handle_speed(value: str):
    try:
        speed = int(float(value))
    except ValueError:
        log.warning("Invalid cooler speed: %s", value)
        return
    speed = max(0, min(100, speed))
    with state.lock:
        _stop_curve()
        state.preset = "Manual"
        if not set_fan_speed(speed):
            return
        state.speed = speed
        state.is_on = speed > 0
        if speed > 0:
            state.last_manual_speed = speed
            state.last_nonzero_speed = speed
    if _publish_cb:
        _publish_cb()


def handle_preset(value: str):
    if value not in config.COOLER_PRESET_MODES:
        log.warning("Unknown cooler preset: %s", value)
        return
    with state.lock:
        _stop_curve()
        state.preset = value
        if value == "Manual":
            pass   # speed stays as-is until handle_speed is called
        else:
            target_speed = _initial_preset_speed(value)
            if target_speed is None:
                log.warning("Unknown cooler preset curve: %s", value)
                state.preset = "Manual"
                return
            if not set_fan_speed(target_speed):
                return
            state.is_on = True
            state.speed = target_speed
            state.last_nonzero_speed = target_speed
            _start_curve(_get_temp_fn)
    if _publish_cb:
        _publish_cb()


# ── Initialisation ─────────────────────────────────────────────────────────────

def on_suspend():
    """Called by power_events before Windows sleeps.

    Pause the curve thread and drop the HID handle.  After resume the USB
    bus re-enumerates with new endpoint IDs; holding the old handle is what
    causes the "cooler doesn't respond after wake" symptom.
    """
    log.info("Cooler: suspending — stopping curve and closing HID handle")
    _stop_curve()
    _hid.force_reset()


def on_resume():
    """Called by power_events after Windows wakes.

    Wait briefly for USB to come back, then reopen + reconcile state with
    what the cooler is actually doing.  This fixes the case where HA's wake
    automation immediately sends a cooler ON command before the bus has
    finished enumerating.
    """
    def _do():
        time.sleep(3.0)   # USB enumeration window
        _hid.force_reset()
        dev = poll_device_state()
        with state.lock:
            if dev is None:
                log.warning("Cooler: resume reconcile failed — device did not respond")
                return
            state.is_on = dev["is_on"]
            state.speed = dev["speed"]
            if state.is_on and state.speed > 0:
                state.last_nonzero_speed = state.speed
            log.info("Cooler resumed: on=%s speed=%d%%", state.is_on, state.speed)
            if state.preset != "Manual" and state.is_on:
                _start_curve(_get_temp_fn)
        if _publish_cb:
            _publish_cb()
    threading.Thread(target=_do, daemon=True, name="cooler-resume").start()


def start(get_temp_fn, publish_fn):
    global _publish_cb, _get_temp_fn
    _publish_cb  = publish_fn
    _get_temp_fn = get_temp_fn

    dev = poll_device_state()
    if dev:
        state.is_on = dev["is_on"]
        state.speed = dev["speed"]
        if state.is_on and state.speed > 0:
            state.last_manual_speed = state.speed
            state.last_nonzero_speed = state.speed
        log.info("Cooler initial state: on=%s speed=%d%%", state.is_on, state.speed)
