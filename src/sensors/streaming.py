"""
sensor-bridge  —  sensors/streaming.py  (Windows)
Detect whether Sunshine (or a compatible fork like LuminalShine) is actively streaming.

Local detection signal:

  sunshine_wgc_capture process running
    Windows Graphics Capture is spawned by Sunshine only when a client is
    actively connected and receiving a stream. It is NOT present when Sunshine
    is running in the background as a service with no connected client, and it
    is killed immediately on client disconnect — even when LuminalShine keeps
    the session in a "paused" state with the virtual display and Steam Streaming
    Speakers still active.  Process name is the same across Sunshine and known
    forks (LuminalShine etc.).

  NOTE — Steam Streaming Speakers Active state is intentionally NOT used as a
  detection signal.  LuminalShine's config_revert_on_disconnect=false keeps the
  device in Active state across the entire paused session lifetime, making it an
  unreliable indicator that would permanently report "streaming" after disconnect.

MQTT override:
  "ON"  → treat as Active immediately; a watchdog auto-clears after
           WATCHDOG_TIMEOUT seconds if local detection finds nothing.
  "OFF" → treat as Not Streaming immediately.
  None  → pure local detection only.
"""

import logging
import time

import psutil

log = logging.getLogger(__name__)

_GRACE_PERIOD     = 30.0   # seconds after MQTT ON before watchdog kicks in
_WATCHDOG_TIMEOUT = 60.0   # seconds of failed local detection before auto-clear

_mqtt_state:      "bool | None" = None
_mqtt_on_time:    float         = 0.0
_local_fail_since: "float | None" = None

# psutil.process_iter() walks every process on the system — expensive at 2 s
# intervals.  Cache the result; 8 s is fine given streaming sessions last minutes.
_wgc_cache_val: bool  = False
_wgc_cache_ts:  float = 0.0
_WGC_CACHE_TTL: float = 8.0


def set_mqtt_state(on: bool) -> None:
    global _mqtt_state, _mqtt_on_time, _local_fail_since
    _mqtt_state = on
    if on:
        _mqtt_on_time      = time.monotonic()
        _local_fail_since  = None
    log.info("Game streaming MQTT override → %s", "ON" if on else "OFF")


# ── Local detection ────────────────────────────────────────────────────────────

def _wgc_capture_running() -> bool:
    """
    Return True if sunshine_wgc_capture is running.
    This process is spawned by Sunshine only during an active client session —
    it is absent when Sunshine is idle (no connected Moonlight client).

    Result is cached for _WGC_CACHE_TTL seconds because psutil.process_iter()
    walks every running process and is too expensive to call every 2 s.
    """
    global _wgc_cache_val, _wgc_cache_ts
    now = time.monotonic()
    if now - _wgc_cache_ts < _WGC_CACHE_TTL:
        return _wgc_cache_val
    try:
        _wgc_cache_val = any(
            "sunshine_wgc_capture" in (proc.info.get("name") or "").lower()
            for proc in psutil.process_iter(["name"])
        )
    except Exception:
        pass  # keep previous cached value on error
    _wgc_cache_ts = now
    return _wgc_cache_val


def _local_streaming() -> bool:
    """Return True if sunshine_wgc_capture is running."""
    return _wgc_capture_running()


# ── Public API ─────────────────────────────────────────────────────────────────

def is_streaming() -> bool:
    global _mqtt_state, _local_fail_since

    if _mqtt_state is True:
        # Within grace period — trust the MQTT command without checking locally.
        if time.monotonic() - _mqtt_on_time < _GRACE_PERIOD:
            return True
        # Grace period elapsed — require local confirmation.
        if _local_streaming():
            _local_fail_since = None
            return True
        # Local check failed — start / continue watchdog timer.
        if _local_fail_since is None:
            _local_fail_since = time.monotonic()
        elif time.monotonic() - _local_fail_since >= _WATCHDOG_TIMEOUT:
            log.info(
                "Game streaming auto-cleared: no local activity for %.0f s",
                time.monotonic() - _local_fail_since,
            )
            _mqtt_state       = False
            _local_fail_since = None
            return False
        return True  # still within watchdog window

    if _mqtt_state is False:
        return False

    # No MQTT override — pure local detection.
    return _local_streaming()


def get_state() -> str:
    return "Active" if is_streaming() else "Not Streaming"
