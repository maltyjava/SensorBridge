#!/bin/sh
# Installs SensorBridge for Linux: downloads the newest Linux release's AppImage and runs it. The AppImage installs
# itself to ~/.local/bin, adds the app menu entry and starts with your desktop session from then on.
#   curl -fsSL https://raw.githubusercontent.com/maltyjava/SensorBridge/linux/install/install.sh | sh
set -eu
REPO=maltyjava/SensorBridge

fail() { echo "$1" >&2; command -v notify-send >/dev/null && notify-send -a SensorBridge "SensorBridge wasn't installed" "$1"; exit 1; }

echo "Finding the newest SensorBridge for Linux..."
url=$(curl -fsSL "https://api.github.com/repos/$REPO/releases?per_page=30" \
    | grep -o "https://github.com/$REPO/releases/download/linux-v[^\"]*\.AppImage" | head -n 1) \
    || fail "GitHub couldn't be reached."
[ -n "$url" ] || fail "There's no Linux release yet."

dir=$(mktemp -d)
echo "Downloading $url"
curl -fL --progress-bar "$url" -o "$dir/SensorBridge.AppImage" || fail "The download failed."
chmod +x "$dir/SensorBridge.AppImage"

echo "Installing..."
setsid -f "$dir/SensorBridge.AppImage" >/dev/null 2>&1
sleep 3
echo "Done. SensorBridge is in your app menu and starts when you sign in."
sleep 2
