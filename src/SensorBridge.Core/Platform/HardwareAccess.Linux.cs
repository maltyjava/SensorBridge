namespace SensorBridge.Core.Platform;

/// <summary>
/// CPU power (RAPL), the CPU power limits, the cooler's USB device and the GPU power mode are only available to
/// root by default. A one-time setup adds udev rules that give the user access (and, on HP laptops, the GPU power
/// helper), so SensorBridge itself never runs as root.
/// </summary>
public static class HardwareAccess
{
    private const string RulesFile = "/etc/udev/rules.d/70-sensorbridge.rules";

    /// <summary>Windows needs a restart after installing its driver; Linux never does.</summary>
    public static bool NeedsRestart => false;

    /// <summary>False when the PC has RAPL power counters this user can't read.</summary>
    public static bool CanReadCpuPower => !Directory.Exists("/sys/class/powercap")
        || Directory.GetDirectories("/sys/class/powercap", "intel-rapl*")
            .Select(d => Path.Combine(d, "energy_uj")).Where(File.Exists).All(CanRead);

    /// <summary>False when built-in laptop PWM fans exist but this user can't change them.</summary>
    public static bool CanControlLaptopFans => LaptopFan.CanWrite();

    /// <summary>False when the cooler is plugged in but can't be opened.</summary>
    public static bool CanUseCooler(int vendorId, int productId)
    {
        if (!Directory.Exists("/sys/class/hidraw")) return true;
        var id = $"{vendorId:X8}:{productId:X8}";
        foreach (var dir in Directory.GetDirectories("/sys/class/hidraw"))
        {
            try
            {
                if (!File.ReadAllText(Path.Combine(dir, "device/uevent")).Contains(id, StringComparison.OrdinalIgnoreCase)) continue;
                using var _ = new FileStream(Path.Combine("/dev", Path.GetFileName(dir)), FileMode.Open, FileAccess.ReadWrite);
            }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { }
        }
        return true;
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            return f.ReadByte() >= 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>Asks for the administrator password (polkit) and installs the rules. Returns null on success, else why not.</summary>
    public static async Task<string?> GrantAsync(int vendorId, int productId)
    {
        var result = await Shell.RunAsync("pkexec", ["/bin/sh", "-c", Script(vendorId, productId, OmenGpu.IsSupported())], TimeSpan.FromMinutes(5));
        return result.Code switch
        {
            0 => null,
            126 or 127 => "Administrator rights were declined, so access wasn't granted.",
            _ => $"Access couldn't be granted: {result.Message}",
        };
    }

    /// <summary>
    /// Only numbers are inserted: the IDs, and the user ID (from pkexec, not from us). With <paramref name="gpu"/>,
    /// also installs the GPU power helper (see <see cref="OmenGpu"/>), the polkit rule that lets this user run it,
    /// installs acpi_call if it's missing (Arch and Debian families), and loads it at boot.
    /// </summary>
    internal static string Script(int vendorId, int productId, bool gpu) => $$"""
        set -e
        # pkexec keeps the caller's directory, which is inside the AppImage's mount: only the user can enter that,
        # not root or the user pacman downloads as.
        cd /
        case "$PKEXEC_UID" in ''|*[!0-9]*) echo "run this with pkexec" >&2; exit 1;; esac
        cat > {{RulesFile}} <<RULES
        # Installed by SensorBridge. Delete this file to undo.
        ACTION=="add|change", KERNEL=="hidraw*", ATTRS{idVendor}=="{{vendorId:x4}}", ATTRS{idProduct}=="{{productId:x4}}", TAG+="uaccess", OWNER="$PKEXEC_UID", MODE="0600"
        ACTION=="add|change", SUBSYSTEM=="powercap", KERNEL=="intel-rapl*", RUN+="/bin/chown $PKEXEC_UID /sys%p/energy_uj"
        ACTION=="add|change", SUBSYSTEM=="powercap", ATTR{name}=="package-*", RUN+="/bin/chown $PKEXEC_UID /sys%p/constraint_0_power_limit_uw /sys%p/constraint_1_power_limit_uw"
        ACTION=="add|change", SUBSYSTEM=="hwmon", ATTR{name}=="hp", RUN+="/bin/sh -c 'for f in /sys%p/pwm*; do [ -e \"\$f\" ] && /bin/chown $PKEXEC_UID \"\$f\"; done'"
        RULES
        {{(gpu ? GpuScript : "")}}
        udevadm control --reload
        udevadm trigger --action=add --subsystem-match=powercap --subsystem-match=hidraw --subsystem-match=hwmon
        udevadm settle --timeout=10
        {{(gpu ? GpuCheck : "")}}
        """;

    /// <summary>Last, so the rules are in place either way: says why acpi_call is still missing.</summary>
    private const string GpuCheck = """
        if [ -n "${ACPI_FAILED:-}" ]; then
            echo "The acpi_call kernel module couldn't be installed, so GPU power won't work: $(grep -v '^ *$' "$ACPI_LOG" | tail -n 4 | tr '\n' ' ')" >&2
            exit 3
        fi
        """;

    private static string GpuScript => $$"""
        USER_NAME=$(id -nu "$PKEXEC_UID")
        mkdir -p {{Path.GetDirectoryName(OmenGpu.HelperPath)}}
        cat > {{OmenGpu.HelperPath}}.new <<'HELPER'
        {{OmenGpu.Helper.TrimEnd('\n')}}
        HELPER
        chmod 0755 {{OmenGpu.HelperPath}}.new
        mv -f {{OmenGpu.HelperPath}}.new {{OmenGpu.HelperPath}}
        cat > {{OmenGpu.PolkitRule}} <<POLKIT
        // Installed by SensorBridge: lets $USER_NAME run the GPU power helper without a password. Delete this file to undo.
        polkit.addRule(function(action, subject) {
            if (action.id == "org.freedesktop.policykit.exec" && action.lookup("program") == "{{OmenGpu.HelperPath}}" && subject.user == "$USER_NAME")
                return polkit.Result.YES;
        });
        POLKIT
        chmod 0644 {{OmenGpu.PolkitRule}}
        # acpi_call as DKMS, built for the running kernel (distro packages of the built module only suit stock kernels).
        ACPI_LOG=$(mktemp)
        trap 'rm -f "$ACPI_LOG"' EXIT
        if ! modinfo acpi_call >/dev/null 2>&1; then
            KERNEL_RELEASE=$(uname -r)
            if command -v pacman >/dev/null 2>&1; then
                KERNEL_PKG=$(pacman -Qqo "/usr/lib/modules/$KERNEL_RELEASE/vmlinuz" 2>/dev/null || true)
                # The built acpi_call (or acpi_call-lts) suits only Arch's own kernel, and conflicts with the DKMS one.
                for PREBUILT in acpi_call acpi_call-lts; do
                    if pacman -Q "$PREBUILT" >/dev/null 2>&1; then pacman -R --noconfirm "$PREBUILT" >>"$ACPI_LOG" 2>&1 || true; fi
                done
                pacman -S --needed --noconfirm acpi_call-dkms ${KERNEL_PKG:+"$KERNEL_PKG-headers"} >"$ACPI_LOG" 2>&1 \
                    || pacman -S --needed --noconfirm acpi_call-dkms >>"$ACPI_LOG" 2>&1 || true
            elif command -v apt-get >/dev/null 2>&1; then
                DEBIAN_FRONTEND=noninteractive apt-get install -y acpi-call-dkms "linux-headers-$KERNEL_RELEASE" >"$ACPI_LOG" 2>&1 \
                    || DEBIAN_FRONTEND=noninteractive apt-get install -y acpi-call-dkms >>"$ACPI_LOG" 2>&1 || true
            else
                echo "No package manager SensorBridge knows (pacman, apt-get): install acpi_call yourself." >"$ACPI_LOG"
            fi
        fi
        if modinfo acpi_call >/dev/null 2>&1; then
            echo acpi_call > {{OmenGpu.ModulesLoad}}
            modprobe acpi_call || true
        else
            ACPI_FAILED=1
        fi
        """;
}
