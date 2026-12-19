# BLE devices in Home Assistant

Companion publishes a device tracker and any available temperature, humidity and battery readings on one Home Assistant device. Existing tracking rules select the devices. A device that reports only its battery gets just a battery sensor alongside its tracker.

## Selecting devices

A normal entry in `config.yaml` is enough.

```yaml
devices:
  - id: name:gvh5105_1128
    name: Upstairs Govee
```

Literal IDs, names and wildcard rules work the same way for sensors as for tracking. For example, `- name: "GVH5105_*"` selects all matching thermometers. A valid saved anchor also qualifies a device. Excluded devices and retired IDs do not publish sensors.

Each field expires independently after 300 seconds by default. Set a positive `sensor_timeout_secs` on a device rule to change that interval. The matching rule follows tracking priority (literal ID, literal name, ID pattern, name pattern). Sensor expiry is independent of the location timeout.

## Readings

For example, a receiver publishes this report on `espresense/devices/name:gvh5105_1128/kitchen`.

```json
{"name":"GVH5105_1128","rssi":-79,"distance":1.2,"temp":21.6,"rh":47.5,"batt":100}
```

| Report field | Sensor | MQTT field | Unit | Valid values |
| --- | --- | --- | --- | --- |
| `temp` | Temperature | `temperature` | °C | Finite number |
| `rh` | Humidity | `humidity` | % | 0–100 |
| `batt` | Battery | `battery` | % | 0–100 |

Discover each sensor on its first valid live reading, including zero. The last valid report received for a field wins across all receivers, regardless of signal strength or movement. A receiver without map coordinates can supply readings even though it cannot contribute a position.

An identical value refreshes its field. Missing, invalid and replayed retained values leave both the reading and its deadline unchanged. A battery update alone cannot keep temperature available. Companion diagnostics expose each field's value, reception time, receiver and availability. Reception time measures when Companion heard the report, which can contain a cached measurement.

## Discovery and identity

Publish one retained discovery config per entity under `{prefix}/{component}/{discoveryId}/config`, where the default prefix is `homeassistant` and the component is `device_tracker` or `sensor`. Preserve the tracker's discovery topic and unique ID. For the example above, the tracker uses `espresense-companion-name:gvh5105_1128`. Each sensor appends its MQTT field to that unique ID with a hyphen.

All four configs share the same device identifier and metadata. Changing receivers, room or friendly name preserves identity. Different device IDs stay separate, even for identical models or friendly names. Companion devices also remain separate from the native Govee integration.

For example, the temperature discovery config contains the following fields.

```json
{
  "name": "Temperature",
  "unique_id": "espresense-companion-name:gvh5105_1128-temperature",
  "state_topic": "espresense/companion/name:gvh5105_1128/sensors/temperature",
  "device_class": "temperature",
  "unit_of_measurement": "°C",
  "state_class": "measurement",
  "expire_after": 300,
  "availability": [
    {"topic": "espresense/companion/status"},
    {"topic": "espresense/companion/name:gvh5105_1128/sensors/temperature/availability"}
  ],
  "availability_mode": "all",
  "device": {
    "identifiers": ["espresense-name:gvh5105_1128"],
    "name": "Upstairs Govee",
    "manufacturer": "Govee",
    "model": "H5105"
  },
  "origin": {"name": "ESPresense Companion"}
}
```

Humidity and battery use their respective device classes and units. Battery has `entity_category: diagnostic`.

## State and availability

| Topic | Example payload | Retained |
| --- | --- | --- |
| `espresense/companion/{id}` | Room name, floor name or `not_home` | Yes |
| `espresense/companion/{id}/sensors/temperature` | `21.6` | No |
| `espresense/companion/{id}/sensors/humidity` | `47.5` | No |
| `espresense/companion/{id}/sensors/battery` | `100` | No |
| `espresense/companion/{id}/sensors/{field}/availability` | `online` or `offline` | Yes |

A sensor is available while Companion is online and the field is fresh. Publish changes promptly and repeat fresh values every 30 seconds or half the field timeout, whichever is shorter. Expiry marks only that field offline and keeps its discovery config. A fresh report restores it.

After restart, restored sensors start offline until a live report arrives. On reconnect or Home Assistant's `online` message at `homeassistant/status`, republish discovery and still-fresh readings. Republishing never extends a deadline. Read-only instances do not publish.

Removing a device from tracking, excluding it, deleting it or retiring its ID clears its owned sensor discovery and retained sensor topics. Clearing one sensor's discovery leaves the tracker and other fields intact. Leave other integrations' discovery and Companion's own diagnostic sensors alone.
