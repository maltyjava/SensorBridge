"""
sensor-bridge  —  sensors/audio.py  (Windows)
Audio device switching and volume control via Windows Core Audio (pycaw).

Audio devices are configured in config.py (SINKS).
To list available output devices run:
    python -c "from sensors import audio; audio.list_devices()"

Requires:
    pip install pycaw comtypes
"""

import logging
import time

import config

log = logging.getLogger(__name__)

_PYCAW_OK = False
try:
    import comtypes
    from pycaw.pycaw import AudioUtilities, IAudioEndpointVolume
    from pycaw.api.policyconfig import IPolicyConfig
    from comtypes import CLSCTX_ALL
    _PYCAW_OK = True
except Exception as _e:
    log.error("pycaw not available — audio disabled: %s", _e)

# CLSID of CPolicyConfigVistaClient — works on Windows Vista through 11
_CLSID_PolicyConfig = "{870AF99C-171D-4F9E-AF0D-E63DF40C2BC9}"

# ERole values — avoids version-specific enum imports
_EROLE_CONSOLE        = 0
_EROLE_MULTIMEDIA     = 1
_EROLE_COMMUNICATIONS = 2

SINKS      = config.SINKS
SINK_NAMES = list(SINKS.keys())


def _ensure_com():
    """Initialise COM on the calling thread."""
    if not _PYCAW_OK:
        return
    try:
        comtypes.CoInitialize()
    except OSError:
        pass  # S_FALSE = already initialised on this thread


# ── Device cache ───────────────────────────────────────────────────────────────
# GetAllDevices() enumerates every audio endpoint via COM — moderately expensive.
# Cache the result so the sensor-loop poll (every 2 s) only pays the cost once
# every _DEVICES_TTL seconds.  set_sink() invalidates the cache immediately so
# the next get_current_sink() reflects the change.

_devices_cache: list  = []
_devices_ts:    float = 0.0
_DEVICES_TTL:   float = 5.0


def _get_all_devices() -> list:
    global _devices_cache, _devices_ts
    now = time.monotonic()
    if now - _devices_ts < _DEVICES_TTL:
        return _devices_cache
    _ensure_com()
    try:
        _devices_cache = AudioUtilities.GetAllDevices()
        _devices_ts    = now
    except Exception as exc:
        log.debug("GetAllDevices failed: %s", exc)
    return _devices_cache


# ── Device helpers ─────────────────────────────────────────────────────────────

def list_devices():
    """Print all audio device friendly names (for config.py setup)."""
    _ensure_com()
    if not _PYCAW_OK:
        print("pycaw not available")
        return
    try:
        print("\n=== Audio Devices ===")
        for dev in AudioUtilities.GetAllDevices():
            name  = getattr(dev, "FriendlyName", None)
            state = getattr(dev, "state", None)
            if name:
                marker = " ✓" if "Active" in str(state) else ""
                print(f"  {name} → {state}{marker}")
    except Exception as exc:
        print(f"Error listing devices: {exc}")


def _find_device_by_fragment(fragment: str):
    """Return the best matching device whose FriendlyName contains fragment.

    Prefers Active devices; falls back to first match if none is Active.
    Always bypasses the cache so callers that run only on switch see fresh state.
    """
    fl    = fragment.lower()
    first = None
    _ensure_com()
    try:
        for dev in AudioUtilities.GetAllDevices():
            name = getattr(dev, "FriendlyName", None)
            if not name or fl not in name.lower():
                continue
            if first is None:
                first = dev
            if "Active" in str(getattr(dev, "state", "")):
                return dev
    except Exception as exc:
        log.debug("_find_device_by_fragment failed: %s", exc)
    return first


# ── Public API ─────────────────────────────────────────────────────────────────

def get_current_sink() -> str:
    """Return the friendly name of the current default audio output."""
    if not _PYCAW_OK:
        return "unknown"
    _ensure_com()
    try:
        default_id = AudioUtilities.GetSpeakers().id
        for dev in _get_all_devices():
            if getattr(dev, "id", None) == default_id:
                name = dev.FriendlyName or ""
                for friendly, fragment in SINKS.items():
                    if fragment.lower() in name.lower():
                        return friendly
                return name or "unknown"
    except Exception as exc:
        log.warning("get_current_sink failed: %s", exc)
    return "unknown"


def set_sink(friendly_name: str) -> bool:
    """Switch the default audio output (all roles) to the named device."""
    fragment = SINKS.get(friendly_name)
    if not fragment:
        log.warning("Unknown sink: %s", friendly_name)
        return False
    if not _PYCAW_OK:
        return False

    target = _find_device_by_fragment(fragment)
    if target is None:
        log.warning("Audio device not found: %s (fragment='%s')", friendly_name, fragment)
        return False

    device_id = getattr(target, "id", None)
    if not device_id:
        log.warning("Device '%s' has no id attribute", friendly_name)
        return False

    try:
        policy = comtypes.CoCreateInstance(
            comtypes.GUID(_CLSID_PolicyConfig),
            IPolicyConfig,
            comtypes.CLSCTX_ALL,
        )
        for role in (_EROLE_CONSOLE, _EROLE_MULTIMEDIA, _EROLE_COMMUNICATIONS):
            policy.SetDefaultEndpoint(device_id, role)

        log.info("Audio sink → %s (%s)", friendly_name, getattr(target, "FriendlyName", "?"))
        # Invalidate caches so the next poll reflects the change immediately.
        global _devices_ts, _vol_iface, _vol_iface_dev_id
        _devices_ts       = 0.0
        _vol_iface        = None
        _vol_iface_dev_id = ""
        return True
    except Exception as exc:
        log.warning("set_sink('%s') failed: %s", friendly_name, exc)
        return False


_vol_iface:        "IAudioEndpointVolume | None" = None
_vol_iface_dev_id: str = ""


def _volume_interface() -> "IAudioEndpointVolume":
    """Return IAudioEndpointVolume for the current default render device.

    The interface is cached by device ID and only recreated when the default
    device changes — avoids re-running Activate + QueryInterface on every
    get_volume() / get_muted() call (each is two COM round-trips).
    """
    global _vol_iface, _vol_iface_dev_id
    dev    = AudioUtilities.GetSpeakers()
    dev_id = getattr(dev, "id", "") or ""
    if _vol_iface is not None and dev_id == _vol_iface_dev_id:
        return _vol_iface
    iface        = dev._dev.Activate(IAudioEndpointVolume._iid_, CLSCTX_ALL, None)
    _vol_iface   = iface.QueryInterface(IAudioEndpointVolume)
    _vol_iface_dev_id = dev_id
    return _vol_iface


def get_volume() -> int:
    """Return current master volume 0–100."""
    if not _PYCAW_OK:
        return 0
    _ensure_com()
    try:
        return round(_volume_interface().GetMasterVolumeLevelScalar() * 100)
    except Exception as exc:
        log.debug("get_volume failed: %s", exc)
        return 0


def set_volume(pct: int):
    """Set master volume to 0–100%."""
    pct = max(0, min(100, int(pct)))
    if not _PYCAW_OK:
        return
    _ensure_com()
    try:
        _volume_interface().SetMasterVolumeLevelScalar(pct / 100.0, None)
        log.info("Volume → %d%%", pct)
    except Exception as exc:
        log.warning("set_volume failed: %s", exc)


def get_muted() -> bool:
    """Return True if the default output is muted."""
    if not _PYCAW_OK:
        return False
    _ensure_com()
    try:
        return bool(_volume_interface().GetMute())
    except Exception as exc:
        log.debug("get_muted failed: %s", exc)
        return False


def set_mute(muted: bool):
    """Mute or unmute the default audio output."""
    if not _PYCAW_OK:
        return
    _ensure_com()
    try:
        _volume_interface().SetMute(int(muted), None)
    except Exception as exc:
        log.warning("set_mute failed: %s", exc)
