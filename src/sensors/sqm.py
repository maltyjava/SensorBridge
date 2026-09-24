"""
sensor-bridge  —  sensors/sqm.py  (Windows)
SQM (Smart Queue Management) toggle for an OpenWrt router via SSH.

Requires OpenSSH for Windows (ships with Windows 10/11) and an SSH config
host entry for the router (e.g. Host openwrt in %USERPROFILE%\\.ssh\\config).
"""

import logging
import subprocess

import config

log = logging.getLogger(__name__)

WAN_IFACE = "pppoe-wan"


def _ssh(cmd: str, timeout: int = 5) -> tuple[int, str]:
    try:
        r = subprocess.run(
            ["ssh", config.SQM_SSH_HOST, cmd],
            capture_output=True, text=True, timeout=timeout,
            creationflags=subprocess.CREATE_NO_WINDOW,
        )
        return r.returncode, r.stdout.strip()
    except (subprocess.TimeoutExpired, FileNotFoundError) as e:
        log.warning("SQM SSH command failed: %s", e)
        return -1, ""


def get_enabled() -> bool | None:
    rc, out = _ssh(f"tc qdisc show dev {WAN_IFACE}")
    if rc != 0:
        log.warning("SQM: failed to read state (rc=%d)", rc)
        return None
    return "cake" in out


def set_enabled(enable: bool) -> bool:
    val = "1" if enable else "0"
    rc, _ = _ssh(f"uci set sqm.@queue[0].enabled='{val}' && uci commit sqm")
    if rc != 0:
        log.error("SQM: failed to set enabled=%s (rc=%d)", val, rc)
        return False

    action = "/etc/init.d/sqm restart" if enable else "/etc/init.d/sqm stop"
    rc2, _ = _ssh(action, timeout=10)
    if rc2 != 0:
        log.warning("SQM: service %s returned rc=%d", action, rc2)

    log.info("SQM %s", "enabled" if enable else "disabled")
    return True
