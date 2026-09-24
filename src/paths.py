"""
sensor-bridge  —  paths.py

Path helpers that work the same way in a normal Python run and inside a
PyInstaller-frozen sensorbridge.exe.

    bundle_dir()   Directory holding read-only bundled resources (icon,
                   LibreHardwareMonitor/, config.example.py).  In dev this
                   is the project root; in a frozen build it is sys._MEIPASS.

    install_dir()  Directory holding the user's editable config.py — in dev
                   the project root; in a frozen build the folder containing
                   sensorbridge.exe (next to which the user keeps config.py).
"""

import os
import sys


def bundle_dir() -> str:
    if getattr(sys, "frozen", False):
        return sys._MEIPASS
    return os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))


def install_dir() -> str:
    if getattr(sys, "frozen", False):
        return os.path.dirname(sys.executable)
    return os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
