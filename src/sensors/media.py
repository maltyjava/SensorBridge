"""
sensor-bridge  —  sensors/media.py  (Windows)
Detect active media playback via Windows Core Audio session API (pycaw).

A session that is not muted and has non-zero peak meter level counts as
active playback.  Falls back to checking for any non-system audio session.

Requires:
    pip install pycaw comtypes
"""

import logging
import time

log = logging.getLogger(__name__)

try:
    import comtypes
    from pycaw.pycaw import AudioUtilities, IAudioMeterInformation
    from comtypes import CLSCTX_ALL
    _PYCAW_OK = True
except ImportError:
    _PYCAW_OK = False
    log.error("pycaw not installed — media detection disabled (pip install pycaw comtypes)")


_media_cache_val: bool  = False
_media_cache_ts:  float = 0.0
_MEDIA_CACHE_TTL: float = 5.0  # seconds — GetAllSessions() creates COM objects for
                                # every audio session; too expensive to call every tick


def _ensure_com():
    if _PYCAW_OK:
        try:
            comtypes.CoInitialize()
        except Exception:
            pass


def is_playing() -> bool:
    """Return True if any audio session has an audible peak level."""
    global _media_cache_val, _media_cache_ts

    now = time.monotonic()
    if now - _media_cache_ts < _MEDIA_CACHE_TTL:
        return _media_cache_val

    result = False
    if _PYCAW_OK:
        _ensure_com()
        try:
            sessions = AudioUtilities.GetAllSessions()
            for session in sessions:
                if session.Process is None:
                    # System sounds session — skip
                    continue
                try:
                    meter = session._ctl.QueryInterface(IAudioMeterInformation)
                    peak  = meter.GetPeakValue()
                    if peak and peak > 0.001:
                        result = True
                        break
                except Exception:
                    continue
        except Exception as e:
            log.debug("media detection failed: %s", e)

    _media_cache_val = result
    _media_cache_ts  = now
    return result


def get_state() -> str:
    return "Playing" if is_playing() else "Not Playing"
