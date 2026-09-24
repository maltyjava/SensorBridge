"""
sensor-bridge  —  power.py  (Windows)
Windows 11 Power Mode switching via PowerSetActiveOverlayScheme (powrprof.dll).

This controls the Power Mode slider in Settings → System → Power & battery,
not the legacy power plan selector. The three modes map to overlay GUIDs set
in config.py (POWER_PROFILES).  The "Best performance" overlay GUID has
machine-specific trailing bytes; config.py stores only the prefix and this
module discovers the full GUID from the registry at first use.
"""

import ctypes
import logging
import time
import uuid as _uuid
import winreg

import config

log = logging.getLogger(__name__)

HA_OPTIONS = list(config.POWER_PROFILES.keys())

# ── ctypes GUID struct ────────────────────────────────────────────────────────

class _GUID(ctypes.Structure):
    _fields_ = [
        ("Data1", ctypes.c_ulong),
        ("Data2", ctypes.c_ushort),
        ("Data3", ctypes.c_ushort),
        ("Data4", ctypes.c_ubyte * 8),
    ]


def _str_to_guid(s: str) -> _GUID:
    u = _uuid.UUID(s)
    g = _GUID()
    g.Data1, g.Data2, g.Data3 = u.time_low, u.time_mid, u.time_hi_version
    g.Data4 = (ctypes.c_ubyte * 8)(*u.bytes[8:])
    return g


def _guid_to_str(g: _GUID) -> str:
    d4 = "".join(f"{b:02x}" for b in g.Data4)
    return f"{g.Data1:08x}-{g.Data2:04x}-{g.Data3:04x}-{d4[:4]}-{d4[4:]}"


# ── GUID resolution (handles machine-specific "Best performance" prefix) ───────

_SCHEME_REG_PATH = r"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"
_resolved_guids: dict[str, str] = {}


def _resolve_guid(value: str) -> str | None:
    """Return a full lowercase GUID.

    If *value* is already a complete UUID (5 hyphen-separated groups) return it
    as-is.  Otherwise treat it as a prefix and search the registry for a subkey
    whose name starts with that prefix (used for the machine-specific
    Best-Performance overlay whose trailing bytes vary per machine).
    """
    if value.count("-") == 4:
        return value.lower()
    prefix = value.lower()
    try:
        key = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, _SCHEME_REG_PATH)
        i = 0
        while True:
            try:
                subkey = winreg.EnumKey(key, i)
                i += 1
                if subkey.lower().startswith(prefix):
                    winreg.CloseKey(key)
                    return subkey.lower()
            except OSError:
                break
        winreg.CloseKey(key)
    except Exception as e:
        log.warning("Could not resolve GUID prefix '%s': %s", value, e)
    return None


def _get_guid(friendly_name: str) -> str | None:
    """Return the resolved overlay GUID for a friendly profile name."""
    if friendly_name in _resolved_guids:
        return _resolved_guids[friendly_name]
    raw = config.POWER_PROFILES.get(friendly_name)
    if not raw:
        return None
    guid = _resolve_guid(raw)
    if guid:
        _resolved_guids[friendly_name] = guid
    return guid


# ── powrprof.dll overlay API ──────────────────────────────────────────────────

_powrprof = ctypes.windll.powrprof


def _set_overlay(guid_str: str) -> bool:
    g = _str_to_guid(guid_str)
    rc = _powrprof.PowerSetActiveOverlayScheme(ctypes.byref(g))
    if rc != 0:
        log.error("PowerSetActiveOverlayScheme(%s) failed rc=%d", guid_str, rc)
    return rc == 0


def _get_overlay() -> str | None:
    g = _GUID()
    rc = _powrprof.PowerGetEffectiveOverlayScheme(ctypes.byref(g))
    return _guid_to_str(g) if rc == 0 else None


# ── Public API ────────────────────────────────────────────────────────────────

_override: str | None = None
_override_until: float = 0.0


def get_profile() -> str:
    """Return the current Power Mode as a friendly HA name."""
    global _override
    if _override and time.monotonic() < _override_until:
        return _override
    _override = None

    current = _get_overlay()
    if current is None:
        return "unknown"
    for name in config.POWER_PROFILES:
        guid = _get_guid(name)
        if guid and guid == current:
            return name
    return current  # fall back to raw GUID if not in POWER_PROFILES


def set_profile(friendly_name: str) -> bool:
    """Set the Windows 11 Power Mode overlay by friendly HA name."""
    global _override, _override_until
    guid = _get_guid(friendly_name)
    if not guid:
        log.warning("Unknown power profile: %s", friendly_name)
        return False
    if not _set_overlay(guid):
        return False
    log.info("Power mode → %s (%s)", friendly_name, guid)
    _override = friendly_name
    _override_until = time.monotonic() + 5.0
    return True
