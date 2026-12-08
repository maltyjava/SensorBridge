#!/bin/sh
# Installs SensorBridge for Linux: downloads the newest Linux release's AppImage and runs it. The AppImage installs
# itself to ~/.local/bin, adds the app menu entry and starts with your desktop session from then on.
#   curl -fsSL https://raw.githubusercontent.com/maltyjava/SensorBridge/linux/install/install.sh | sh
set -eu
REPO=maltyjava/SensorBridge

fail() { echo "$1" >&2; command -v notify-send >/dev/null && notify-send -a SensorBridge "SensorBridge wasn't installed" "$1"; exit 1; }

dir=$(mktemp -d)
echo "Finding the newest SensorBridge for Linux..."
if command -v gh >/dev/null && gh auth status >/dev/null 2>&1; then
    # Works while the repository is private too.
    tag=$(gh release list --repo "$REPO" --limit 30 --json tagName -q '.[].tagName' | grep '^linux-v' | head -n 1) \
        || fail "There's no Linux release yet."
    echo "Downloading $tag"
    gh release download "$tag" --repo "$REPO" --pattern SensorBridge.AppImage --dir "$dir" || fail "The download failed."
else
    url=$(curl -fsSL "https://api.github.com/repos/$REPO/releases?per_page=30" \
        | grep -o "https://github.com/$REPO/releases/download/linux-v[^\"]*\.AppImage" | head -n 1) \
        || fail "GitHub couldn't be reached. If the repository is private, sign in with: gh auth login"
    [ -n "$url" ] || fail "There's no Linux release yet."
    echo "Downloading $url"
    curl -fL --progress-bar "$url" -o "$dir/SensorBridge.AppImage" || fail "The download failed."
fi
chmod +x "$dir/SensorBridge.AppImage"

echo "Installing..."
# Its own unit: this terminal's unit, and everything left in it, ends when the window closes.
systemd-run --user --collect --quiet "$dir/SensorBridge.AppImage" 2>/dev/null \
    || setsid -f "$dir/SensorBridge.AppImage" >/dev/null 2>&1
sleep 8
echo "Done. SensorBridge is in your app menu and starts when you sign in."
sleep 2
