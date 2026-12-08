# Home Assistant integration

Companion exposes BLE devices to Home Assistant through MQTT discovery. Each physical device has one Companion-owned Home Assistant device, containing its temperature, humidity, battery, and tracker entities as enabled. Reports received by different ESPresense nodes update the same device.

Companion runs as a Home Assistant add-on or a standalone container. The add-on obtains broker settings from Supervisor when no broker is configured. Entity discovery and state use MQTT.

## MQTT connection

A nonempty `mqtt.host` selects the configured broker. Otherwise, use `SUPERVISOR_TOKEN` to request `http://supervisor/services/mqtt` with bearer authentication. A missing token, unavailable service, or failed lookup leaves no usable broker configuration. Report the configuration error and retry connection initialization.

Cache successful Supervisor broker settings. An empty returned host means `localhost`; an unparsable port remains unspecified. Apply the user's `client_id`, `read_only`, and `discovery_topic` to the Supervisor settings.

| Setting | Meaning |
| --- | --- |
| `host`, `port` | Broker address and optional port |
| `username`, `password` | Broker credentials |
| `ssl` | Enable or disable TLS |
| `ca_cert_path` | Broker CA certificate; hostname validation still applies |
| `insecure` | Disable certificate validation when no explicit CA is supplied |
| `client_id` | MQTT client ID; default `espresense-companion` |
| `discovery_topic` | Discovery prefix; default `homeassistant` |
| `read_only` | Subscribe and process messages without publishing; default false |

Use MQTT 3.1.1, a clean session, and a 30-second keepalive. TLS validates with the configured CA or system trust unless `insecure` disables validation. Exclude the broker password from REST and MCP configuration responses.

Reconnect when connection settings change. Restore subscriptions on connection; a failed subscription or initial availability publish fails setup and is retried. Changing the discovery prefix does not clear retained messages under the previous prefix.

## MQTT topics

The application root is `espresense`, independently of the discovery prefix. Device IDs are MQTT topic segments and may contain colons. Discovery object IDs contain only topic-safe characters.

| Topic | Payload and retention |
| --- | --- |
| `{prefix}/device_tracker/{discoveryId}/config` | Retained tracker discovery JSON |
| `{prefix}/sensor/{discoveryId}/config` | Retained sensor discovery JSON |
| `espresense/companion/{id}` | Retained tracker room/floor name or `not_home` |
| `espresense/companion/{id}/attributes` | Retained position attributes |
| `espresense/companion/{id}/sensors/{field}` | Non-retained numeric field value |
| `espresense/companion/{id}/sensors/{field}/availability` | Retained `online` or `offline` |
| `espresense/companion/status` | Retained Companion availability |
| `espresense/companion/lease/{lease}` | Retained lease coordination |

Sensor field names are `temperature`, `humidity`, and `battery`.

Subscribe to device reports on `espresense/devices/+/+`, device settings on `espresense/settings/+/config`, node messages on `espresense/rooms/+/+`, broadcast commands on `espresense/rooms/*/+/set`, Companion attributes, leases, and owned tracker/sensor discovery. The `*` in the broadcast node segment is literal, not an MQTT wildcard.

Discovery uses `{prefix}/{component}/{discoveryId}/config`, without the optional HA discovery node segment. Use a separate retained config for each entity. The entity configs share a device identifier; they do not need a bundled discovery message to appear on one HA device.

## Device identity and grouping

For the Govee named `GVH5105_1128`:

| Identity | Value |
| --- | --- |
| Companion device ID | `name:gvh5105_1128` |
| HA device identifier | `espresense-name:gvh5105_1128` |
| Tracker entity unique ID | `espresense-companion-name:gvh5105_1128` |
| Temperature entity unique ID | `espresense-companion-name:gvh5105_1128-temperature` |
| Humidity entity unique ID | `espresense-companion-name:gvh5105_1128-humidity` |
| Battery entity unique ID | `espresense-companion-name:gvh5105_1128-battery` |

All entities for this Govee use the same `device.identifiers`. Each entity has its own `unique_id`. Preserve the tracker's unique ID and discovery topic when adding sensors.

Receiver node, RSSI, room assignment, and friendly name do not affect identity. Two Govees remain two devices even when their model, room, or friendly name matches. Companion's device identity is independent of the native Govee integration's identity; enabling both integrations leaves their devices separate.

Use the tracker discovery ID supplied by restoration, or derive it from `espresense-{id}` using the existing `ToSnakeCase()` convention. Derive distinct sensor discovery IDs deterministically. Detect sanitization collisions without changing established tracker discovery topics.

A friendly-name change updates discovery labels without changing entity or device IDs. A configured ID alias changes the reporting identity: remove discovery and retained state for retired IDs when they are no longer claimed. An alias change does not promise continuity of HA entity registry IDs. Never infer device equivalence from a model name or four-character name suffix.

## Device metadata and discovery

Use one metadata record across the device's tracker and sensors. Its `name` is the configured or advertised friendly name, falling back to the device ID. For a reliably identified Govee H5105, use manufacturer `Govee` and model `H5105`. Do not publish Companion's version as the Govee's firmware version.

Tracker-only devices without physical-device metadata use manufacturer `ESPresense`, model `Companion`, and compatibility `sw_version: "1.0.0"`. Discovery ownership is `origin.name: "ESPresense Companion"`.

A temperature config published at `{prefix}/sensor/{temperatureDiscoveryId}/config` is:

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
    "name": "GVH5105_1128",
    "manufacturer": "Govee",
    "model": "H5105"
  },
  "origin": {"name": "ESPresense Companion"}
}
```

For the same Govee, the tracker config is:

```json
{
  "name": "GVH5105_1128",
  "unique_id": "espresense-companion-name:gvh5105_1128",
  "state_topic": "espresense/companion/name:gvh5105_1128",
  "json_attributes_topic": "espresense/companion/name:gvh5105_1128/attributes",
  "availability_topic": "espresense/companion/status",
  "source_type": "bluetooth",
  "device": {
    "identifiers": ["espresense-name:gvh5105_1128"],
    "name": "GVH5105_1128",
    "manufacturer": "Govee",
    "model": "H5105"
  },
  "origin": {"name": "ESPresense Companion"}
}
```

| Sensor | Name | Device class | Unit | State class | Entity category |
| --- | --- | --- | --- | --- | --- |
| temperature | Temperature | temperature | °C | measurement | unset |
| humidity | Humidity | humidity | % | measurement | unset |
| battery | Battery | battery | % | measurement | diagnostic |

Use HA display-unit conversion and user entity naming. Publish receiver IDs and reception timestamps as Companion diagnostics rather than frequently changing HA entity attributes.

## Enrollment and tracking

Location tracking follows `devices` and `exclude_devices` rules. Match IDs and names case-insensitively. Ordinary rule evaluation checks exclusions first, then literal ID, literal name, ID glob, and name glob. A literal ID entry can supply a friendly name.

A valid persisted anchor enables tracking through the anchor path before ordinary rule evaluation. Discovery restoration checks exclusions before constructing a device. Device reports used for locating require a receiver with configured map coordinates. Group location measurements by device ID, then by receiving node.

Enable sensors with per-device `sensors: true`, default false. Sensor enrollment is independent of location tracking and requires neither an anchor nor mapped receiver coordinates. Sensor ingestion does not turn tracking on or create location scenarios. Apply exclusion rules to sensor enrollment.

Disabling location tracking removes the tracker entity and leaves enrolled sensors intact. Disabling sensors removes sensor entities and leaves an eligible tracker intact. An enrolled sensor field is discovered when its first valid value arrives, including zero. Missing fields and temporary expiry do not delete discovery.

## Sensor reports and aggregation

A node publishes the following on `espresense/devices/name:gvh5105_1128/{nodeId}`:

```json
{"id":"name:gvh5105_1128","name":"GVH5105_1128","rssi":-79,"distance":1.2,"temp":21.6,"rh":47.5,"batt":100}
```

Consume the generic firmware fields `temp` in Celsius, `rh` in percent, and `batt` in percent. Each is optional; absence is distinct from zero. Reject nonfinite values and humidity or battery outside 0–100. Model-specific temperature validation belongs to the firmware decoder.

For each device and field, keep the latest valid value, reception time, and source receiver. Serialized ingestion order breaks ties. Do not average receiver copies or select by RSSI. Reports from any receiver can update the same field, including receivers without map coordinates.

A missing or invalid field neither replaces its value nor refreshes its deadline. A valid identical value refreshes its own deadline. Battery-only reports do not keep an old temperature available.

“Latest” means most recently received valid field. Firmware reports do not provide a sensor sample timestamp or sequence number, and a receiver can repeat a cached value. Reception freshness therefore does not establish the age of the physical measurement.

A retained inbound report does not make a sensor available after restart. Require live reports to establish freshness; preserve the inbound MQTT retained flag through ingestion.

## Sensor state and freshness

Per-device `sensor_timeout_secs` is positive, defaults to 300, and is independent of presence timeout. Expiry applies to each field separately.

For the report above, publish numeric payloads `21.6`, `47.5`, and `100` to the respective field state topics. Publish changed values promptly even when the device has not moved. Republish an unchanged, still-fresh value every `min(30, sensor_timeout_secs / 2)` seconds.

Field state is non-retained. Field availability is retained: publish `online` while the field is fresh and `offline` when it expires. Publish expiry and recovery transitions immediately. The corresponding discovery combines field availability and Companion availability with `availability_mode: all`, and sets `expire_after` to the field timeout. Loss of one receiver does not make a field unavailable while another still reports it.

On Companion startup, mark owned field availability offline before publishing Companion online. Wait for live reports. On MQTT reconnect or HA birth, republish discovery and only still-fresh sensor values. Listen for HA's online birth message on `homeassistant/status`; its topic is independent of the discovery prefix. Republishing a cached value must not advance its reception deadline.

## Tracker state and position attributes

The tracker state is the resolved room name, otherwise floor name, otherwise `not_home`. Use names rather than room or floor IDs. Publish state retained when it changes from the last successful publication.

Receiver readings and locator scenarios use `timeout`, default 30 seconds, to determine freshness. Re-evaluate idle tracked devices when their last calculation is older than the device timeout. `away_timeout` does not add a separate away delay.

An anchor fixes position, not presence: an anchored device is present while at least one receiver reading is fresh. An absent anchored device reports `not_home` and can still report its anchor coordinates.

Attributes are retained independently from state. Publish attributes when there is a location and it changes, the state changes, or a previous attributes publication failed. With no selected scenario, publish `not_home` without new position attributes; this does not clear retained attributes.

A located device's attributes can be:

```json
{
  "source_type": "espresense",
  "x": 4.3,
  "y": 5.7,
  "z": 1.9,
  "confidence": 87,
  "fixes": 4,
  "best_scenario": "First Floor",
  "last_seen": "2026-12-08T12:00:00Z"
}
```

The attributes' `source_type` is `espresense`; discovery's is `bluetooth`. Anchors use confidence 100 and `best_scenario: "Anchored"` without a `fixes` value.

`gps.report` defaults false. When enabled, convert local coordinates using the configured GPS origin and rotation, and add configured elevation to local Z. Include `latitude`, `longitude`, and `elevation`.

Preserve MQTT attribute serialization: null and default-valued non-nullable values are omitted, so zero coordinates can be absent. Nullable values follow nullable default semantics. State and attributes retry independently; advance successful-publication bookkeeping only after the publish succeeds.

## Discovery publication and recovery

Publish retained configs for enabled entities under the configured discovery prefix. Keep discovery publication independent of movement. Retry a failed config publication, and allow rediscovery after reconnect, name changes, disable/re-enable, and HA birth. Mark a config sent only after successful publication.

Restore Companion-owned trackers and enrolled sensors from retained configs. Recognize ownership by `origin.name` and validate the component and state-topic shape. Key owned discovery by component and discovery ID. Foreign publishers' messages do not create Companion devices.

Tracker restoration preserves the discovery ID and name, ignores `node:` devices and excluded devices, and queues normal eligibility evaluation. Retained attributes restore `last_seen` only when the corresponding in-memory device exists and its last seen is unset.

An empty discovery payload deletes that entity's registration. An external tracker discovery clear removes the matching in-memory tracker device and notifies clients; it does not create a permanent exclusion or perform full retained-topic cleanup. Distinguish self-published deletion echoes from external clears. Tracker untrack clears have a five-minute in-memory echo guard. Sensor clears affect the sensor enrollment rather than deleting an otherwise tracked device.

## Deletion and retention

Explicit or bulk device deletion clears owned discovery, retained tracker state and attributes, field availability, and any retained field state. Notify clients of removal and log cleanup failures. A device can be observed again unless eligibility policy prevents it.

On sensor disable, exclusion, or retirement of an ID, clear its owned sensor configs and retained availability. Remove tracker discovery when tracker eligibility also ends. Expiry alone leaves discovery registered and marks affected fields unavailable. Do not delete messages owned by firmware or other integrations.

Wait 30 seconds for restoration before the first inactive-device cleanup, then check every ten minutes. `device_retention` defaults to 30 days. Remove devices whose last seen predates that retention window. A restored device without a last seen receives a provisional timestamp persisted to retained attributes before accepting the stamp in memory; the stamp can contain only `last_seen`. Repeated restarts must not keep an unseen device forever.

Alias changes retire old IDs only when they are no longer claimed. Remove their discovery and retained Companion state. Restoration must not resurrect excluded or retired IDs.

## Availability and multiple instances

A publishing connection sets retained `espresense/companion/status = online` and registers a retained `offline` last will. Host shutdown drops the MQTT connection so the broker emits the will. An out-of-range device reports `not_home`; Companion's disconnection makes its entities unavailable.

Location reporting runs while holding the shared `locating` lease. Leases last 120 seconds and renew every 30 seconds. Discovery and cleanup are not implicitly fenced by that locator loop. Sensor publishers must coordinate ownership so competing instances do not publish conflicting values, availability, or deletes.

The application topic root, Companion availability, and device/entity identifiers have no instance namespace. Different MQTT client IDs prevent client-session collisions but do not isolate two publishing instances' HA entities.

## Read only operation

`mqtt.read_only: true` connects, subscribes, and processes incoming messages without publishing anything: discovery, deletions, state, availability, settings, commands, and leases are all suppressed. Log attempted publication. For compatibility, a case-insensitive client-ID substring `read` also enables read-only operation and emits a deprecation warning.

A read-only connection neither publishes online status nor registers an offline will. It cannot mark the publishing Companion unavailable. A logged read-only publish attempt can return success to application callers; that success does not mean a broker message was written.

## Add on ingress and browser access

Serve the prebuilt UI, controller APIs, WebSocket endpoint, health endpoint, Swagger, and MCP endpoint through the application. Build API and WebSocket URLs relative to the app base so HA ingress prefixes work. Rebase relative assets and the UI runtime base for deep links when ingress strips its prefix before proxying.

Content-hashed assets use long-lived public caching. The shell, version file, and other UI content require revalidation with ETags so an add-on update loads the matching assets.

The add-on ingress proxy supplies its access boundary. The application does not map HA users or apply HA authentication middleware to direct container/API access.

Stable and beta add-on manifests live in [ESPresense/hassio-addons](https://github.com/ESPresense/hassio-addons); release channels and notifications are defined in [BUILDING.md](../BUILDING.md#release-channels-and-image-tags).

## Verification

Verify the MQTT contract and Home Assistant registry together:

- Several receivers reporting one Govee produce one HA device with three sensor entities and its optional tracker. A second Govee produces a second device. Native Govee integration registrations remain separate.
- Adding sensors preserves the existing tracker entity identity. Receiver handover, room changes, and friendly-name changes do not change IDs.
- Sensor-only enrollment works without location tracking or mapped receivers. Disabling sensors and disabling tracking remove only their own entities.
- Zero, missing, invalid, duplicate, unchanged, and retained reports obey field validation and freshness. Battery-only messages cannot refresh temperature.
- Unchanged fresh values survive HA expiry through bounded publication. Field expiry, receiver loss, Companion disconnect, startup, reconnect, and HA restart produce the specified availability.
- Discovery retries, prefix changes, read-only mode, exclusions, aliases, external clears, deletion echoes, and inactive-device cleanup preserve identity and affect only owned topics.
- Position state and attributes preserve room/floor naming, anchor presence, GPS behavior, omission rules, retained-state behavior, and independent publish retries.
- Supervisor broker lookup, TLS validation, read-only connections, lease ownership, and ingress deep links retain their connection and access behavior.

Wire-format coverage is in [DevicePublishContractTests](../tests/ESPresense.Companion.Tests/Services/DevicePublishContractTests.cs), [DeviceStatePublisherTests](../tests/ESPresense.Companion.Tests/Services/DeviceStatePublisherTests.cs), [DeviceTrackerTests](../tests/ESPresense.Companion.Tests/DeviceTrackerTests.cs), [MqttConnectionTests](../tests/ESPresense.Companion.Tests/Services/MqttConnectionTests.cs), and [SpaIndexTests](../tests/ESPresense.Companion.Tests/Utils/SpaIndexTests.cs).
