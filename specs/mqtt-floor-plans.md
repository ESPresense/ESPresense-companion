# MQTT floor plans

Companion publishes one standalone SVG per configured floor on the retained topic `espresense/map/floor/<floor-id>`. Encode the floor ID as a percent-escaped topic segment. Surveyor can subscribe to all floor images with `espresense/map/floor/+` and read each image independently.

Include the floor name, metric bounds and axis flip flags in the SVG root. Include the room ID and name on each room polygon. For example, a floor with ID `up/stairs` uses `espresense/map/floor/up%2Fstairs` and can contain a polygon with `data-room="hall"` and `data-name="Hall"`.

Publish floors by default. Setting `publish: false` on a floor removes its retained image while preserving the local floor plan. Removing a floor also clears its retained image. Edits republish the affected images, and reconnect reconciles the broker's retained floor topics. Retry incomplete MQTT operations while the connection is active. Read-only instances leave retained floor plans alone.

Preparing a connection for Home Assistant sensor discovery runs before the online status publication. The floor-plan publisher runs after this connection setup and on configuration reloads. This preserves sensor availability coordination and delivers current floor geometry to map clients.
