# ESPresense-companion
![GitHub release (latest by date)](https://img.shields.io/github/v/release/ESPresense/ESPresense-companion)
![Docker Pulls](https://img.shields.io/docker/pulls/espresense/espresense-companion)

A Home Assistant Add-on / Docker container that solves indoor positions using MQTT data received from multiple ESPresense nodes. The companion is the central brain of your ESPresense system. It:
- Processes distance readings from all nodes using trilateration to determine device locations
- Reports device room presence to Home Assistant via MQTT
- Visualizes BLE device locations on your floorplan
- Manages and configures ESPresense nodes
- Updates node firmware
- Adjusts device-specific settings
- Monitors and controls automatic node optimization

![image](https://user-images.githubusercontent.com/1491145/208942192-d8716e50-c822-48a7-a6d3-46b53ab9373e.png)

## Documentation
1. [Installation Guide](https://espresense.com/companion/installation)
2. [Configuration Guide](https://espresense.com/companion/configuration)
3. [Node Setup](https://espresense.com/companion/configuration#node-placement)
4. [Optimization Guide](https://espresense.com/companion/optimization)

## Editing nodes

**Nodes → Edit** (or **Add node**) edits a node's entry in `config.yaml`: id, name, position, floors,
and whether it is stationary. Offline nodes can be deleted, which removes their entry. Saving rewrites
the whole `nodes:` section, so comments inside it are not kept; the rest of the file is untouched.

Turn off **Use for calibration** for a node whose radio can't be trusted. It keeps its position and
still locates devices, but its links, as transmitter and as receiver, are left out of automatic
calibration:

```yaml
nodes:
  - name: Garage
    point: [1, 17.3, 0.7]
    calibrate: false
```

An anchored device has the same switch under **Anchored device** in its settings (for a sensor inside
a metal enclosure, say); it stays anchored. Turning a node or device back on collects fresh readings
rather than restoring the old ones. The calibration matrix still shows the excluded links, marked ⊘;
the summary metrics count only the rest.

## MQTT floor-plan images

By default, Companion publishes floor plans for MQTT clients such as
[Surveyor](https://github.com/ESPresense/surveyor). Anyone with read access
to these topics can see the layout and room names. Each floor is retained at
`espresense/map/floor/<floor-id>`. The floor ID is percent-encoded
as a single MQTT topic segment. A retained index at
`espresense/map/config` lists the current floor IDs and their
revisions. Clients can subscribe to one floor directly or subscribe to
`espresense/map/floor/+` and resolve the index.

Both messages use JSON version 2. A floor message contains `revision` and
`floor`. The floor contains its ID, optional name, a standalone SVG, and its
width and height in pixels. The `bounds` give the image's edge coordinates
in metres as `minX`, `minY`, `maxX`, and `maxY`, with `flipX` and `flipY`
for the image axes. Room IDs and names allow clients to resolve an
unambiguous room display name. The index has its own `revision` and a
`floors` array of `{id, revision}` entries. Only combine a floor with an index
that names the same floor revision.

Companion refreshes the changed images and their index as the floor plan
changes. It retries incomplete publishes while the broker session is active.
Set `publish: false` on a floor in the `floors:` list in `config.yaml` to
remove its retained image and index entry. The floor stays visible in
Companion. Disabling the last published floor also clears the retained index.
Companion uses its broker read access to `espresense/map/floor/+`
to discover stale floor topics on startup. A read-only instance leaves the
retained maps alone. Device estimates continue on their existing topics.

## Measuring anchor accuracy over MQTT

For a tracked anchor, `espresense/companion/{id}/attributes` includes `error` in metres.
It is the 3D distance between the normal filtered position and the configured anchor.
The reported coordinates, room and floor stay pinned to the anchor.

```json
{"source_type":"espresense","x":3.0,"y":4.0,"z":1.0,"confidence":100,"best_scenario":"Anchored","last_seen":"2026-01-02T03:04:05Z","error":0.42}
```

An exact match gives `0`. The field is absent for unanchored devices, fallback positions
and missing fixes. Attributes update when the calculated position moves at least 10 cm
from the last report or when a fix appears or disappears. For an independent check,
turn off **Use for calibration** on the reference tag.

## Need Help?
- Join our [Discord Community](https://discord.gg/jbqmn7V6n6)
- Check the [Troubleshooting Guide](https://espresense.com/companion/troubleshooting)
- Report issues on [GitHub](https://github.com/ESPresense/ESPresense-companion/issues)

## Contributing
- Submit pull requests
- Improve our [documentation](https://espresense.com)
# trigger CI
