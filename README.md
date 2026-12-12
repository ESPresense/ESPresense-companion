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

## Measuring anchor accuracy over MQTT

Subscribe to `espresense/companion/+/anchor_error` to check how closely Companion can locate
devices whose positions you know. Every 10 seconds the instance holding the locating lease
publishes a non-retained sample for each tracked anchor, even when its room stays the same.
Home Assistant still gets the configured position on the normal device topics.

```json
{"status":"solved","error_m":13.0,"horizontal_error_m":5.0,"z_offset_m":-12.0,"locator":"Nadaraya-Watson","fixes":3,"last_seen":"2026-01-02T03:04:05Z"}
```

Each sample runs the configured locators on current readings with a fresh filter and no anchor.
For the winning scenario, `error_m` is the 3D distance from its raw fit to the configured point.
`horizontal_error_m` measures the floorplan distance and `z_offset_m` is the estimated height
minus the configured height. `fixes` counts the receivers used and `last_seen` is their newest
reading in UTC. A quiet tag can produce repeated samples of the same readings.

Only `solved` samples have errors. Count `fallback` (such as nearest node) and `no_fix`
separately when comparing runs. A perfect fit reports explicit zeros. The calibration switch
controls training only, so an anchor excluded from calibration can serve as a check.

## Need Help?
- Join our [Discord Community](https://discord.gg/jbqmn7V6n6)
- Check the [Troubleshooting Guide](https://espresense.com/companion/troubleshooting)
- Report issues on [GitHub](https://github.com/ESPresense/ESPresense-companion/issues)

## Contributing
- Submit pull requests
- Improve our [documentation](https://espresense.com)
# trigger CI
