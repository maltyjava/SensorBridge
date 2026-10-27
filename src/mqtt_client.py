"""
sensor-bridge  —  mqtt_client.py  (Windows)
Handles connection, reconnection, HA discovery, publish/subscribe.
"""

import json
import logging
import threading
import time

import paho.mqtt.client as mqtt

import config

log = logging.getLogger(__name__)


class MQTTClient:
    def __init__(self):
        # paho v2 CallbackAPIVersion.VERSION2.  v1 emits a DeprecationWarning at
        # construction time on paho-mqtt 2.x and will be removed entirely.  v2
        # callbacks take (client, userdata, ..., reason_code, properties).
        self._client = mqtt.Client(
            callback_api_version=mqtt.CallbackAPIVersion.VERSION2,
            client_id=config.DEVICE_ID,
            clean_session=True,
        )
        self._client.username_pw_set(config.MQTT_USER, config.MQTT_PASSWORD)
        self._client.on_connect    = self._on_connect
        self._client.on_disconnect = self._on_disconnect
        self._client.on_message    = self._on_message

        self._subscriptions: dict[str, callable] = {}
        self._discovery_sent: set[str] = set()
        self._connect_callbacks: list[callable] = []
        self._lock = threading.Lock()
        self._last_reconnect_attempt = 0.0
        self.connected = False

    def connect(self):
        self._client.will_set(
            f"{config.BASE_TOPIC}/status",
            payload="offline", qos=1, retain=True,
        )
        self._client.connect_async(config.MQTT_HOST, config.MQTT_PORT, keepalive=60)
        self._client.loop_start()

    def _socket_is_connected(self) -> bool:
        try:
            return bool(self._client.is_connected())
        except Exception:
            return self.connected

    def disconnect(self):
        self.publish("status", "offline", retain=True)
        self._client.loop_stop()
        self._client.disconnect()

    def _on_connect(self, client, userdata, flags, reason_code, properties=None):
        # paho v2: reason_code is a ReasonCode object (int-comparable: 0 == success)
        if reason_code == 0:
            log.info("MQTT connected")
            self.connected = True
            self.publish("status", "online", retain=True)
            for topic in self._subscriptions:
                self._client.subscribe(topic, qos=1)
            for callback in list(self._connect_callbacks):
                try:
                    callback()
                except Exception:
                    log.exception("Error in on-connect callback")
        else:
            log.error("MQTT connect failed: %s", reason_code)

    def _on_disconnect(self, client, userdata, disconnect_flags, reason_code, properties=None):
        self.connected = False
        log.warning("MQTT disconnected: %s — will auto-reconnect", reason_code)

    # Topics where a retained message replay would fire a destructive one-shot
    # action every time the bridge reconnects.  Any retained payload on these
    # topics is always stale and must be dropped — see the hibernate incident.
    # Retained messages on other command topics (e.g. control/cooler/preset/set)
    # are allowed through: they are useful for restoring state at boot.
    _DESTRUCTIVE_CMD_SUFFIXES = (
        "/control/pc_sleep/cmd",
        "/control/pc_hibernate/cmd",
        "/control/pc_restart/cmd",
        "/control/pc_shutdown/cmd",
    )

    def _on_message(self, client, userdata, msg):
        topic   = msg.topic
        payload = msg.payload.decode(errors="replace")

        if msg.retain and any(topic.endswith(sfx) for sfx in self._DESTRUCTIVE_CMD_SUFFIXES):
            log.warning("Discarding retained PC-power message on %s (payload=%r)", topic, payload)
            return

        cb = self._subscriptions.get(topic)
        if cb:
            try:
                cb(payload)
            except Exception:
                log.exception("Error in callback for %s", topic)

    def publish(self, subtopic: str, payload, retain=False):
        if not self.ensure_connected(retry_interval=5.0):
            log.warning("MQTT publish skipped while disconnected: %s", subtopic)
            return False
        topic = f"{config.BASE_TOPIC}/{subtopic}"
        if not isinstance(payload, str):
            payload = json.dumps(payload)
        info = self._client.publish(topic, payload, qos=1, retain=retain)
        if getattr(info, "rc", mqtt.MQTT_ERR_SUCCESS) != mqtt.MQTT_ERR_SUCCESS:
            self.connected = False
            log.warning("MQTT publish failed rc=%s topic=%s", info.rc, topic)
            return False
        return True

    def add_on_connect_callback(self, callback: callable):
        self._connect_callbacks.append(callback)

    def reset_discovery_cache(self):
        self._discovery_sent.clear()

    def ensure_connected(self, retry_interval: float = 15.0) -> bool:
        if self.connected and self._socket_is_connected():
            return True

        now = time.monotonic()
        with self._lock:
            if self.connected and self._socket_is_connected():
                return True
            self.connected = False
            if now - self._last_reconnect_attempt < retry_interval:
                return False
            self._last_reconnect_attempt = now
            try:
                log.warning("MQTT not connected — forcing reconnect")
                self._client.reconnect()
                return True
            except Exception:
                log.exception("MQTT reconnect attempt failed")
                return False

    def subscribe(self, subtopic: str, callback: callable):
        topic = f"{config.BASE_TOPIC}/{subtopic}"
        self._subscriptions[topic] = callback
        if self.connected:
            self._client.subscribe(topic, qos=1)

    # ── HA discovery helpers ────────────────────────────────────────────────

    def _discovery_topic(self, component: str, object_id: str) -> str:
        return f"homeassistant/{component}/{config.DEVICE_ID}/{object_id}/config"

    def _base_payload(self, name: str, object_id: str) -> dict:
        return {
            "name":        name,
            "unique_id":   f"{config.DEVICE_ID}_{object_id}",
            "device":      config.DEVICE_INFO,
            "availability": [{"topic": f"{config.BASE_TOPIC}/status"}],
        }

    def clear_discovery(self, component: str, object_id: str):
        topic = self._discovery_topic(component, object_id)
        self._client.publish(topic, "", qos=1, retain=True)
        self._discovery_sent.discard(topic)

    def register_sensor(
        self,
        object_id: str,
        name: str,
        state_topic_suffix: str,
        *,
        unit: str = None,
        device_class: str = None,
        state_class: str = "measurement",
        icon: str = None,
        value_template: str = None,
    ):
        topic = self._discovery_topic("sensor", object_id)
        if topic in self._discovery_sent:
            return
        payload = self._base_payload(name, object_id)
        payload["state_topic"] = f"{config.BASE_TOPIC}/{state_topic_suffix}"
        if unit:           payload["unit_of_measurement"] = unit
        if device_class:   payload["device_class"]        = device_class
        if state_class is not None:
            payload["state_class"] = state_class
        if icon:           payload["icon"]                = icon
        if value_template: payload["value_template"]      = value_template
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)

    def register_select(
        self,
        object_id: str,
        name: str,
        options: list[str],
        command_topic_suffix: str,
        state_topic_suffix: str,
        icon: str = None,
    ):
        topic = self._discovery_topic("select", object_id)
        if topic in self._discovery_sent:
            return
        payload = self._base_payload(name, object_id)
        payload["options"]       = options
        payload["command_topic"] = f"{config.BASE_TOPIC}/{command_topic_suffix}"
        payload["state_topic"]   = f"{config.BASE_TOPIC}/{state_topic_suffix}"
        if icon: payload["icon"] = icon
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)

    def register_switch(
        self,
        object_id: str,
        name: str,
        command_topic_suffix: str,
        state_topic_suffix: str,
        icon: str = None,
    ):
        topic = self._discovery_topic("switch", object_id)
        if topic in self._discovery_sent:
            return
        payload = self._base_payload(name, object_id)
        payload["command_topic"] = f"{config.BASE_TOPIC}/{command_topic_suffix}"
        payload["state_topic"]   = f"{config.BASE_TOPIC}/{state_topic_suffix}"
        if icon: payload["icon"] = icon
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)

    def register_button(
        self,
        object_id: str,
        name: str,
        command_topic_suffix: str,
        icon: str = None,
    ):
        topic = self._discovery_topic("button", object_id)
        if topic in self._discovery_sent:
            return
        payload = self._base_payload(name, object_id)
        payload["command_topic"] = f"{config.BASE_TOPIC}/{command_topic_suffix}"
        payload["payload_press"] = "PRESS"
        if icon: payload["icon"] = icon
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)

    def register_number(
        self,
        object_id: str,
        name: str,
        command_topic_suffix: str,
        state_topic_suffix: str,
        min_val: float,
        max_val: float,
        step: float = 1,
        unit: str = None,
        icon: str = None,
    ):
        topic = self._discovery_topic("number", object_id)
        if topic in self._discovery_sent:
            return
        payload = self._base_payload(name, object_id)
        payload["command_topic"] = f"{config.BASE_TOPIC}/{command_topic_suffix}"
        payload["state_topic"]   = f"{config.BASE_TOPIC}/{state_topic_suffix}"
        payload["min"]  = min_val
        payload["max"]  = max_val
        payload["step"] = step
        if unit: payload["unit_of_measurement"] = unit
        if icon: payload["icon"] = icon
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)

    def register_fan(
        self,
        object_id: str,
        name: str,
        command_topic_suffix: str,
        state_topic_suffix: str,
        percentage_command_topic_suffix: str,
        percentage_state_topic_suffix: str,
        preset_mode_command_topic_suffix: str,
        preset_mode_state_topic_suffix: str,
        preset_modes: list[str],
        icon: str = None,
    ):
        topic = self._discovery_topic("fan", object_id)
        if topic in self._discovery_sent:
            return
        b = config.BASE_TOPIC
        payload = self._base_payload(name, object_id)
        payload["command_topic"]                   = f"{b}/{command_topic_suffix}"
        payload["state_topic"]                     = f"{b}/{state_topic_suffix}"
        payload["percentage_command_topic"]        = f"{b}/{percentage_command_topic_suffix}"
        payload["percentage_state_topic"]          = f"{b}/{percentage_state_topic_suffix}"
        payload["preset_mode_command_topic"]       = f"{b}/{preset_mode_command_topic_suffix}"
        payload["preset_mode_state_topic"]         = f"{b}/{preset_mode_state_topic_suffix}"
        payload["preset_modes"]                    = preset_modes
        payload["speed_range_min"]                 = 1
        payload["speed_range_max"]                 = 100
        if icon: payload["icon"] = icon
        self._client.publish(topic, json.dumps(payload), qos=1, retain=True)
        self._discovery_sent.add(topic)
