"""
sensor-bridge  —  sensors/gpu.py  (Windows)
GPU sensors (both dGPU and iGPU) via LibreHardwareMonitor WMI.

Falls back to nvidia-smi subprocess for dGPU data only when LHM is not
running.  No iGPU data is available via the nvidia-smi fallback path.
"""

import logging
import subprocess

try:
    from sensors import lhm as _lhm
except ImportError:
    _lhm = None  # type: ignore[assignment]

log = logging.getLogger(__name__)

_DGPU_KEYS = (
    "gpu_temp", "gpu_load", "gpu_mem_used_mb", "gpu_mem_total_mb",
    "gpu_mem_used_pct", "gpu_power_w", "gpu_clock_mhz", "gpu_fan_pct",
)
_IGPU_KEYS = ("igpu_temp", "igpu_power_w", "igpu_load")

# nvidia-smi query used as last-resort fallback (dGPU only, no iGPU)
_NV_QUERY = [
    "nvidia-smi",
    "--query-gpu="
    "temperature.gpu,"
    "utilization.gpu,"
    "memory.used,"
    "memory.total,"
    "power.draw,"
    "clocks.current.graphics,"
    "fan.speed",
    "--format=csv,noheader,nounits",
]
_NV_KEYS = [
    "gpu_temp", "gpu_load", "gpu_mem_used_mb", "gpu_mem_total_mb",
    "gpu_power_w", "gpu_clock_mhz", "gpu_fan_pct",
]


def snapshot() -> dict:
    """Return GPU metrics dict (dGPU + iGPU where available)."""

    # LHM WMI provides both dGPU and iGPU readings
    if _lhm is not None:
        lhm_data = _lhm.get_snapshot()
        data = {k: lhm_data[k] for k in _DGPU_KEYS + _IGPU_KEYS if k in lhm_data}
        if data:
            return data

    # nvidia-smi fallback — dGPU only, triggered only when LHM is unavailable
    log.debug("LHM unavailable — falling back to nvidia-smi for dGPU")
    try:
        out = subprocess.check_output(
            _NV_QUERY,
            stderr=subprocess.DEVNULL,
            timeout=5,
            creationflags=subprocess.CREATE_NO_WINDOW,
        ).decode().strip()
    except (subprocess.CalledProcessError, FileNotFoundError,
            subprocess.TimeoutExpired) as exc:
        log.warning("nvidia-smi fallback failed: %s", exc)
        return {}

    data = {}
    for k, v in zip(_NV_KEYS, [p.strip() for p in out.split(",")]):
        if v and v != "[N/A]":
            try:
                data[k] = float(v)
            except ValueError:
                pass

    used  = data.get("gpu_mem_used_mb")
    total = data.get("gpu_mem_total_mb")
    if used is not None and total:
        data["gpu_mem_used_pct"] = round(100 * used / total, 1)

    return data
