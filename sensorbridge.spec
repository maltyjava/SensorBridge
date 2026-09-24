# -*- mode: python ; coding: utf-8 -*-
"""
PyInstaller spec for SensorBridge.

Build with:
    pyinstaller sensorbridge.spec --noconfirm

Produces  dist/sensorbridge/sensorbridge.exe  plus supporting files.
"""

from PyInstaller.utils.hooks import collect_submodules

hidden = []
# pythonnet / clr_loader load pieces dynamically; help PyInstaller find them.
hidden += collect_submodules("clr_loader")
hidden += collect_submodules("pythonnet")
# comtypes generates modules on demand
hidden += ["comtypes.gen"]
# WMI / pywin32 pieces
hidden += ["win32timezone"]

a = Analysis(
    ["src/tray.py"],
    pathex=["src"],
    binaries=[],
    datas=[
        ("icon.png",                     "."),
        ("config.example.py",            "."),
        ("LibreHardwareMonitor",         "LibreHardwareMonitor"),
    ],
    hiddenimports=hidden,
    hookspath=[],
    runtime_hooks=[],
    excludes=[
        "config",       # user's editable config.py must NOT be baked in
        "tkinter",
    ],
    noarchive=False,
)
pyz = PYZ(a.pure, a.zipped_data)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name="sensorbridge",
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=False,
    console=False,            # no console window; tray-only
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon="icon.ico",
)

coll = COLLECT(
    exe,
    a.binaries,
    a.zipfiles,
    a.datas,
    strip=False,
    upx=False,
    upx_exclude=[],
    name="sensorbridge",
)
