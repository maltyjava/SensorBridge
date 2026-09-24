"""
sensor-bridge  —  sensors/cpu.py  (Windows)
CPU and system sensors.

Hardware readings (temps, power, load) come from LibreHardwareMonitor WMI via
lhm.py.  CPU load % and RAM usage fall back to psutil when LHM is unavailable
— psutil is always present and trivially cheap.
"""

import logging

import psutil

try:
    from sensors import lhm as _lhm
except ImportError:
    _lhm = None  # type: ignore[assignment]

log = logging.getLogger(__name__)


def get_cpu_load() -> float:
    """Return overall CPU utilisation % (non-blocking psutil)."""
    return round(psutil.cpu_percent(interval=None), 1)


def get_ram() -> dict:
    """Return RAM usage from psutil."""
    vm = psutil.virtual_memory()
    return {
        "ram_total_gb": round(vm.total   / (1024 ** 3), 1),
        "ram_used_gb":  round(vm.used    / (1024 ** 3), 1),
        "ram_used_pct": round(vm.percent, 1),
    }


def snapshot() -> dict:
    """Return CPU and system metrics dict."""
    data: dict = {}

    # LHM WMI is the primary source for hardware sensors
    if _lhm is not None:
        lhm_snap = _lhm.get_snapshot()
        for k in ("package_temp", "core_temp_max", "core_temp_avg",
                  "cpu_power", "nvme_temp", "nvme_1_temp", "nvme_2_temp",
                  "nvme_1_free_gb", "nvme_2_free_gb",
                  "nvme_1_name", "nvme_2_name", "cpu_load",
                  "ram_used_gb", "ram_used_pct"):
            if k in lhm_snap:
                data[k] = lhm_snap[k]

    # psutil fallback for load and RAM — always available, zero extra cost
    if "cpu_load" not in data:
        data["cpu_load"] = get_cpu_load()

    ram = get_ram()
    data["ram_total_gb"] = ram["ram_total_gb"]   # always from psutil (stable)
    if "ram_used_gb"  not in data:
        data["ram_used_gb"]  = ram["ram_used_gb"]
    if "ram_used_pct" not in data:
        data["ram_used_pct"] = ram["ram_used_pct"]

    return data
