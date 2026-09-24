"""
sensor-bridge  —  sensors/idle.py  (Windows)
Idle detection via GetLastInputInfo (Win32 API).

Reports 'Active' if any input was detected since the last call,
otherwise 'Idle'.  Use a timer helper in Home Assistant (e.g.
"idle for > 10 min") to gate long-idle actions.

No extra packages required — uses ctypes against user32.dll.
"""

import ctypes
import logging
import threading
import time
from datetime import datetime, timezone

log = logging.getLogger(__name__)

_lock             = threading.Lock()
_last_active_time = time.time()   # wall-clock time of the last observed input
_last_poll_time   = time.time()
_prev_last_input  = 0             # previous GetLastInputInfo tick value
_started          = False


class _LASTINPUTINFO(ctypes.Structure):
    _fields_ = [("cbSize", ctypes.c_uint), ("dwTime", ctypes.c_ulong)]


def _get_last_input_tick() -> int:
    """Return the tick count (ms) of the last user input event."""
    lii = _LASTINPUTINFO()
    lii.cbSize = ctypes.sizeof(_LASTINPUTINFO)
    ctypes.windll.user32.GetLastInputInfo(ctypes.byref(lii))
    return lii.dwTime


def _monitor_input():
    """Background thread: poll GetLastInputInfo and update _last_active_time."""
    global _last_active_time, _prev_last_input

    while True:
        try:
            tick = _get_last_input_tick()
            with _lock:
                if tick != _prev_last_input:
                    _last_active_time = time.time()
                    _prev_last_input  = tick
        except Exception as e:
            log.debug("Idle monitor error: %s", e)
        time.sleep(1)


def start():
    """Start the background idle-monitoring thread."""
    global _started
    if _started:
        return
    _started = True
    t = threading.Thread(target=_monitor_input, daemon=True, name="idle-monitor")
    t.start()
    log.info("Idle monitor started (GetLastInputInfo)")


def get_idle_seconds() -> float:
    """Return seconds since the last user input."""
    with _lock:
        return time.time() - _last_active_time


def get_state() -> str:
    """
    Return 'Active' or 'Idle' based only on user input inactivity.
    """
    idle_secs = get_idle_seconds()
    # Report Active if any input in the last polling interval (2× sensor interval)
    return "Active" if idle_secs < 4 else "Idle"


def get_last_active_iso() -> str:
    """Return the last active time as an ISO-8601 UTC timestamp."""
    with _lock:
        t = _last_active_time
    return datetime.fromtimestamp(t, tz=timezone.utc).isoformat()
