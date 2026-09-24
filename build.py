"""
Build sensorbridge.exe with PyInstaller.

Usage:
    python build.py

Outputs to  dist/sensorbridge/  (one-folder build).  Copy the whole folder
anywhere on the machine that will run it; the user's editable config.py
lives next to sensorbridge.exe.
"""

import os
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))


def regenerate_icon():
    """Rebuild icon.ico from icon.png with all common sizes."""
    try:
        from PIL import Image
    except ImportError:
        print("Pillow not installed; skipping icon regeneration")
        return
    png = os.path.join(HERE, "icon.png")
    ico = os.path.join(HERE, "icon.ico")
    if not os.path.exists(png):
        return
    Image.open(png).convert("RGBA").save(
        ico,
        sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)],
    )
    print(f"  Regenerated {ico}")


def clean():
    for d in ("build", "dist"):
        p = os.path.join(HERE, d)
        if os.path.isdir(p):
            print(f"  Removing {p}")
            shutil.rmtree(p, ignore_errors=True)


def run_pyinstaller():
    print("  Running PyInstaller...")
    rc = subprocess.call([
        sys.executable, "-m", "PyInstaller",
        "sensorbridge.spec", "--noconfirm",
    ], cwd=HERE)
    if rc != 0:
        print(f"[ERROR] PyInstaller exit={rc}")
        sys.exit(rc)


def main():
    print("SensorBridge build")
    print("──────────────────")
    regenerate_icon()
    clean()
    run_pyinstaller()
    exe = os.path.join(HERE, "dist", "sensorbridge", "sensorbridge.exe")
    if os.path.exists(exe):
        size_mb = os.path.getsize(exe) / (1024 * 1024)
        total_mb = sum(
            os.path.getsize(os.path.join(dp, f))
            for dp, _, files in os.walk(os.path.dirname(exe))
            for f in files
        ) / (1024 * 1024)
        print()
        print(f"  Built:      {exe}  ({size_mb:.1f} MB)")
        print(f"  Total dist: {total_mb:.1f} MB")
        print()
        print("  Next steps:")
        print("  1. Copy dist/sensorbridge/ to its final location")
        print("  2. Copy or edit config.py next to sensorbridge.exe")
        print("  3. Right-click sensorbridge.exe → Run as administrator (first run only,")
        print("     so LibreHardwareMonitorLib's WinRing0 driver can install its service)")
        print("  4. Right-click the tray icon → 'Start with Windows' to autostart elevated")


if __name__ == "__main__":
    main()
