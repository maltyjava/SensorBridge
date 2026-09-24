"""
sensor-bridge  —  sensors/power_events.py  (Windows)

Central dispatcher for Windows power and session notifications.

Owns a hidden message-only window on a dedicated thread.  Other modules
register callbacks; this module fires them when Windows broadcasts:

    WM_POWERBROADCAST / PBT_APMSUSPEND          → on_suspend
    WM_POWERBROADCAST / PBT_APMRESUMEAUTOMATIC  → on_resume
    WM_POWERBROADCAST / PBT_APMRESUMESUSPEND    → on_resume   (interactive resume)

Callbacks run on the message-pump thread, so they must not block.  Each
callback is wrapped in try/except — a misbehaving listener cannot stall the
pump or take down other listeners.

Requires:  pywin32 (already in requirements.txt)
"""

import logging
import threading

log = logging.getLogger(__name__)

try:
    import win32api
    import win32con
    import win32gui
    import win32ts
    _PYWIN32_OK = True
except ImportError:
    _PYWIN32_OK = False
    log.error("pywin32 not installed — power event dispatch disabled")


# ── PBT constants (not all exposed in win32con) ────────────────────────────────
_PBT_APMSUSPEND          = 0x0004
_PBT_APMRESUMESUSPEND    = 0x0007
_PBT_APMRESUMEAUTOMATIC  = 0x0012

_WM_WTSSESSION_CHANGE    = 0x02B1
_WTS_SESSION_LOCK        = 0x7
_WTS_SESSION_UNLOCK      = 0x8

# ── Callback registry ──────────────────────────────────────────────────────────

_suspend_cbs: list = []
_resume_cbs:  list = []
_lock_cbs:    list = []
_unlock_cbs:  list = []

_started = False
_hwnd: int = 0


def _register_unique(callbacks: list, cb, event: str):
    if cb in callbacks:
        log.debug("Power event callback already registered for %s: %r", event, cb)
        return
    callbacks.append(cb)


def on_suspend(cb):
    """Register callback fired when Windows is about to sleep/hibernate."""
    _register_unique(_suspend_cbs, cb, "suspend")


def on_resume(cb):
    """Register callback fired when Windows has resumed from sleep/hibernate."""
    _register_unique(_resume_cbs, cb, "resume")


def on_session_lock(cb):
    """Register callback fired when the desktop is locked."""
    _register_unique(_lock_cbs, cb, "lock")


def on_session_unlock(cb):
    """Register callback fired when the desktop is unlocked."""
    _register_unique(_unlock_cbs, cb, "unlock")


def _dispatch(cbs: list, event: str):
    for cb in list(cbs):
        try:
            cb()
        except Exception:
            log.exception("Power event callback (%s) raised", event)


# ── Message pump ───────────────────────────────────────────────────────────────

def _wnd_proc(hwnd, msg, wparam, lparam):
    if msg == win32con.WM_POWERBROADCAST:
        if wparam == _PBT_APMSUSPEND:
            log.info("Power event: SUSPEND")
            _dispatch(_suspend_cbs, "suspend")
        elif wparam in (_PBT_APMRESUMEAUTOMATIC, _PBT_APMRESUMESUSPEND):
            log.info("Power event: RESUME (0x%04x)", wparam)
            _dispatch(_resume_cbs, "resume")
        return True
    if msg == _WM_WTSSESSION_CHANGE:
        if wparam == _WTS_SESSION_LOCK:
            _dispatch(_lock_cbs, "lock")
        elif wparam == _WTS_SESSION_UNLOCK:
            _dispatch(_unlock_cbs, "unlock")
        return 0
    if msg == win32con.WM_DESTROY:
        win32gui.PostQuitMessage(0)
        return 0
    return win32gui.DefWindowProc(hwnd, msg, wparam, lparam)


def _pump():
    global _hwnd
    wc = win32gui.WNDCLASS()
    wc.lpszClassName = "SensorBridgePowerEvents"
    wc.lpfnWndProc   = _wnd_proc
    cls = win32gui.RegisterClass(wc)

    _hwnd = win32gui.CreateWindow(
        cls, "SensorBridgePowerEvents",
        0, 0, 0, 0, 0,
        0, 0, 0, None,
    )

    try:
        win32ts.WTSRegisterSessionNotification(_hwnd, win32ts.NOTIFY_FOR_THIS_SESSION)
    except Exception:
        log.exception("WTSRegisterSessionNotification failed")

    log.info("Power event listener started (hwnd=0x%x)", _hwnd)
    try:
        win32gui.PumpMessages()
    finally:
        try:
            win32ts.WTSUnRegisterSessionNotification(_hwnd)
        except Exception:
            pass


def start():
    """Start the background message-pump thread.  Idempotent."""
    global _started
    if _started:
        return
    if not _PYWIN32_OK:
        log.warning("pywin32 unavailable — power events disabled")
        return
    _started = True
    threading.Thread(target=_pump, daemon=True, name="power-events").start()
