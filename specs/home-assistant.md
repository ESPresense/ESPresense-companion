# Home Assistant integration

This document records Companion's current Home Assistant integration and the proposed extension for BLE sensor aggregation and discovery. **Current behavior** describes the implementation at base commit `990c3514`; **Proposed sensor extension** is a design for review, not functionality shipped by this documentation PR.

## Current behavior

### Integration boundaries and deployment

Companion runs as a Home Assistant add-on or a standalone container. It publishes room presence through MQTT discovery and MQTT tracker state; it does not use HA Core REST or WebSocket APIs to create entities or write their states. The separate Supervisor HTTP request described below obtains MQTT connection settings, not HA entity state.

The stable and beta add-ons are maintained in [ESPresense/hassio-addons](https://github.com/ESPresense/hassio-addons). In this repository, stable release images use version and `latest` tags, beta images use prerelease and `beta` tags, main builds use edge tags, and PR images use PR tags. Publishing a release notifies the add-on repository. See [BUILDING.md](../BUILDING.md#release-channels-and-image-tags) for the channel contract. Add-on manifest permissions, ingress exposure, and installation policy belong to that repository rather than this application's discovery implementation.

### MQTT configuration and Supervisor lookup

[ConfigMqtt](../src/Models/Config.cs), [MqttCoordinator](../src/Services/MqttCoordinator.cs), [SupervisorConfigLoader](../src/Services/SupervisorConfigLoader.cs), and [MQTT transport options](../src/Extensions/MqttClientOptionsBuilderExtensions.cs) implement the connection:

- A nonempty `mqtt.host` uses the user's broker settings directly: optional port, username/password, SSL, CA certificate, client ID, read-only flag, and discovery prefix.
- Without a host, Companion uses `SUPERVISOR_TOKEN` as a bearer token to request `http://supervisor/services/mqtt`. No token, unavailable MQTT service, or failed lookup leaves no effective broker configuration; connection initialization reports that no MQTT server is configured.
- Supervisor host, port, credentials, and SSL settings are cached on a successful lookup. Empty returned host becomes `localhost`; an unparsable port stays unspecified. The user's `client_id`, `read_only`, and `discovery_topic` override the corresponding defaults on a clone of the cached broker configuration.
- Default client ID is `espresense-companion`; default discovery prefix is `homeassistant`. The prefix is independent of the fixed `espresense` application topic root.
- The client uses MQTT 3.1.1, a clean session, and a 30-second keepalive. TLS uses system trust by default, an explicit `ca_cert_path` when supplied, or disabled certificate validation with `insecure: true` when no explicit CA takes precedence. CA validation retains hostname checks.
- Broker password is excluded from the application's REST/MCP JSON configuration output. Supervisor response parsing uses the configured Newtonsoft-compatible Flurl serializer, including numeric port coercion.

Changes to connection settings trigger replacement/reconnection; changing the discovery prefix does not clear retained discovery under the old prefix. Reconnect restores subscriptions and publishes availability for a publishing client. Subscriptions or initial status publication failing makes setup fail and retry rather than declaring the session usable.

### MQTT topics and subscriptions

[MqttTopics](../src/Services/Mqtt/MqttTopics.cs) and [MqttTopicRouter](../src/Services/Mqtt/MqttTopicRouter.cs) define these current contracts:

| Topic or subscription | Direction | Current role |
| --- | --- | --- |
| `{discovery_prefix}/device_tracker/{discoveryId}/config` | publish retained; subscribe with `+` ID | Tracker discovery and restoration |
| `espresense/companion/{deviceId}` | publish retained | Tracker room/floor/away state |
| `espresense/companion/{deviceId}/attributes` | publish retained; subscribe | Position attributes and last-seen restoration |
| `espresense/companion/status` | publish retained and retained will | Shared Companion availability |
| `espresense/devices/+/+` | subscribe | Device reports, grouped by device and receiver |
| `espresense/settings/+/config` | subscribe | Device settings, names, aliases, and anchors |
| `espresense/rooms/+/+` | subscribe | Node settings, status, telemetry, update errors |
| `espresense/rooms/*/+/set` | subscribe | Broadcast node setting commands; `*` is literal |
| `espresense/companion/lease/+` | subscribe | Companion lease coordination |

Node control and settings publishing are application MQTT contracts, not HA sensor discovery. The HA-facing output currently contains only tracker discovery, not node sensors, firmware update entities, temperature, humidity, or battery entities.

Discovery routing recognizes exactly four topic segments for the configured prefix and `device_tracker` component; the optional extra node segment of HA discovery is not supported here. Sensor and bundled `device` discovery are not restored. There is no `homeassistant/status` birth subscription or HA-birth-driven rediscovery handler.

### Tracking eligibility and receiver aggregation

[DeviceTracker](../src/Services/DeviceTracker.cs) groups received reports by device ID, with receiver-specific measurements below that device. Multiple receivers do not create multiple Companion trackers for one ID. Incoming location data is processed only for receivers with configured map locations; stationary node-to-node traffic has its own handling.

[DeviceTrackingRules](../src/Models/DeviceTrackingRules.cs) evaluates `devices` and `exclude_devices` case-insensitively. Exclusions win for ordinary rule evaluation. Positive rules check literal ID, literal name, ID glob, then name glob. A literal-ID match can also supply a configured friendly name. A valid persisted anchor has a separate fast path that enables tracking before ordinary rule evaluation; do not assume normal exclusion precedence covers that path. Retained discovery restoration explicitly checks exclusions before creating devices.

A device creates a tracker discovery object in its constructor, but eligibility transitions control sending/removing discovery. Anchored devices use a fixed position; ordinary tracked devices are queued for location processing. Idle tracked devices are periodically re-evaluated so a lack of new reports can lead to an away state.

The [locator service](../src/Services/MultiScenarioLocator.cs) acquires a shared lease before consuming location work and publishing device reports. [LeaseService](../src/Services/LeaseService.cs) coordinates via retained MQTT leases, with 120-second leases and 30-second renewal. Discovery and cleanup do not run behind that same locator loop. Availability and entity IDs also have no instance namespace: using unique MQTT client IDs alone does not isolate two publishing Companions on the same topic root.

### Tracker discovery payload and device grouping

[AutoDiscovery](../src/Models/AutoDiscovery.cs) publishes one single-component tracker config. For device ID `{id}`:

| Discovery field | Current value |
| --- | --- |
| Topic discovery ID | `espresense-{id}` converted with `ToSnakeCase()`, unless a restored discovery ID is supplied |
| `unique_id` | `espresense-companion-{id}` |
| `name` | Device name at discovery-object construction |
| `state_topic` | `espresense/companion/{id}` |
| `json_attributes_topic` | `espresense/companion/{id}/attributes` |
| `availability_topic` | `espresense/companion/status` |
| `source_type` | `bluetooth` |
| `device.identifiers` | `["espresense-{id}"]` |
| `device.name` | Device name, or the ID when the name is null |
| `device.manufacturer` | `ESPresense` |
| `device.model` | `Companion` |
| `device.sw_version` | Literal `1.0.0` |
| `origin.name` | `ESPresense Companion` |

The device identifier groups HA registry entities; the tracker unique ID identifies the entity. Receiving node and room are absent from both IDs. The current metadata describes Companion rather than the physical BLE manufacturer/model. Payload names are snapshots, not live bindings to later device name changes.

Discovery is retained and `Send()` is once per discovery object. The `_sent` flag is set **before** enqueueing and `Delete()` does not reset it. Consequently a failed first send, disable/re-enable on the same object, name change, broker retained-state loss, or changed discovery prefix is not guaranteed to regenerate discovery. Reconnect subscriptions alone do not reset this flag. These are current limitations, not desired guarantees.

### Tracker state and attributes

[DeviceReport](../src/Models/DeviceReport.cs) builds the report; [DeviceStatePublisher](../src/Services/DeviceStatePublisher.cs) publishes it:

- State is the resolved room's **name**, otherwise floor name, otherwise `not_home`. These are labels rather than room/floor IDs.
- Without a best scenario, an ordinary device reports `not_home` with no new attributes. Existing retained attributes are not cleared by that report.
- An anchor fixes position, not presence: the device is present only while at least one receiver reading is current. An absent anchored device reports `not_home` while still carrying its anchor location.
- Receiver readings use the device timeout, default 30 seconds; scenario freshness also uses configured `timeout`. The `away_timeout` configuration field defaults to 120 but is not read by the current tracking/reporting implementation, so it does not add a separate away delay.
- The state is published only when it differs from the last successfully published state for that in-memory device object.
- Attributes are published only when a location exists and the caller reports movement, state changes, or a previous attributes publish needs retry. No unconditional attributes heartbeat is provided.
- Attribute fields are `source_type: "espresense"`, `x`, `y`, `z`, `confidence`, `fixes`, `best_scenario`, `last_seen`, and optionally `latitude`, `longitude`, `elevation`. Note the attributes' `source_type` differs from discovery's `bluetooth`.
- Anchors report confidence 100 and `best_scenario: "Anchored"`, with no `fixes` value. Located devices use the selected scenario's confidence, fixes, and name.
- `gps.report` defaults false. When enabled, configured GPS origin/rotation converts local coordinates to latitude/longitude and adds configured elevation to local Z.
- MQTT serialization preserves the existing camelCase/snake_case field contract and omits default-valued/non-nullable values and nulls; zero non-nullable doubles such as coordinates can be omitted. Nullable values follow their nullable default semantics. Do not assume every attribute is always present.

State and attributes are retained independently. State retry bookkeeping advances only after a successful publish; attributes track pending failure separately. Recreating an in-memory device starts new report bookkeeping. Transport publishes immediately despite the coordinator method name `EnqueueAsync`; a disposed-client race gets one retry, while other failures surface. `TryEnqueueAsync` catches failures and returns false.

### Availability and read only sessions

A publishing connection sets retained `espresense/companion/status = online` and registers a retained `offline` last will. Host shutdown intentionally disposes the socket without a clean MQTT disconnect so the broker can emit that will. Availability is shared by all discovered trackers; it is not per device or receiver, and there is no sensor freshness availability or `expire_after` in current discovery.

A device going out of range becomes tracker state `not_home`; this is different from Companion being unavailable. There is no explicit HA availability-mode mapping because discovery has one availability topic.

`mqtt.read_only: true` suppresses **all** publication, including discovery, deletes, state/attributes, status, node commands, and lease publication. It still connects, subscribes, and processes inbound messages, logging attempted publishes. The deprecated case-insensitive client-ID substring `read` also activates read-only mode. A read-only session neither publishes online status nor registers an offline will, so it cannot mark the publishing Companion offline. `TryEnqueueAsync` treats a logged read-only attempt as successful; callers must not equate its success with a broker write in that mode.

### Restoration and deletion

[MqttMessageHandlers](../src/Services/Mqtt/MqttMessageHandlers.cs) parses discovery under the configured prefix. Nonempty payloads must deserialize and have `origin.name = ESPresense Companion`; foreign or invalid discovery is rejected and reported through malformed-message handling. Reads are case-insensitive and tolerate the established MQTT JSON coercions. The code does not validate a complete owned state-topic shape: restoration derives the device ID from the final state-topic segment.

Restoration accepts trackers only, ignores `node:` devices and excluded devices, and creates missing devices as tracked/check-pending with the restored discovery ID and name. Ordinary tracking rules can subsequently untrack them. Attributes can restore `last_seen` when a corresponding device already exists and its last seen is unset; an attributes message arriving before discovery is not buffered for later replay.

An empty/whitespace discovery payload is treated as deletion. An external clear removes the matching in-memory device and notifies clients. An untrack operation's own clear is remembered for five minutes so its MQTT echo does not delete the still-present device. This guard is in-memory and keyed by discovery ID. The external-clear handler itself is not the full device deletion service and does not clear every associated retained topic or create a permanent exclusion.

[DeviceService](../src/Services/DeviceService.cs) performs explicit and bulk deletion: it removes owned discovery entries, clears retained Companion state and attributes with null retained payloads, and emits removal notifications. Cleanup failures are logged. A live device may be observed again unless tracking/settings policy prevents it.

[DeviceCleanupService](../src/Services/DeviceCleanupService.cs) waits 30 seconds for restoration, then checks every ten minutes. `device_retention` defaults to 30 days and controls removal of inactive devices. Devices restored without a last-seen value receive a provisional current timestamp, persisted in retained attributes before the in-memory stamp is accepted, so repeated restarts do not keep them forever. This stamp can be an attributes payload containing only `last_seen`.

[DeviceSettingsStore](../src/Services/DeviceSettingsStore.cs) resolves aliases and retires IDs no longer claimed after an alias change; cleanup removes those devices and their retained discovery/state. This prevents orphaned entities but does not implement HA entity-registry migration preserving an old unique ID.

### Add on ingress and browser behavior

[Program.cs](../src/Program.cs) serves the prebuilt UI, controller APIs, WebSocket endpoint, health endpoint, Swagger, and MCP endpoint. Frontend [apiUrl](../src/ui/src/lib/api.ts) builds API URLs relative to the app base so HA ingress prefixes work. [SpaIndex](../src/Utils/SpaIndex.cs) rebases relative assets and SvelteKit's runtime base for deep links, including when HA ingress strips its prefix before proxying the request.

Content-hashed immutable assets have long-lived public cache headers; the shell, version file, and other UI content require revalidation with ETags. This lets an add-on update load the new assets instead of booting a cached old shell.

There is no HA authentication/authorization middleware or HA-user identity mapping in the current application pipeline. The add-on ingress proxy supplies its own access boundary; direct container/API access is a separate deployment boundary. Ingress support does not imply Companion calls HA services or exposes every API as a discovered entity.

### Current coverage and absent features

Existing regression coverage includes [device publish contracts](../tests/ESPresense.Companion.Tests/Services/DevicePublishContractTests.cs), [publisher retries](../tests/ESPresense.Companion.Tests/Services/DeviceStatePublisherTests.cs), [tracker discovery/restoration](../tests/ESPresense.Companion.Tests/DeviceTrackerTests.cs), [anchor restoration](../tests/ESPresense.Companion.Tests/Services/DeviceTrackerAnchorRestoreTests.cs), [MQTT topics](../tests/ESPresense.Companion.Tests/Services/MqttTopicsTests.cs), [routing](../tests/ESPresense.Companion.Tests/Services/MqttTopicRouterTests.cs), [connection lifecycle](../tests/ESPresense.Companion.Tests/Services/MqttConnectionTests.cs), [read-only mode](../tests/ESPresense.Companion.Tests/Services/MqttCoordinatorReadOnlyTests.cs), [TLS validation](../tests/ESPresense.Companion.Tests/MqttTlsValidationTests.cs), and [ingress deep links](../tests/ESPresense.Companion.Tests/Utils/SpaIndexTests.cs).

Companion currently does not consume or publish BLE temperature, humidity, or battery readings as HA sensor entities, merge with native Govee registry devices, restore sensor discovery, publish bundled device discovery, or provide per-field sensor expiry. The following extension specifies those new sensor responsibilities without changing the current tracker contract.

## Proposed sensor extension

### Purpose and scope

Companion should expose one set of sensor readings for each physical BLE device, even when several ESPresense nodes receive it. For a Govee H5105 this means temperature, relative humidity, and battery entities grouped under one Home Assistant device, together with its Companion tracker when tracking is enabled. Two physical Govees remain two devices.

Firmware support is provided by [ESPresense PR 2695](https://github.com/ESPresense/ESPresense/pull/2695). The Companion implementation should consume the generic firmware fields rather than require a Govee-specific ingestion path.

### Proposed identity and grouping contract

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

### Discovery format and existing devices

Use the existing single-component discovery format for this first implementation: one retained config per sensor under the configured discovery prefix, with a shared device identifier. One HA registry device does not require one MQTT discovery message. This avoids moving the existing tracker into a different discovery format.

HA also supports a single `device` discovery payload containing multiple components and recommends it for devices with multiple components. Adopting that format is a separate migration decision: it must preserve existing tracker and sensor entity identities, remove superseded retained configs, and define restart and downgrade behavior before changing formats. See [MQTT discovery formats](https://www.home-assistant.io/integrations/mqtt/#discovery-messages).

Grouping decision: create one Companion-owned HA device per physical Govee. Its temperature, humidity, battery, and optional Companion tracker share that device. Do not join a device created by HA's native Govee integration or publish native integration identifiers or Bluetooth connections to force such a join. If both integrations are enabled, their devices and entities remain separate; cross-integration grouping is outside this feature.

Do not attach the Govee to whichever ESPresense receiver currently hears it. No receiver-specific `identifiers`, `via_device`, or child-device relationship is appropriate for a multi-receiver sensor.

### Ingestion and aggregation

Add nullable numeric fields for `temp` (Celsius), `rh` (percent), and `batt` (percent) to the input model. Distinguish an absent field from zero. Reject nonfinite numbers, humidity outside 0–100, and battery outside 0–100; temperature range validation belongs to the decoder unless a particular model requires a documented constraint.

For each device and field, store the latest valid value, reception time, and source node. Process valid sensor fields before location eligibility checks: a receiver without map coordinates can still deliver useful sensor data. Sensor ingestion must not create location scenarios or turn tracking on.

Use serialized ingestion order as the tie-breaker. Do not average receiver copies, weight by RSSI, or require a fixed preferred receiver. A missing or invalid field does not overwrite or refresh another field. A valid identical value refreshes its own freshness deadline.

The current firmware does not supply a sensor sample timestamp or sequence number. Thus “latest” means most recently received valid field, not provably newest physical measurement. A receiver may repeat a cached value; this proposal cannot guarantee actual sample age or reject every out-of-order radio observation. Document that limitation rather than inventing sample timestamps.

Retained inbound device reports may seed diagnostics but must not make an entity available after restart. Propagate the MQTT retained flag to the aggregation boundary if necessary. Fresh live traffic is required to establish availability.

### Enrollment and freshness

Propose an explicit per-device `sensors: true` opt-in, default false, independent of location tracking. A sensor-only device must not require an anchor, configured receiver coordinates, or a tracked location. Existing exclusion rules remain authoritative. Do not auto-enroll every nearby advertising sensor.

Propose a per-device `sensor_timeout_secs`, default 300, positive and independent of presence timeout. Expiry is per field. A live packet containing only battery must not keep an old temperature available. Disabling tracking removes only the tracker; disabling sensors removes only sensor entities.

Discover each supported field when first observed with a valid value, including zero. A field missing in a later packet or temporarily stale remains configured but unavailable. An explicit enrollment change or device deletion removes its discovery.

The config schema and interaction with existing device selection rules must be reviewed before implementation; these names describe proposed settings, not settings supported by this documentation PR.

### MQTT publication and availability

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

### Ownership and lifecycle

Respect the configured discovery prefix, MQTT read-only mode, and existing instance ownership rules. Discovery must be retryable after a failed enqueue and recover on reconnect. Do not mark a config successfully sent until publication succeeds.

Track owned discovery by component and discovery ID, not discovery ID alone. Extend restoration/routing to sensors without treating every foreign sensor config as a Companion device. Validate origin and owned state-topic shape before accepting a retained discovery record.

On sensor disable, exclusion, ID migration, or explicit device deletion, clear owned retained sensor configs and availability plus any legacy retained sensor values. Clear tracker discovery only when tracker policy also requires it. Expiry alone never deletes a config. Restart restoration must not resurrect excluded or explicitly deleted devices. Do not modify discovery owned by firmware, native Govee, or another publisher.

### Required acceptance tests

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

### Implementation boundary and review decisions

A follow-up implementation should separate aggregation, sensor publication, and discovery generation from the locator pipeline, then add focused tests around each boundary. This PR documents current behavior and the proposed extension; it includes no runtime changes, config schema changes, MQTT publications, or HA registry mutations.

Before implementation, settle enrollment defaults and freshness timeout. The first increment groups Companion-owned entities on one device per Govee and uses per-component discovery with the existing Companion device identifier. Native Govee registry joining is out of scope. Bundled device discovery requires a separate migration contract.
