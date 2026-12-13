using System.Collections.Concurrent;
using System.Text.Json;
using MQTTnet;
using ESPresense.Models;
using ESPresense.Utils;

namespace ESPresense.Services
{
    public class NodeSettingsStore(IMqttCoordinator mqtt, ILogger<NodeSettingsStore> logger) : BackgroundService
    {
        private static bool ParseBool(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return false;

            value = value.Trim().ToUpperInvariant();
            return value switch
            {
                "TRUE" or "1" or "ON" => true,
                "FALSE" or "0" or "OFF" => false,
                _ => bool.Parse(value)
            };
        }

        private readonly ConcurrentDictionary<string, NodeSettings> _storeById = new();

        private sealed record Orientation(double? Azimuth, double? Elevation);
        private static string OrientationTopic(string id) => MqttTopics.CompanionAntenna(id);

        private void ApplyOrientation(string id, Orientation value)
        {
            _storeById.AddOrUpdate(id, _ => Update(new NodeSettings(id)), (_, ns) => Update(ns));
            NodeSettings Update(NodeSettings current)
            {
                var copy = current.Clone();
                copy.Calibration.Azimuth = value.Azimuth;
                copy.Calibration.Elevation = value.Elevation;
                return copy;
            }
        }

        public virtual NodeSettings Get(string id)
        {
            return _storeById.TryGetValue(id, out var ns) ? ns.Clone() : new NodeSettings(id);
        }

        /// <summary>
        /// Asynchronously updates a node's settings by sending updates only for properties that have changed.
        /// </summary>
        /// <param name="id">The identifier of the node. If set to "*", the updates are marked to be retained.</param>
        /// <param name="ds">A NodeSettings object containing the new configuration values; only properties that differ from the current settings are updated.</param>
        /// <remarks>
        /// Compares the new settings with the current stored settings and, for each changed property,
        /// sends an update via the MQTT coordinator along with the previous value.
        /// </remarks>
        /// <summary>
        /// Resets a node's calibration (absorption, receiver offset, tx_ref_rssi) to the node's own defaults by
        /// sending each an empty payload. A literal 0 is a value, not a reset: before firmware v5 the ESP32-S3
        /// default was not 0 (v5's rx_offset_rssi defaults to 0 on every chip).
        /// </summary>
        /// <summary>
        /// The one place the receiver offset is written to a node, and where its firmware matters: v5 nodes take
        /// rx_offset_rssi as is; older nodes only know <see cref="FirmwareV4.ReceiverOffsetTopic"/>, subtracted, so
        /// they get the negated value. "*" reaches a fleet that can mix firmware, and its own cache entry says
        /// nothing about any node's convention, so it writes both (old firmware ignores the topic it doesn't know).
        /// </summary>
        private async Task PublishRxOffset(string id, bool retain, CalibrationSettings old, int? offset, bool reset)
        {
            if (id == "*" || old.UsesRxOffset)
            {
                if (reset) await mqtt.UpdateSetting(logger, id, "rx_offset_rssi", "", retain, old.RxOffsetRssi?.ToString());
                else await mqtt.UpdateSetting(logger, id, "rx_offset_rssi", offset, retain, old.RxOffsetRssi);
            }
            if (id == "*" || !old.UsesRxOffset)
            {
                var oldV4 = FirmwareV4.FromOffset(old.RxOffsetRssi);
                if (reset) await mqtt.UpdateSetting(logger, id, FirmwareV4.ReceiverOffsetTopic, "", retain, oldV4?.ToString());
                else await mqtt.UpdateSetting(logger, id, FirmwareV4.ReceiverOffsetTopic, FirmwareV4.FromOffset(offset), retain, oldV4);
            }
        }

        public async Task ResetCalibration(string id)
        {
            var retain = id == "*";
            var old = Get(id).Calibration;
            await mqtt.EnqueueAsync(OrientationTopic(id), null, true);
            ApplyOrientation(id, new(null, null));
            await mqtt.UpdateSetting(logger, id, "absorption", "", retain, old.Absorption?.ToString());
            await PublishRxOffset(id, retain, old, null, reset: true);
            await mqtt.UpdateSetting(logger, id, "tx_ref_rssi", "", retain, old.TxRefRssi?.ToString());
        }

        public async Task Set(string id, NodeSettings ds)
        {
            var retain = id == "*";
            var old = Get(id);

            if (ds.Name != null && ds.Name != old.Name)
                await mqtt.UpdateSetting(logger, id, "name", ds.Name, retain, old.Name);

            // Updating settings
            if (ds.Updating.AutoUpdate != null && ds.Updating.AutoUpdate != old.Updating.AutoUpdate)
                await mqtt.UpdateSetting(logger, id, "auto_update", ds.Updating.AutoUpdate, retain, old.Updating.AutoUpdate);

            if (ds.Updating.Prerelease != null && ds.Updating.Prerelease != old.Updating.Prerelease)
                await mqtt.UpdateSetting(logger, id, "prerelease", ds.Updating.Prerelease, retain, old.Updating.Prerelease);

            // Scanning settings
            if (ds.Scanning.ForgetAfterMs != null && ds.Scanning.ForgetAfterMs != old.Scanning.ForgetAfterMs)
                await mqtt.UpdateSetting(logger, id, "forget_after_ms", ds.Scanning.ForgetAfterMs, retain, old.Scanning.ForgetAfterMs);

            // Counting settings
            if (ds.Counting.IdPrefixes != null && ds.Counting.IdPrefixes != old.Counting.IdPrefixes)
                await mqtt.UpdateSetting(logger, id, "count_ids", ds.Counting.IdPrefixes, retain, old.Counting.IdPrefixes);

            if (ds.Counting.MinDistance != null && ds.Counting.MinDistance != old.Counting.MinDistance)
                await mqtt.UpdateSetting(logger, id, "count_min_dist", ds.Counting.MinDistance, retain, old.Counting.MinDistance);

            if (ds.Counting.MaxDistance != null && ds.Counting.MaxDistance != old.Counting.MaxDistance)
                await mqtt.UpdateSetting(logger, id, "count_max_dist", ds.Counting.MaxDistance, retain, old.Counting.MaxDistance);

            if (ds.Counting.MinMs != null && ds.Counting.MinMs != old.Counting.MinMs)
                await mqtt.UpdateSetting(logger, id, "count_ms", ds.Counting.MinMs, retain, old.Counting.MinMs);

            // Filtering settings
            if (ds.Filtering.IncludeIds != null && ds.Filtering.IncludeIds != old.Filtering.IncludeIds)
                await mqtt.UpdateSetting(logger, id, "include", ds.Filtering.IncludeIds, retain, old.Filtering.IncludeIds);

            if (ds.Filtering.ExcludeIds != null && ds.Filtering.ExcludeIds != old.Filtering.ExcludeIds)
                await mqtt.UpdateSetting(logger, id, "exclude", ds.Filtering.ExcludeIds, retain, old.Filtering.ExcludeIds);

            if (ds.Filtering.MaxDistance != null && ds.Filtering.MaxDistance != old.Filtering.MaxDistance)
                await mqtt.UpdateSetting(logger, id, "max_distance", ds.Filtering.MaxDistance, retain, old.Filtering.MaxDistance);

            if (ds.Filtering.SkipDistance != null && ds.Filtering.SkipDistance != old.Filtering.SkipDistance)
                await mqtt.UpdateSetting(logger, id, "skip_distance", ds.Filtering.SkipDistance, retain, old.Filtering.SkipDistance);

            if (ds.Filtering.SkipMs != null && ds.Filtering.SkipMs != old.Filtering.SkipMs)
                await mqtt.UpdateSetting(logger, id, "skip_ms", ds.Filtering.SkipMs, retain, old.Filtering.SkipMs);

            // Calibration settings
            if (ds.Calibration.Absorption != null && ds.Calibration.Absorption != old.Calibration.Absorption)
                await mqtt.UpdateSetting(logger, id, "absorption", ds.Calibration.Absorption, retain, old.Calibration.Absorption);

            if (ds.Calibration.RxOffsetRssi != null && ds.Calibration.RxOffsetRssi != old.Calibration.RxOffsetRssi)
                await PublishRxOffset(id, retain, old.Calibration, ds.Calibration.RxOffsetRssi, reset: false);

            if (ds.Calibration.TxRefRssi != null && ds.Calibration.TxRefRssi != old.Calibration.TxRefRssi)
                await mqtt.UpdateSetting(logger, id, "tx_ref_rssi", ds.Calibration.TxRefRssi, retain, old.Calibration.TxRefRssi);

            if (ds.Calibration.RxRefRssi != null && ds.Calibration.RxRefRssi != old.Calibration.RxRefRssi)
                await mqtt.UpdateSetting(logger, id, "ref_rssi", ds.Calibration.RxRefRssi, retain, old.Calibration.RxRefRssi);

            if (ds.Calibration.Azimuth != null || ds.Calibration.Elevation != null)
            {
                var orientation = new Orientation(ds.Calibration.Azimuth ?? old.Calibration.Azimuth, ds.Calibration.Elevation ?? old.Calibration.Elevation);
                await mqtt.EnqueueAsync(OrientationTopic(id), JsonSerializer.Serialize(orientation), true);
            }

            // Optimistically apply the requested values to the in-memory cache so a Get() right after
            // Set() reflects them instead of being stale until the broker echoes each setting back.
            // Merge against the latest entry to preserve unrelated updates received while publishing.
            // The echo path in ExecuteAsync still overwrites the cache with whatever the broker retains.
            _storeById.AddOrUpdate(id,
                _ => Merge(new NodeSettings(id), ds),
                (_, current) => Merge(current, ds));
        }

        /// <summary>
        /// Returns a copy of <paramref name="current"/> with every non-null value of <paramref name="incoming"/> applied,
        /// mirroring what the broker will echo back for a <see cref="Set"/> of <paramref name="incoming"/>.
        /// </summary>
        private static NodeSettings Merge(NodeSettings current, NodeSettings incoming)
        {
            var merged = current.Clone();

            merged.Name = incoming.Name ?? merged.Name;

            merged.Updating.AutoUpdate = incoming.Updating.AutoUpdate ?? merged.Updating.AutoUpdate;
            merged.Updating.Prerelease = incoming.Updating.Prerelease ?? merged.Updating.Prerelease;

            merged.Scanning.ForgetAfterMs = incoming.Scanning.ForgetAfterMs ?? merged.Scanning.ForgetAfterMs;

            merged.Counting.IdPrefixes = incoming.Counting.IdPrefixes ?? merged.Counting.IdPrefixes;
            merged.Counting.MinDistance = incoming.Counting.MinDistance ?? merged.Counting.MinDistance;
            merged.Counting.MaxDistance = incoming.Counting.MaxDistance ?? merged.Counting.MaxDistance;
            merged.Counting.MinMs = incoming.Counting.MinMs ?? merged.Counting.MinMs;

            merged.Filtering.IncludeIds = incoming.Filtering.IncludeIds ?? merged.Filtering.IncludeIds;
            merged.Filtering.ExcludeIds = incoming.Filtering.ExcludeIds ?? merged.Filtering.ExcludeIds;
            merged.Filtering.MaxDistance = incoming.Filtering.MaxDistance ?? merged.Filtering.MaxDistance;
            merged.Filtering.SkipDistance = incoming.Filtering.SkipDistance ?? merged.Filtering.SkipDistance;
            merged.Filtering.SkipMs = incoming.Filtering.SkipMs ?? merged.Filtering.SkipMs;

            // 0 is published as "0" (ESPresense-companion#1765) and echoes back as 0, so it is cached as is.
            merged.Calibration.Azimuth = incoming.Calibration.Azimuth ?? merged.Calibration.Azimuth;
            merged.Calibration.Elevation = incoming.Calibration.Elevation ?? merged.Calibration.Elevation;
            merged.Calibration.Absorption = incoming.Calibration.Absorption ?? merged.Calibration.Absorption;
            merged.Calibration.RxOffsetRssi = incoming.Calibration.RxOffsetRssi ?? merged.Calibration.RxOffsetRssi;
            merged.Calibration.TxRefRssi = incoming.Calibration.TxRefRssi ?? merged.Calibration.TxRefRssi;
            merged.Calibration.RxRefRssi = incoming.Calibration.RxRefRssi ?? merged.Calibration.RxRefRssi;

            return merged;
        }

        /// <summary>
        /// Asynchronously listens for and processes incoming node setting updates via MQTT.
        /// </summary>
        /// <remarks>
        /// Registers an event handler on the MQTT coordinator's NodeSettingReceivedAsync event to parse and update node settings
        /// based on incoming messages. Depending on the setting type, the handler updates various properties of a node's settings in an in-memory store.
        /// The method runs indefinitely until cancellation is requested via the provided token.
        /// </remarks>
        /// <param name="stoppingToken">A token that signals the request to stop the service gracefully.</param>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            mqtt.MqttMessageReceivedAsync += arg =>
            {
                var parts = arg.ApplicationMessage.Topic.Split('/');
                if (parts is not ["espresense", "companion", "antenna", var id, "orientation"]) return Task.CompletedTask;
                try
                {
                    var payload = arg.ApplicationMessage.ConvertPayloadToString();
                    var value = string.IsNullOrEmpty(payload) ? new Orientation(null, null) : JsonSerializer.Deserialize<Orientation>(payload);
                    if (value != null && (value.Azimuth == null || double.IsFinite(value.Azimuth.Value)) && (value.Elevation == null || double.IsFinite(value.Elevation.Value))) ApplyOrientation(id, value);
                }
                catch (JsonException) { logger.LogWarning("Ignoring malformed antenna orientation"); }
                return Task.CompletedTask;
            };
            mqtt.NodeSettingReceivedAsync += arg =>
            {
                logger.LogDebug("Received {Setting} for {NodeId}: {Payload}", arg.Setting, arg.NodeId, arg.Payload);
                if (arg.NodeId == null) return Task.CompletedTask;
                if (string.IsNullOrEmpty(arg.Payload) && !_storeById.ContainsKey(arg.NodeId))
                    return Task.CompletedTask;
                try
                {
                    // Retry against the latest entry if a Set or another MQTT update wins the race.
                    while (true)
                    {
                        var exists = _storeById.TryGetValue(arg.NodeId, out var current);
                        var ns = current?.Clone() ?? new NodeSettings(arg.NodeId);
                        switch (arg.Setting)
                        {
                            case "name":
                                ns.Name = arg.Payload;
                                break;

                            // Updating settings
                            case "auto_update":
                                ns.Updating.AutoUpdate = ParseBool(arg.Payload);
                                break;
                            case "prerelease":
                                ns.Updating.Prerelease = ParseBool(arg.Payload);
                                break;

                            // Scanning settings
                            case "forget_after_ms":
                                ns.Scanning.ForgetAfterMs = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;

                            // Counting settings
                            case "count_ids":
                                ns.Counting.IdPrefixes = arg.Payload;
                                break;
                            case "count_min_dist":
                                ns.Counting.MinDistance = ParsingUtils.ParseDoubleOrDefault(arg.Payload);
                                break;
                            case "count_max_dist":
                                ns.Counting.MaxDistance = ParsingUtils.ParseDoubleOrDefault(arg.Payload);
                                break;
                            case "count_ms":
                                ns.Counting.MinMs = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;

                            // Filtering settings
                            case "include":
                                ns.Filtering.IncludeIds = arg.Payload;
                                break;
                            case "exclude":
                                ns.Filtering.ExcludeIds = arg.Payload;
                                break;
                            case "max_distance":
                                ns.Filtering.MaxDistance = ParsingUtils.ParseDoubleOrDefault(arg.Payload);
                                break;
                            case "skip_distance":
                                ns.Filtering.SkipDistance = ParsingUtils.ParseDoubleOrDefault(arg.Payload);
                                break;
                            case "skip_ms":
                                ns.Filtering.SkipMs = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;

                            // Calibration settings
                            case "absorption":
                                ns.Calibration.Absorption = ParsingUtils.ParseDoubleOrDefault(arg.Payload);
                                break;
                            case "rx_offset_rssi":
                                ns.Calibration.UsesRxOffset = true;
                                ns.Calibration.RxOffsetRssi = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;
                            case FirmwareV4.ReceiverOffsetTopic:
                                // Pre-v5 firmware's subtracted receiver offset. A v5 node clears this retained topic
                                // with an empty message; its value is rx_offset_rssi. A non-empty value means the node
                                // runs older firmware again (e.g. a downgrade), so it is back on this topic.
                                if (string.IsNullOrEmpty(arg.Payload) && ns.Calibration.UsesRxOffset) return Task.CompletedTask;
                                if (!string.IsNullOrEmpty(arg.Payload)) ns.Calibration.UsesRxOffset = false;
                                ns.Calibration.RxOffsetRssi = FirmwareV4.ToOffset(ParsingUtils.ParseIntOrDefault(arg.Payload));
                                break;
                            case "tx_ref_rssi":
                                ns.Calibration.TxRefRssi = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;
                            case "ref_rssi":
                                ns.Calibration.RxRefRssi = ParsingUtils.ParseIntOrDefault(arg.Payload);
                                break;

                            default:
                                return Task.CompletedTask;
                        }

                        if (exists
                            ? _storeById.TryUpdate(arg.NodeId, ns, current!)
                            : _storeById.TryAdd(arg.NodeId, ns))
                            break;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error parsing {Setting} for {NodeId}", arg.Setting, arg.NodeId);
                }
                return Task.CompletedTask;
            };

            await Task.Delay(-1, stoppingToken);
        }

        public async Task Update(string id, string? url)
        {
            await mqtt.EnqueueAsync(MqttTopics.NodeSettingSet(id, "update"), url ?? "PRESS");
        }

        public async Task Arduino(string id, bool on)
        {
            await mqtt.EnqueueAsync(MqttTopics.NodeSettingSet(id, "arduino_ota"), on ? "ON" : "OFF");
        }

        public async Task Restart(string id)
        {
            await mqtt.EnqueueAsync(MqttTopics.NodeSettingSet(id, "restart"), "PRESS");
        }

        /// <summary>
        /// Removes a node's retained MQTT settings and clears its in-memory NodeSettings entry.
        /// </summary>
        /// <param name="id">The node/room identifier whose retained settings and in-memory entry should be removed.</param>
        /// <returns>A task that completes when the retained MQTT messages have been cleared and the in-memory entry removed.</returns>
        public async Task Delete(string id)
        {
            await mqtt.ClearRetainedAsync(MqttTopics.NodeAllTopicsFilter(id));

            _storeById.TryRemove(id, out _);
        }
    }
}
