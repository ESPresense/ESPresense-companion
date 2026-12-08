# Device sensor aggregation and Home Assistant discovery

Status: proposal for review. This PR changes documentation only.

## Purpose and scope

Companion should expose one set of sensor readings for each physical BLE device, even when several ESPresense nodes receive it. For a Govee H5105 this means temperature, relative humidity, and battery entities grouped under one Home Assistant device, together with its Companion tracker when tracking is enabled. Two physical Govees remain two devices.

Firmware support is provided by [ESPresense PR 2695](https://github.com/ESPresense/ESPresense/pull/2695). The Companion implementation should consume the generic firmware fields rather than require a Govee-specific ingestion path.

## Current behavior

[DeviceMessage](../src/Models/DeviceMessage.cs) reads presence measurements but does not retain `temp`, `rh`, or `batt`. [DeviceTracker](../src/Services/DeviceTracker.cs) groups incoming messages by device ID and receiver, and currently gates device processing on the receiver having a configured location.

[AutoDiscovery](../src/Models/AutoDiscovery.cs) creates a tracker with entity `unique_id = espresense-companion-{deviceId}` and device `identifiers = ["espresense-{deviceId}"]`. Its discovery topic, unique ID, and device identifier must remain compatible. Discovery restoration currently subscribes specifically to tracker configs; sensor restoration and deletion need explicit support.

## Proposed identity and grouping contract

There are three separate identities:

| Identity | H5105 example | Purpose |
| --- | --- | --- |
| Companion device ID | `name:gvh5105_1128` | Groups incoming reports across receivers |
| HA device identifier | `espresense-name:gvh5105_1128` | Groups tracker and sensor entities into one registry device |
| HA entity unique ID | `espresense-companion-name:gvh5105_1128-temperature` | Identifies the temperature entity independently of humidity, battery, and tracker |

All entities for this Govee MUST publish the same `device.identifiers` array. Each entity MUST have a distinct, deterministic `unique_id`. Receiver node IDs, RSSI, room assignment, and display names MUST NOT affect either identity. Equal display names do not merge devices.

Keep the existing tracker's unique ID unchanged. Add suffixes `-temperature`, `-humidity`, and `-battery` only for new entities. Generate discovery topic object IDs with the existing topic-safe convention and test collisions; do not put a raw device ID containing a colon in a discovery object ID. A collision must be resolved deterministically without changing existing tracker discovery topics.

A friendly-name change updates labels, not IDs. A firmware fingerprint change or configured ID alias is an identity migration, not a rename: preserve continuity only with an explicit mapping and retained-topic cleanup. Never infer equivalence from a model name or the four-character name suffix.

Use a common device metadata builder for tracker and sensors so their names, identifiers, manufacturer, and model cannot conflict. Report `Govee` / `H5105` only when reliably identified; do not represent Companion's software version as the Govee's firmware version. Keep `origin.name = ESPresense Companion` for discovery ownership.

## Discovery format and existing devices

Use the existing single-component discovery format for this first implementation: one retained config per sensor under the configured discovery prefix, with a shared device identifier. One HA registry device does not require one MQTT discovery message. This avoids moving the existing tracker into a different discovery format.

HA also supports a single `device` discovery payload containing multiple components and recommends it for devices with multiple components. Adopting that format is a separate migration decision: it must preserve existing tracker and sensor entity identities, remove superseded retained configs, and define restart and downgrade behavior before changing formats. See [MQTT discovery formats](https://www.home-assistant.io/integrations/mqtt/#discovery-messages).

Grouping decision: create one Companion-owned HA device per physical Govee. Its temperature, humidity, battery, and optional Companion tracker share that device. Do not join a device created by HA's native Govee integration or publish native integration identifiers or Bluetooth connections to force such a join. If both integrations are enabled, their devices and entities remain separate; cross-integration grouping is outside this feature.

Do not attach the Govee to whichever ESPresense receiver currently hears it. No receiver-specific `identifiers`, `via_device`, or child-device relationship is appropriate for a multi-receiver sensor.

## Ingestion and aggregation

Add nullable numeric fields for `temp` (Celsius), `rh` (percent), and `batt` (percent) to the input model. Distinguish an absent field from zero. Reject nonfinite numbers, humidity outside 0–100, and battery outside 0–100; temperature range validation belongs to the decoder unless a particular model requires a documented constraint.

For each device and field, store the latest valid value, reception time, and source node. Process valid sensor fields before location eligibility checks: a receiver without map coordinates can still deliver useful sensor data. Sensor ingestion must not create location scenarios or turn tracking on.

Use serialized ingestion order as the tie-breaker. Do not average receiver copies, weight by RSSI, or require a fixed preferred receiver. A missing or invalid field does not overwrite or refresh another field. A valid identical value refreshes its own freshness deadline.

The current firmware does not supply a sensor sample timestamp or sequence number. Thus “latest” means most recently received valid field, not provably newest physical measurement. A receiver may repeat a cached value; this proposal cannot guarantee actual sample age or reject every out-of-order radio observation. Document that limitation rather than inventing sample timestamps.

Retained inbound device reports may seed diagnostics but must not make an entity available after restart. Propagate the MQTT retained flag to the aggregation boundary if necessary. Fresh live traffic is required to establish availability.

## Enrollment and freshness

Propose an explicit per-device `sensors: true` opt-in, default false, independent of location tracking. A sensor-only device must not require an anchor, configured receiver coordinates, or a tracked location. Existing exclusion rules remain authoritative. Do not auto-enroll every nearby advertising sensor.

Propose a per-device `sensor_timeout_secs`, default 300, positive and independent of presence timeout. Expiry is per field. A live packet containing only battery must not keep an old temperature available. Disabling tracking removes only the tracker; disabling sensors removes only sensor entities.

Discover each supported field when first observed with a valid value, including zero. A field missing in a later packet or temporarily stale remains configured but unavailable. An explicit enrollment change or device deletion removes its discovery.

The config schema and interaction with existing device selection rules must be reviewed before implementation; these names describe proposed settings, not settings supported by this documentation PR.

## MQTT publication and availability

Proposed new field state topic:

`espresense/companion/{deviceId}/sensors/{field}`

Here `field` is `temperature`, `humidity`, or `battery`. Publish a scalar numeric value. Publish changed values promptly. Republish unchanged, still-fresh values every min(30, sensor_timeout_secs / 2) seconds; an expiry or recovery transition publishes immediately. Keep presence state and attributes wire formats unchanged. Sensor changes must publish even when the device has not moved.

Use a retained per-field availability topic:

`espresense/companion/{deviceId}/sensors/{field}/availability`

Publish `online` only while that field is fresh; otherwise `offline`. Each sensor's discovery combines this topic with `espresense/companion/status` using `availability_mode: all`. Losing one receiver does not make a field unavailable if another receiver still supplies it.

Publish field values without retain, avoiding old retained values being presented as new on HA restart. Use `expire_after` equal to the configured field timeout as an additional HA-side safeguard; heartbeat publication prevents unchanged fresh values expiring. Reconnect or HA birth handling republishes discovery and only still-fresh values. Before advertising Companion as online after its own restart, reset owned field availability to offline and await live reports. Do not persist freshness merely by republishing old state.

For options and freshness behavior, see [MQTT sensor configuration](https://www.home-assistant.io/integrations/sensor.mqtt/).

| Field | Name | Device class | Unit | State class | Entity category |
| --- | --- | --- | --- | --- | --- |
| temperature | Temperature | temperature | °C | measurement | unset |
| humidity | Humidity | humidity | % | measurement | unset |
| battery | Battery | battery | % | measurement | diagnostic |

Use descriptive entity names within the device and let HA handle display units. Do not force the user's entity IDs. Receiver IDs and reception timestamps may be exposed as Companion diagnostics; avoid frequently changing HA attributes that generate unnecessary recorder writes.

## Ownership and lifecycle

Respect the configured discovery prefix, MQTT read-only mode, and existing instance ownership rules. Discovery must be retryable after a failed enqueue and recover on reconnect. Do not mark a config successfully sent until publication succeeds.

Track owned discovery by component and discovery ID, not discovery ID alone. Extend restoration/routing to sensors without treating every foreign sensor config as a Companion device. Validate origin and owned state-topic shape before accepting a retained discovery record.

On sensor disable, exclusion, ID migration, or explicit device deletion, clear owned retained sensor configs and availability plus any legacy retained sensor values. Clear tracker discovery only when tracker policy also requires it. Expiry alone never deletes a config. Restart restoration must not resurrect excluded or explicitly deleted devices. Do not modify discovery owned by firmware, native Govee, or another publisher.

## Required acceptance tests

1. Three nodes reporting `name:gvh5105_1128` yield one device and exactly three sensor entities; a tracker, when enabled, belongs to that same HA registry device.
2. `name:gvh5105_3d93` remains a second registry device. Same model, friendly name, or receiving node cannot merge it.
3. Sensor-only enrollment works without location tracking or mapped receiver coordinates; no tracker is created implicitly.
4. Zero, partial payloads, invalid numbers, unchanged values, duplicate receiver reports, and retained replay obey the field and freshness rules.
5. Receiver handover and node loss preserve device/entity IDs; per-field expiry and Companion disconnect make the correct entities unavailable; live recovery restores them.
6. Stationary devices publish sensor changes. Battery-only reports cannot refresh temperature or humidity.
7. Freshness survives HA restart correctly; Companion restart does not revive stale readings. Reconnect, failed publication, read-only mode, and custom discovery prefix are covered.
8. Sensor disable, tracker disable, exclusion, deletion, and alias migration clean up exactly the owned topics without resurrecting entities.
9. Discovery payload snapshots prove shared device identifiers and distinct entity unique IDs. Topic sanitization collisions have explicit tests.
10. An HA MQTT integration acceptance test starts with an existing Companion tracker, adds the sensors, and confirms one registry device with unchanged tracker entity identity. Restart and cleanup preserve that result. With native Govee discovery also present, Companion's entities remain grouped on their own device and the native device is unchanged.

## Implementation boundary and review decisions

A follow-up implementation should separate aggregation, sensor publication, and discovery generation from the locator pipeline, then add focused tests around each boundary. This PR includes no runtime changes, config schema changes, MQTT publications, or HA registry mutations.

Before implementation, settle enrollment defaults and freshness timeout. The first increment groups Companion-owned entities on one device per Govee and uses per-component discovery with the existing Companion device identifier. Native Govee registry joining is out of scope. Bundled device discovery requires a separate migration contract.
