"""
sensor-bridge  —  sensors/lhm.py  (Windows)

Hardware sensor data read in-process via LibreHardwareMonitorLib.dll.

Loads the LHM library directly through pythonnet (coreclr), so there is no
separate LibreHardwareMonitor.exe to launch, no web server to poll, and no
WMI provider to depend on.  The library spins up the WinRing0 kernel driver
once, and we tear it down cleanly at exit (and re-initialise after resume
from sleep so post-wake reads still work).

Requires administrator privileges on first run so WinRing0 can install its
service.  After that the service persists and unprivileged reads succeed,
but elevation is still safer because the driver is restarted on demand.

Public API (unchanged from the previous HTTP/WMI implementation):
    get_snapshot() -> dict
    list_sensors() -> None    # debug helper
    on_resume()    -> None    # called by power_events on resume from sleep
"""

import logging
import os
import sys
import threading
import time
from contextlib import suppress

import config
from paths import bundle_dir

log = logging.getLogger(__name__)

# ── pythonnet bootstrap ────────────────────────────────────────────────────────
# pythonnet must be told to use coreclr (instead of the default .NET Framework)
# before `import clr`.  LHM 0.9.6 targets net10.0, so we pass a runtimeconfig
# that requests the same TFM with rollForward so any 10.x patch works.

_LHM_DIR  = os.path.join(bundle_dir(), "LibreHardwareMonitor")
_LHM_DLL  = os.path.join(_LHM_DIR, "LibreHardwareMonitorLib.dll")
_RT_JSON  = os.path.join(_LHM_DIR, "LibreHardwareMonitorLib.runtimeconfig.json")

_RUNTIME_CONFIG = """{
  "runtimeOptions": {
    "tfm": "net10.0",
    "rollForward": "Major",
    "frameworks": [
      { "name": "Microsoft.NETCore.App", "version": "10.0.0" }
    ]
  }
}
"""

_clr_ready = False
_Computer = None
_HardwareType = None
_SensorType = None


def _bootstrap_clr() -> bool:
    """Initialise pythonnet + coreclr and import the LHM types.  Idempotent."""
    global _clr_ready, _Computer, _HardwareType, _SensorType
    if _clr_ready:
        return True

    if not os.path.exists(_LHM_DLL):
        log.error("LibreHardwareMonitorLib.dll missing at %s", _LHM_DLL)
        return False

    if not os.path.exists(_RT_JSON):
        try:
            with open(_RT_JSON, "w", encoding="utf-8") as fh:
                fh.write(_RUNTIME_CONFIG)
        except OSError as exc:
            log.error("Could not write %s: %s", _RT_JSON, exc)
            return False

    try:
        from pythonnet import load
        load("coreclr", runtime_config=_RT_JSON)
    except Exception as exc:
        log.error("pythonnet load(coreclr) failed: %s", exc)
        return False

    try:
        import clr
        if _LHM_DIR not in sys.path:
            sys.path.insert(0, _LHM_DIR)
        clr.AddReference(_LHM_DLL)
        from LibreHardwareMonitor.Hardware import Computer, HardwareType, SensorType
    except Exception as exc:
        log.error("Failed to load LibreHardwareMonitorLib: %s", exc)
        return False

    _Computer     = Computer
    _HardwareType = HardwareType
    _SensorType   = SensorType
    _clr_ready    = True
    log.info("LibreHardwareMonitorLib loaded from %s", _LHM_DLL)
    return True


# ── Computer lifecycle ─────────────────────────────────────────────────────────

_computer = None
_computer_lock = threading.Lock()
_last_open_fail: float = 0.0
_OPEN_RETRY_INTERVAL = 30.0


def _open_computer():
    """Construct and Open() the LHM Computer instance.  Idempotent."""
    global _computer, _last_open_fail
    if _computer is not None:
        return _computer
    if time.monotonic() - _last_open_fail < _OPEN_RETRY_INTERVAL:
        return None
    if not _bootstrap_clr():
        _last_open_fail = time.monotonic()
        return None
    try:
        c = _Computer()
        c.IsCpuEnabled         = True
        c.IsGpuEnabled         = True
        c.IsMemoryEnabled      = True
        c.IsStorageEnabled     = True
        c.IsMotherboardEnabled = False
        c.IsControllerEnabled  = False
        c.IsNetworkEnabled     = False
        c.Open()
        _computer = c
        log.info("LHM Computer opened (CPU=%d GPU=%d Mem=%d Storage=%d)",
                 c.IsCpuEnabled, c.IsGpuEnabled, c.IsMemoryEnabled, c.IsStorageEnabled)
        return _computer
    except Exception as exc:
        _last_open_fail = time.monotonic()
        log.error("LHM Computer.Open() failed (need admin?): %s", exc)
        return None


def _close_computer():
    global _computer
    if _computer is None:
        return
    with suppress(Exception):
        _computer.Close()
    _computer = None


def on_resume():
    """Re-open the Computer after Windows wakes from sleep.

    WinRing0 needs to be reattached; the in-memory hardware list may also
    have stale references to drivers that were torn down.  The cheapest
    correct path is to close and re-Open.
    """
    log.info("LHM: re-opening after resume from sleep")
    with _computer_lock:
        _close_computer()
        # Give the kernel a moment to settle before reattaching to WinRing0.
        time.sleep(2.0)
        _open_computer()


# ── Snapshot cache ─────────────────────────────────────────────────────────────

_cache_snapshot: dict  = {}
_cache_ts:       float = 0.0
_CACHE_TTL:      float = 5.0


# ── Helpers ────────────────────────────────────────────────────────────────────

def _any(text: str, *needles: str) -> bool:
    return any(needle in text for needle in needles)


def _set_max(result: dict, key: str, value: float):
    rounded = round(value, 1)
    current = result.get(key)
    if current is None or rounded > current:
        result[key] = rounded


def _short_nvme_name(name: str | None, index: int) -> str:
    if not name:
        return f"NVMe {index}"
    parts = [part for part in name.replace("-", " ").split() if part]
    if not parts:
        return f"NVMe {index}"
    generic = {"ssd", "nvme", "drive", "disk", "harddisk"}
    for part in parts:
        cleaned = part.strip()
        if cleaned.lower() not in generic:
            return cleaned
    return parts[0]


def _apply_nvme_fields(result, nvme_names, nvme_temps, nvme_free_gb):
    drive_ids = sorted(set(nvme_names) | set(nvme_temps) | set(nvme_free_gb))
    if not drive_ids:
        return
    ordered_temps = [nvme_temps[d] for d in drive_ids if d in nvme_temps]
    if ordered_temps:
        result["nvme_temp"] = max(ordered_temps)
    for idx, drive_id in enumerate(drive_ids[:2], start=1):
        result[f"nvme_{idx}_name"] = _short_nvme_name(nvme_names.get(drive_id), idx)
        if drive_id in nvme_temps:
            result[f"nvme_{idx}_temp"] = nvme_temps[drive_id]
        if drive_id in nvme_free_gb:
            result[f"nvme_{idx}_free_gb"] = nvme_free_gb[drive_id]


def _walk(hw, result, accums, depth=0):
    """Recursively Update() and harvest sensor values from one IHardware."""
    try:
        hw.Update()
    except Exception:
        pass
    try:
        for sub in hw.SubHardware:
            _walk(sub, result, accums, depth + 1)
    except Exception:
        pass

    ident = (str(hw.Identifier) or "").lower()
    hw_name = (str(hw.Name) or "")

    if "/nvme/" in ident or "/hdd/" in ident:
        drive_key = "/".join(ident.split("/", 3)[:3])
        accums["nvme_names"].setdefault(drive_key, hw_name)

    try:
        sensors = hw.Sensors
    except Exception:
        return

    for s in sensors:
        try:
            value = s.Value
            if value is None:
                continue
            value = float(value)
        except Exception:
            continue

        sid   = (str(s.Identifier) or "").lower()
        name  = (str(s.Name) or "").lower()
        stype = (str(s.SensorType) or "").lower()

        if _any(sid, "/intelcpu/", "/amdcpu/"):
            if stype == "temperature":
                if _any(name, "package", "tctl", "tdie"):
                    accums["pkg_temps"].append(value)
                elif _any(name, "core max", "ccd max"):
                    result.setdefault("core_temp_max", round(value, 1))
                elif _any(name, "core average", "ccd average"):
                    result.setdefault("core_temp_avg", round(value, 1))
                elif _any(name, "core #", "p-core", "e-core", "ccd #") and "distance to tjmax" not in name:
                    accums["core_temps"].append(value)
            elif stype == "power" and _any(name, "package", "cpu", "cores", "total"):
                accums["cpu_power"].append(value)
            elif stype == "load" and _any(name, "cpu total", "total"):
                result.setdefault("cpu_load", round(value, 1))

        elif _any(sid, "/gpu-nvidia/", "/nvidiagpu/", "/gpu-amd/", "/atigpu/"):
            if stype == "temperature" and _any(name, "gpu core", "gpu", "core"):
                _set_max(result, "gpu_temp", value)
            elif stype == "load" and _any(name, "gpu core", "gpu", "d3d", "3d"):
                accums["dgpu_load"].append(value)
            elif stype == "power" and _any(name, "gpu", "package"):
                accums["dgpu_power"].append(value)
            elif stype == "clock" and _any(name, "gpu core", "graphics", "core"):
                _set_max(result, "gpu_clock_mhz", value)
            elif stype in ("smalldata", "data"):
                if _any(name, "gpu memory used", "memory used"):
                    result.setdefault("gpu_mem_used_mb", round(value))
                elif _any(name, "gpu memory total", "memory total"):
                    result.setdefault("gpu_mem_total_mb", round(value))
            elif stype in ("fan", "control") and "fan" in name:
                _set_max(result, "gpu_fan_pct", value)

        elif _any(sid, "/gpu-intel-integrated/", "/gpu-intel/", "/intelgpu/",
                       "/gpu-amd-integrated/", "/openglgpu/"):
            if stype == "temperature" and _any(name, "gpu core", "gpu", "core"):
                _set_max(result, "igpu_temp", value)
            elif stype == "power" and _any(name, "gpu", "package"):
                accums["igpu_power"].append(value)
            elif stype == "load" and _any(name, "gpu", "d3d", "3d", "render"):
                accums["igpu_load"].append(value)

        elif "/nvme/" in sid or "/hdd/" in sid:
            drive_key = "/".join(sid.split("/", 3)[:3])
            accums["nvme_names"].setdefault(drive_key, hw_name)
            if stype == "temperature":
                if _any(name, "composite", "temperature #1") or drive_key not in accums["nvme_temps"]:
                    accums["nvme_temps"][drive_key] = round(value, 1)
            elif stype == "data" and "free space" in name:
                accums["nvme_free"][drive_key] = round(value, 1)

        elif "/ram/" in sid:
            if stype == "load" and "memory" in name:
                result.setdefault("ram_used_pct", round(value, 1))
            elif stype == "data" and "memory used" in name:
                result.setdefault("ram_used_gb", round(value, 1))


# ── Public API ─────────────────────────────────────────────────────────────────

def get_snapshot() -> dict:
    """Return all hardware sensor values as a flat dict.  Same keys as before."""
    global _cache_snapshot, _cache_ts

    now = time.monotonic()
    if now - _cache_ts < _CACHE_TTL:
        return _cache_snapshot

    with _computer_lock:
        computer = _open_computer()
        if computer is None:
            return _cache_snapshot

        result: dict = {}
        accums = {
            "pkg_temps":  [],
            "core_temps": [],
            "cpu_power":  [],
            "dgpu_load":  [],
            "dgpu_power": [],
            "igpu_load":  [],
            "igpu_power": [],
            "nvme_names": {},
            "nvme_temps": {},
            "nvme_free":  {},
        }

        try:
            for hw in computer.Hardware:
                _walk(hw, result, accums)
        except Exception as exc:
            log.warning("LHM snapshot walk failed: %s — closing for retry", exc)
            _close_computer()
            return _cache_snapshot

    if accums["pkg_temps"]:
        result["package_temp"] = round(max(accums["pkg_temps"]), 1)
    if accums["core_temps"] and "core_temp_max" not in result:
        result["core_temp_max"] = round(max(accums["core_temps"]), 1)
        result["core_temp_avg"] = round(sum(accums["core_temps"]) / len(accums["core_temps"]), 1)
    if accums["cpu_power"]:
        result["cpu_power"] = round(max(accums["cpu_power"]), 1)
    _apply_nvme_fields(result, accums["nvme_names"], accums["nvme_temps"], accums["nvme_free"])
    if accums["dgpu_load"]:
        result["gpu_load"] = round(max(accums["dgpu_load"]), 1)
    if accums["dgpu_power"]:
        result["gpu_power_w"] = round(max(accums["dgpu_power"]), 1)
    if accums["igpu_load"]:
        result["igpu_load"] = round(max(accums["igpu_load"]), 1)
    if accums["igpu_power"]:
        result["igpu_power_w"] = round(max(accums["igpu_power"]), 1)

    used  = result.get("gpu_mem_used_mb")
    total = result.get("gpu_mem_total_mb")
    if used is not None and total:
        result["gpu_mem_used_pct"] = round(100 * used / total, 1)

    _cache_snapshot = result
    _cache_ts       = now
    return result


# ── Debug helper ───────────────────────────────────────────────────────────────

def list_sensors():
    """Print every hardware item and sensor LHM is exposing.

    Run:  python -c "from sensors import lhm; lhm.list_sensors()"
    """
    with _computer_lock:
        computer = _open_computer()
        if computer is None:
            print("LHM not available — Computer.Open() failed (need admin?)")
            return

        print("\n=== Hardware ===")
        for hw in computer.Hardware:
            print(f"  [{hw.HardwareType}]  {hw.Name}  (id: {hw.Identifier})")
            for sub in hw.SubHardware:
                print(f"    └ [{sub.HardwareType}]  {sub.Name}  (id: {sub.Identifier})")

        print("\n=== Sensors ===")
        def _dump(hw, prefix=""):
            try: hw.Update()
            except Exception: pass
            for s in hw.Sensors:
                print(f"  {prefix}{s.Identifier}  [{s.SensorType}]  {s.Name} = {s.Value}")
            for sub in hw.SubHardware:
                _dump(sub, prefix + "  ")

        for hw in computer.Hardware:
            _dump(hw)
