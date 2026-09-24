"""
sensor-bridge  —  sensors/display.py  (Windows)
Display output control via the MartinGC94/DisplayConfig PowerShell module.

Monitors are identified by a fragment of their EDID-based hardware Device ID,
which is stable across reboots and reconnections — unlike \\.DISPLAYn numbers
which reorder whenever displays connect or disconnect.

To discover your monitor IDs run:
    python -c "from sensors import display; display.list_outputs()"

Then set DISPLAYS in config.py using a substring from the 'Device ID' column,
e.g.:  "Monitor": "GSM5BBF"   for a monitor whose ID contains GSM5BBF.

Requires the DisplayConfig PowerShell module (install once):
    Install-Module DisplayConfig

Supports:
  - Enabling / disabling individual monitors
  - Exclusive output switching (one display at a time)
  - Manual "Multiple" mode for independent control
"""

import ctypes
import json
import logging
import os
import subprocess
import tempfile
import threading
import time as _time

import config

log = logging.getLogger(__name__)

_override: str | None = None
_override_until: float = 0.0
_manual_mode: bool = False

_DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001

# ── Active-state cache (Win32 EnumDisplayDevices) ─────────────────────────────
# Keyed by the hardware ID fragment from config.DISPLAYS (e.g. "XXX3400").
# A display is active when DISPLAY_DEVICE_ATTACHED_TO_DESKTOP is set on both
# the adapter and the monitor device returned by EnumDisplayDevices.
# This is a pure Win32 check — no PowerShell, no external tools, no stale data
# from APIs that return all configured paths regardless of active state.

_cache_lock  = threading.Lock()
_cache_data: dict[str, bool] | None = None  # {fragment: is_active}
_cache_time: float = 0.0
_CACHE_TTL  = 5.0   # seconds — longer than SENSOR_INTERVAL avoids a refresh every tick


def _refresh_cache() -> dict[str, bool]:
    """
    Check which configured displays are active via Win32 EnumDisplayDevices.
    Returns {fragment: is_active} for every display in config.DISPLAYS.
    An entry is True only when both the adapter and its monitor device have
    DISPLAY_DEVICE_ATTACHED_TO_DESKTOP set — i.e. they are part of the live desktop.
    """
    result: dict[str, bool] = {frag: False for frag in config.DISPLAYS.values()}
    for frag in result:
        matches = _find_monitor_entries(frag)
        result[frag] = any(
            _is_attached(adapter) and _is_monitor_attached(mon)
            for adapter, mon in matches
        )
    return result


def _get_active_map(force: bool = False) -> dict[str, bool]:
    """Return cached {fragment: is_active} map, refreshing when stale."""
    global _cache_data, _cache_time
    now = _time.monotonic()
    with _cache_lock:
        if force or _cache_data is None or (now - _cache_time) >= _CACHE_TTL:
            _cache_data = _refresh_cache()
            _cache_time  = now
        return dict(_cache_data)


def _invalidate_cache():
    global _cache_data
    with _cache_lock:
        _cache_data = None


_SDC_TOPOLOGY_EXTEND = 0x00000004
_SDC_APPLY           = 0x00000080


def _extend_all() -> bool:
    """SetDisplayConfig(EXTEND) last-resort fallback (does not recover HDMI TVs)."""
    result = ctypes.windll.user32.SetDisplayConfig(
        ctypes.c_uint32(0), None,
        ctypes.c_uint32(0), None,
        ctypes.c_uint32(_SDC_TOPOLOGY_EXTEND | _SDC_APPLY),
    )
    _invalidate_cache()
    return result == 0


# ── MartinGC94/DisplayConfig PowerShell module ─────────────────────────────────
# Install once:  Install-Module DisplayConfig
# GitHub:        https://github.com/MartinGC94/DisplayConfig
#
# Enable-Display -DisplayId X   ≡  "Extend desktop to this display" in Settings.
# It uses the CCD API (QDC_ALL_PATHS) and can recover monitors that have
# completely vanished from the active list (e.g. HDMI TVs that drop their EDID
# when the output is turned off), because Windows keeps all display paths in the
# CCD database regardless of physical connection state.
#
# DisplayIds are assigned by port order (internal → DP → HDMI → other) and are
# stable — the only way they change is if a monitor is physically moved to a
# different port on the GPU.

_DC_ID_CACHE = os.path.join(
    os.environ.get("LOCALAPPDATA", tempfile.gettempdir()),
    "SensorBridge",
    "dc_display_ids.json",
)
_dc_id_map: dict[str, int] | None = None   # short_id → DisplayId
_dc_id_lock = threading.Lock()


def _powershell(ps_cmd: str, timeout: int = 20) -> subprocess.CompletedProcess:
    """Run a PowerShell command non-interactively and return the result."""
    return subprocess.run(
        ["powershell", "-NoProfile", "-NonInteractive",
         "-ExecutionPolicy", "Bypass", "-Command", ps_cmd],
        capture_output=True, text=True, timeout=timeout,
        creationflags=subprocess.CREATE_NO_WINDOW,
    )


def _discover_dc_ids() -> dict[str, int]:
    """
    Query Get-DisplayInfo (via the DisplayConfig PS module) to build a
    {short_monitor_id: DisplayId} mapping for all configured displays.
    Uses QDC_ALL_PATHS so inactive/disappeared displays are included.
    Caches the result to dc_display_ids.json.
    """
    global _dc_id_map
    ps = (
        "Import-Module DisplayConfig; "
        "Get-DisplayConfig | Get-DisplayInfo | "
        "Select-Object DisplayId, DevicePath | ConvertTo-Json -Compress"
    )
    try:
        result = _powershell(ps, timeout=25)
    except subprocess.TimeoutExpired:
        log.error("Get-DisplayInfo timed out")
        return {}
    if result.returncode != 0:
        log.error("Get-DisplayInfo failed (is 'DisplayConfig' module installed?): %s",
                  result.stderr.strip())
        return {}
    try:
        raw = result.stdout.strip()
        data = json.loads(raw)
        if isinstance(data, dict):
            data = [data]
        mapping: dict[str, int] = {}
        for item in data:
            dev_path = (item.get("DevicePath") or "").upper()
            dc_id = item.get("DisplayId")
            if not dev_path or dc_id is None:
                continue
            for short_id in config.DISPLAYS.values():
                if short_id.upper() in dev_path:
                    mapping[short_id] = int(dc_id)
        if not mapping:
            log.warning("DisplayConfig: no configured displays found in Get-DisplayInfo output")
            return {}
        _dc_id_map = mapping
        try:
            os.makedirs(os.path.dirname(_DC_ID_CACHE), exist_ok=True)
            with open(_DC_ID_CACHE, "w", encoding="utf-8") as fh:
                json.dump(mapping, fh)
            log.info("Cached DisplayConfig IDs → %s  (%s)", _DC_ID_CACHE, mapping)
        except OSError as exc:
            log.warning("Could not write DC ID cache: %s", exc)
        return mapping
    except Exception as exc:
        log.error("Failed to parse Get-DisplayInfo output: %s\n%s", exc, result.stdout[:500])
        return {}


def _get_dc_id_map() -> dict[str, int]:
    """Return cached short_id → DisplayId map, loading/discovering as needed."""
    global _dc_id_map
    with _dc_id_lock:
        if _dc_id_map is not None:
            return _dc_id_map
        if os.path.exists(_DC_ID_CACHE):
            try:
                with open(_DC_ID_CACHE, encoding="utf-8") as fh:
                    _dc_id_map = {k: int(v) for k, v in json.load(fh).items()}
                log.debug("Loaded DC ID cache: %s", _dc_id_map)
                return _dc_id_map
            except Exception as exc:
                log.warning("DC ID cache unreadable (%s) — rediscovering", exc)
        return _discover_dc_ids()


def refresh_dc_ids() -> dict[str, int]:
    """Force rediscovery of DisplayConfig IDs (e.g. after hardware changes)."""
    global _dc_id_map
    with _dc_id_lock:
        _dc_id_map = None
        if os.path.exists(_DC_ID_CACHE):
            try:
                os.remove(_DC_ID_CACHE)
            except OSError:
                pass
    return _discover_dc_ids()


def _dc_enable_exclusive(target_fragment: str) -> bool:
    """
    Enable one display and disable all others in a single atomic DisplayConfig
    operation via Enable-Display -DisplayIdToDisable.
    Returns False only if the DisplayConfig module is not available.
    """
    id_map = _get_dc_id_map()
    target_id = id_map.get(target_fragment)
    if target_id is None:
        log.warning("No DisplayId for %s — retrying after fresh discovery", target_fragment)
        id_map = _discover_dc_ids()
        target_id = id_map.get(target_fragment)
        if target_id is None:
            log.error("DisplayConfig: cannot find DisplayId for %s", target_fragment)
            return False

    def _build_ps(imap: dict[str, int]) -> str:
        tid = imap[target_fragment]
        others = [str(v) for k, v in imap.items() if k != target_fragment]
        base = f"Import-Module DisplayConfig; Enable-Display -DisplayId {tid}"
        return base + (f" -DisplayIdToDisable {','.join(others)}" if others else "")

    ps = _build_ps(id_map)
    log.debug("DisplayConfig: %s", ps)
    try:
        result = _powershell(ps, timeout=20)
    except subprocess.TimeoutExpired:
        log.error("Enable-Display timed out")
        return False

    if result.returncode != 0:
        # Failure may mean the cached IDs are stale (display moved to a different
        # GPU port after a hardware change).  Re-discover once and retry.
        log.warning("Enable-Display failed (%s) — refreshing IDs and retrying",
                    result.stderr.strip()[:120])
        id_map = refresh_dc_ids()
        target_id = id_map.get(target_fragment)
        if target_id is None:
            log.error("DisplayConfig: cannot find DisplayId for %s after refresh", target_fragment)
            return False
        ps = _build_ps(id_map)
        try:
            result = _powershell(ps, timeout=20)
        except subprocess.TimeoutExpired:
            log.error("Enable-Display retry timed out")
            return False
        if result.returncode != 0:
            log.error("Enable-Display failed even after ID refresh: %s",
                      result.stderr.strip())
            return False

    _invalidate_cache()
    return True


def _dc_enable(target_fragment: str) -> bool:
    """
    Add one display to the desktop (without touching others).
    Used by set_output(True) to re-enable a single monitor.
    """
    id_map = _get_dc_id_map()
    target_id = id_map.get(target_fragment)
    if target_id is None:
        id_map = _discover_dc_ids()
        target_id = id_map.get(target_fragment)
        if target_id is None:
            log.error("DisplayConfig: cannot find DisplayId for %s", target_fragment)
            return False
    ps = f"Import-Module DisplayConfig; Enable-Display -DisplayId {target_id}"
    log.debug("DisplayConfig: %s", ps)
    try:
        result = _powershell(ps, timeout=20)
    except subprocess.TimeoutExpired:
        log.error("Enable-Display timed out")
        return False
    if result.returncode != 0:
        # Retry once with a fresh ID map.
        id_map = refresh_dc_ids()
        target_id = id_map.get(target_fragment)
        if target_id is None:
            return False
        ps = f"Import-Module DisplayConfig; Enable-Display -DisplayId {target_id}"
        try:
            result = _powershell(ps, timeout=20)
        except subprocess.TimeoutExpired:
            return False
        if result.returncode != 0:
            log.error("Enable-Display failed: %s", result.stderr.strip())
            return False
    _invalidate_cache()
    return True

DISPLAY_NAMES = list(config.DISPLAYS.keys()) + ["Multiple"]


# ── Win32 structs ──────────────────────────────────────────────────────────────

class DISPLAY_DEVICE(ctypes.Structure):
    _fields_ = [
        ("cb",           ctypes.c_ulong),
        ("DeviceName",   ctypes.c_wchar * 32),
        ("DeviceString", ctypes.c_wchar * 128),
        ("StateFlags",   ctypes.c_ulong),
        ("DeviceID",     ctypes.c_wchar * 128),
        ("DeviceKey",    ctypes.c_wchar * 128),
    ]


class DEVMODE(ctypes.Structure):
    _fields_ = [
        ("dmDeviceName",         ctypes.c_wchar * 32),
        ("dmSpecVersion",        ctypes.c_ushort),
        ("dmDriverVersion",      ctypes.c_ushort),
        ("dmSize",               ctypes.c_ushort),
        ("dmDriverExtra",        ctypes.c_ushort),
        ("dmFields",             ctypes.c_ulong),
        ("dmPositionX",          ctypes.c_long),
        ("dmPositionY",          ctypes.c_long),
        ("dmDisplayOrientation", ctypes.c_ulong),
        ("dmDisplayFixedOutput", ctypes.c_ulong),
        ("dmColor",              ctypes.c_short),
        ("dmDuplex",             ctypes.c_short),
        ("dmYResolution",        ctypes.c_short),
        ("dmTTOption",           ctypes.c_short),
        ("dmCollate",            ctypes.c_short),
        ("dmFormName",           ctypes.c_wchar * 32),
        ("dmLogPixels",          ctypes.c_ushort),
        ("dmBitsPerPel",         ctypes.c_ulong),
        ("dmPelsWidth",          ctypes.c_ulong),
        ("dmPelsHeight",         ctypes.c_ulong),
        ("dmDisplayFlags",       ctypes.c_ulong),
        ("dmDisplayFrequency",   ctypes.c_ulong),
        ("dmICMMethod",          ctypes.c_ulong),
        ("dmICMIntent",          ctypes.c_ulong),
        ("dmMediaType",          ctypes.c_ulong),
        ("dmDitherType",         ctypes.c_ulong),
        ("dmReserved1",          ctypes.c_ulong),
        ("dmReserved2",          ctypes.c_ulong),
        ("dmPanningWidth",       ctypes.c_ulong),
        ("dmPanningHeight",      ctypes.c_ulong),
    ]


# ── Enumeration ────────────────────────────────────────────────────────────────

def _enum_adapters() -> list[DISPLAY_DEVICE]:
    """Return all display adapters (top-level EnumDisplayDevices)."""
    adapters = []
    i = 0
    while True:
        dev = DISPLAY_DEVICE()
        dev.cb = ctypes.sizeof(DISPLAY_DEVICE)
        if not ctypes.windll.user32.EnumDisplayDevicesW(None, i, ctypes.byref(dev), 0):
            break
        adapters.append(dev)
        i += 1
    return adapters


def _enum_monitors(adapter_device_name: str) -> list[DISPLAY_DEVICE]:
    """
    Return monitors attached to adapter_device_name (second-level enumeration).
    DeviceID contains the EDID hardware ID, e.g. MONITOR\\GSM5BBF\\{...}\\0001.
    """
    monitors = []
    i = 0
    while True:
        mon = DISPLAY_DEVICE()
        mon.cb = ctypes.sizeof(DISPLAY_DEVICE)
        if not ctypes.windll.user32.EnumDisplayDevicesW(adapter_device_name, i,
                                                         ctypes.byref(mon), 0):
            break
        monitors.append(mon)
        i += 1
    return monitors


def _get_devmode(adapter_device_name: str) -> DEVMODE | None:
    """Return ENUM_REGISTRY_SETTINGS DEVMODE for the named adapter, or None."""
    dm = DEVMODE()
    dm.dmSize = ctypes.sizeof(DEVMODE)
    if ctypes.windll.user32.EnumDisplaySettingsW(adapter_device_name, -1, ctypes.byref(dm)):
        return dm
    return None


def _is_attached(adapter: DISPLAY_DEVICE) -> bool:
    return bool(adapter.StateFlags & _DISPLAY_DEVICE_ATTACHED_TO_DESKTOP)


def _is_monitor_attached(monitor: DISPLAY_DEVICE) -> bool:
    return bool(monitor.StateFlags & _DISPLAY_DEVICE_ATTACHED_TO_DESKTOP)


# ── Monitor ↔ adapter resolution ──────────────────────────────────────────────

def _find_monitor_entries(fragment: str) -> list[tuple[DISPLAY_DEVICE, DISPLAY_DEVICE]]:
    """
    Return all (adapter, monitor) pairs whose monitor has a DeviceID or
    DeviceString containing fragment (case-insensitive).

    Use the EDID hardware ID short code, e.g. "GSM5BBF", as the fragment.
    """
    matches: list[tuple[DISPLAY_DEVICE, DISPLAY_DEVICE]] = []
    fl = fragment.lower()
    for adapter in _enum_adapters():
        for mon in _enum_monitors(adapter.DeviceName):
            if fl in mon.DeviceID.lower() or fl in mon.DeviceString.lower():
                matches.append((adapter, mon))
    return matches


# ── Public API ─────────────────────────────────────────────────────────────────

def list_outputs():
    """
    Print all adapters and their attached monitors with stable Device IDs.
    Run this to find the fragment to put in config.py DISPLAYS.
    """
    print()
    for adapter in _enum_adapters():
        monitors = _enum_monitors(adapter.DeviceName)
        if not monitors:
            continue
        for mon in monitors:
            parts    = mon.DeviceID.split("\\")
            short_id = parts[1] if len(parts) > 1 else mon.DeviceID
            if not short_id:
                continue
            is_on = _is_attached(adapter) and _is_monitor_attached(mon)
            state = "ON " if is_on else "off"
            print(f"  [{state}]  {adapter.DeviceName}  —  {adapter.DeviceString}")
            print(f"           Monitor  : {mon.DeviceString}")
            print(f"           DeviceID : {mon.DeviceID}")
            print(f"           → use {short_id!r} in config.py DISPLAYS")
            print()


def is_output_enabled(monitor_fragment: str) -> bool:
    """Return True if the monitor identified by Short Monitor ID fragment is active."""
    active_map = _get_active_map()
    if monitor_fragment in active_map:
        return active_map[monitor_fragment]
    fl = monitor_fragment.lower()
    for frag, is_active in active_map.items():
        if fl in frag.lower():
            return is_active
    # Fragment not in config.DISPLAYS — check Win32 directly.
    matches = _find_monitor_entries(monitor_fragment)
    return any(
        _is_attached(adapter) and _is_monitor_attached(mon)
        for adapter, mon in matches
    )


def get_active_outputs() -> list[str]:
    """Return list of configured friendly names whose monitors are currently active."""
    return [name for name, frag in config.DISPLAYS.items() if is_output_enabled(frag)]


def _dc_disable(target_fragment: str) -> bool:
    """
    Remove one display from the desktop using the CCD API (DisplayConfig module).

    Uses the same CCD API as Enable-Display so the operation is consistent
    with the rest of the display management stack.

    Finds the other currently-active configured displays and calls:
        Enable-Display -DisplayId <others> -DisplayIdToDisable <target>
    so that those displays stay on while the target is removed.
    """
    id_map = _get_dc_id_map()
    target_id = id_map.get(target_fragment)
    if target_id is None:
        id_map = _discover_dc_ids()
        target_id = id_map.get(target_fragment)
        if target_id is None:
            log.error("DisplayConfig: cannot find DisplayId for %s to disable", target_fragment)
            return False

    # IDs of other configured displays that are currently active — these must be
    # kept on so Enable-Display has at least one display to enable.
    keep_ids = [
        dc_id
        for frag, dc_id in id_map.items()
        if frag != target_fragment and is_output_enabled(frag)
    ]
    if not keep_ids:
        log.warning("Cannot disable %s: it is the only active display", target_fragment)
        return False

    ps = (
        f"Import-Module DisplayConfig; "
        f"Enable-Display -DisplayId {','.join(str(i) for i in keep_ids)} "
        f"-DisplayIdToDisable {target_id}"
    )
    log.debug("DisplayConfig disable: %s", ps)
    try:
        result = _powershell(ps, timeout=20)
    except subprocess.TimeoutExpired:
        log.error("Enable-Display (disable %s) timed out", target_fragment)
        return False
    if result.returncode != 0:
        log.error("Failed to disable %s: %s", target_fragment, result.stderr.strip()[:120])
        return False

    _invalidate_cache()
    log.info("Display %s → OFF (via DisplayConfig)", target_fragment)
    return True


def set_output(monitor_fragment: str, enabled: bool) -> bool:
    """Enable or disable the display identified by its Short Monitor ID fragment."""
    if not enabled:
        ok = _dc_disable(monitor_fragment)
        if not ok:
            log.error("DisplayConfig disable %s failed", monitor_fragment)
        return ok

    # Enabling: use Enable-Display from the DisplayConfig PS module.
    # Uses the CCD API (QDC_ALL_PATHS) which can recover HDMI monitors that have
    # vanished from the live list — the same path Windows Settings uses.
    # Falls back to SetDisplayConfig(EXTEND) if the module is absent.
    if not _dc_enable(monitor_fragment):
        log.warning("DisplayConfig unavailable — falling back to SetDisplayConfig(EXTEND)")
        _extend_all()
    _invalidate_cache()
    log.info("Display %s → ON", monitor_fragment)
    return True


def is_display_on(friendly_name: str) -> bool:
    """Check if a friendly-named display (from config.DISPLAYS) is currently on."""
    fragment = config.DISPLAYS.get(friendly_name)
    if not fragment:
        return False
    return is_output_enabled(fragment)


def set_exclusive_output(friendly_name: str) -> bool:
    """
    Enable only the named display; disable all others in config.DISPLAYS.

    Uses Enable-Display -DisplayIdToDisable from the MartinGC94/DisplayConfig
    PowerShell module for an atomic enable+disable in a single CCD API call.
    Enable-Display uses QDC_ALL_PATHS — the same path as Windows Settings
    "Extend desktop to this display" / "Show only on X".
    """
    global _override, _override_until
    target_fragment = config.DISPLAYS.get(friendly_name)
    if not target_fragment:
        log.warning("Unknown display: %s", friendly_name)
        return False

    _override       = friendly_name
    _override_until = _time.monotonic() + 30.0  # long window for 4K/HDMI negotiation

    # Attempt atomic switch via DisplayConfig PS module.
    if _dc_enable_exclusive(target_fragment):
        log.info("Active display → %s", friendly_name)
        return True

    # Fallback path (module not installed or display physically disconnected).
    log.warning("DisplayConfig switch failed — using SetDisplayConfig(EXTEND) fallback")
    _extend_all()
    deadline = _time.monotonic() + 15.0
    while _time.monotonic() < deadline:
        _time.sleep(1.0)
        if is_output_enabled(target_fragment):
            break
    else:
        log.warning("%s did not become active within 15 s — display may be disconnected",
                    target_fragment)
        return False
    for frag in (f for n, f in config.DISPLAYS.items() if f != target_fragment):
        _dc_disable(frag)
    _invalidate_cache()
    log.info("Active display → %s (via fallback)", friendly_name)
    return True


def get_active_display() -> str:
    """
    Return the friendly name if exactly one configured display is active,
    'Multiple' if more than one, or 'None'.
    """
    global _override
    if _override and _time.monotonic() < _override_until:
        return _override
    _override = None

    if _manual_mode:
        return "Multiple"

    matches = [name for name, frag in config.DISPLAYS.items() if is_output_enabled(frag)]
    if len(matches) == 1:
        return matches[0]
    if len(matches) > 1:
        return "Multiple"
    return "None"


def set_manual_mode(enabled: bool):
    global _manual_mode
    _manual_mode = enabled
    log.info("Manual display mode %s", "enabled" if enabled else "disabled")


def is_manual_mode() -> bool:
    return _manual_mode


if __name__ == "__main__":
    list_outputs()
