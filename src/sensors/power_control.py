"""
sensor-bridge  —  sensors/power_control.py  (Windows)
PC power control — sleep, hibernate, restart, shutdown.
"""

import logging
import subprocess

log = logging.getLogger(__name__)


def sleep_pc() -> bool:
    """Put PC to sleep. Returns True on success."""
    try:
        subprocess.run(
            ["rundll32.exe", "powrprof.dll,SetSuspendState", "0,1,0"],
            creationflags=subprocess.CREATE_NO_WINDOW,
            timeout=5,
        )
        log.info("Sleep command sent")
        return True
    except Exception as e:
        log.error("Sleep failed: %s", e)
        return False


def hibernate_pc() -> bool:
    """Hibernate the PC. Returns True on success."""
    try:
        subprocess.run(
            ["rundll32.exe", "powrprof.dll,SetSuspendState", "1,1,0"],
            creationflags=subprocess.CREATE_NO_WINDOW,
            timeout=5,
        )
        log.info("Hibernate command sent")
        return True
    except Exception as e:
        log.error("Hibernate failed: %s", e)
        return False


def restart_pc() -> bool:
    """Restart the PC (30 second countdown). Returns True on success."""
    try:
        subprocess.run([
            "shutdown", "/r", "/t", "30",
            "/c", "SensorBridge: Restarting PC in 30 seconds..."
        ], creationflags=subprocess.CREATE_NO_WINDOW, timeout=5)
        log.info("Restart command sent")
        return True
    except Exception as e:
        log.error("Restart failed: %s", e)
        return False


def shutdown_pc() -> bool:
    """Shutdown the PC (30 second countdown). Returns True on success."""
    try:
        subprocess.run([
            "shutdown", "/s", "/t", "30",
            "/c", "SensorBridge: Shutting down PC in 30 seconds..."
        ], creationflags=subprocess.CREATE_NO_WINDOW, timeout=5)
        log.info("Shutdown command sent")
        return True
    except Exception as e:
        log.error("Shutdown failed: %s", e)
        return False


def cancel_shutdown() -> bool:
    """Cancel pending shutdown/restart. Returns True on success."""
    try:
        subprocess.run(
            ["shutdown", "/a"],
            creationflags=subprocess.CREATE_NO_WINDOW,
            timeout=5,
        )
        log.info("Shutdown/restart cancelled")
        return True
    except Exception as e:
        log.warning("Cancel shutdown failed (may not have been pending): %s", e)
        return False
