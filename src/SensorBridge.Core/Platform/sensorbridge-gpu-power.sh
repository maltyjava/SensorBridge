#!/bin/sh
# sensorbridge-gpu-power 1
# Installed by SensorBridge's "Grant access". Sets the HP OMEN GPU power mode (custom TGP and Dynamic Boost)
# through the firmware's WMI method, the same call OmenMon and the kernel's hp-wmi driver make. Runs as root
# through pkexec, so it accepts nothing but: get | min | med | max. Delete this file to undo.
set -eu
METHOD='\_SB.WMID.WMAA'
CALL=/proc/acpi/call
PAD=00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000

case "${1:-}" in
    get) ;;
    min) WANT="00 00" ;;
    med) WANT="01 00" ;;
    max) WANT="01 01" ;;
    *) echo "usage: sensorbridge-gpu-power get|min|med|max" >&2; exit 2 ;;
esac

[ -e "$CALL" ] || modprobe acpi_call 2>/dev/null || true
[ -e "$CALL" ] || { echo "The acpi_call module isn't installed (Arch: acpi_call, or acpi_call-dkms for other kernels)." >&2; exit 3; }
exec 9>/run/sensorbridge-gpu-power.lock
flock 9

# Buffer: "SECU", command 0x20008, query ($1), data size 4, the 4 data bytes ($2), zeros up to 128 data bytes.
# $3 is the WMI method id: 2 when 4 bytes come back, 1 when nothing does.
query() {
    printf '%s 0 %s b5345435508000200%s04000000%s%s\n' "$METHOD" "$3" "$1" "$2" "$PAD" > "$CALL"
}

# Answer: sigpass (4 bytes), return code (4), then custom TGP, Dynamic Boost, D-state, slowdown temperature.
read_state() {
    query 21000000 00000000 2
    # shellcheck disable=SC2046
    set -- $(tr -d '\0{},' < "$CALL")
    [ $# -ge 12 ] || { echo "Unexpected answer: $*" >&2; exit 4; }
    [ $(($5)) = 0 ] || { echo "The firmware refused the read (code $(($5)))." >&2; exit 4; }
    CTGP=$(($9)); PPAB=$((${10})); DSTATE=$((${11})); PEAK=$((${12}))
}

read_state
if [ -n "${WANT:-}" ]; then
    set -- $WANT
    # D-state 1 is full speed; the slowdown temperature is kept, as the kernel driver does.
    query 22000000 "$(printf '%s%s01%02x' "$1" "$2" "$PEAK")" 1
    sleep 1
    read_state
fi
echo "$CTGP $PPAB $DSTATE $PEAK"
