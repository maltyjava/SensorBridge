# ════════════════════════════════════════════════════════════════
#  sensor-bridge  —  config.py  (Windows)
#  Copy or rename to config.py and edit the values to match your
#  setup.  sensorbridge.exe will create this file for you next to
#  the .exe on first launch if it is missing.
# ════════════════════════════════════════════════════════════════

# ── MQTT Broker ─────────────────────────────────────────────────
MQTT_HOST     = "192.168.1.10"
MQTT_PORT     = 1883
MQTT_USER     = "changeme"
MQTT_PASSWORD = "changeme"

# ── Device Identity ──────────────────────────────────────────────
DEVICE_ID   = "my_pc"
BASE_TOPIC  = f"sensor_bridge/{DEVICE_ID}"

# How often (seconds) sensor values are published
SENSOR_INTERVAL = 5

# HA device metadata
DEVICE_INFO = {
    "identifiers":    [DEVICE_ID],
    "name":           "My PC",
    "model":          "Generic Windows PC",
    "manufacturer":   "OEM",
    "sw_version":     "2.0-windows",
}

# ── Display outputs ─────────────────────────────
# Values are the EDID hardware ID fragment for each monitor.
# Discover with: python -c "from sensors import display; display.list_outputs()"
DISPLAYS = {
    # "Internal":  "BOE1234",
    # "Monitor":   "DEL5678",
    # "TV":        "LGE9ABC",
}

# ── Display → Audio mapping ─────────────────────
DISPLAY_AUDIO_MAP = {
    # "Monitor": "Monitor",
}

# ── Audio output devices ─────────────────────────────────────────
# Friendly name → substring of the Windows audio device friendly name.
# Discover with: python -c "from sensors import audio; audio.list_devices()"
SINKS = {
    # "Internal": "Speaker (Realtek(R) Audio)",
    # "Monitor":  "Speakers (Monitor USB Audio)",
}

# ── Game streaming detection ─────────────────────
STREAMING_SINK_PREFIX = "steam streaming speakers"

# ── Power profiles ──────────────────────────────
POWER_PROFILES = {
    "Performance": "ded574b5-45a0-4f42",
    "Balanced":    "00000000-0000-0000-0000-000000000000",
    "Eco":         "961cc777-2547-4f9d-8174-7d86181b8a7a",
}

# ── Away Mode ───────────────────────────────────
AWAY_DISPLAY = "Virtual"
AWAY_SINK    = "Virtual"

# ── SQM (Smart Queue Management) ────────────────
SQM_ENABLED  = False
SQM_SSH_HOST = "router"

# ── USB Cooler (Llano V12 Ultra) ────────────────
COOLER_ENABLED    = False
COOLER_VENDOR_ID  = 0x374A
COOLER_PRODUCT_ID = 0xB101

COOLER_FAN_CURVES = {
    "Quiet": [
        [0, 1], [40, 1], [50, 1], [60, 1],
        [70, 5], [80, 5], [90, 10], [100, 20],
    ],
    "Balanced": [
        [0, 10], [10, 12], [20, 13], [40, 14], [50, 18],
        [60, 21], [70, 25], [80, 28], [90, 32], [100, 36],
    ],
    "Gaming": [
        [0, 15], [40, 20], [50, 30], [60, 40],
        [70, 55], [80, 70], [90, 85], [100, 100],
    ],
}

COOLER_PRESET_MODES    = ["Manual"] + list(COOLER_FAN_CURVES.keys())
COOLER_CURVE_INTERVAL  = 3
COOLER_TEMP_SAMPLES    = 5
COOLER_TEMP_HYSTERESIS = 3
