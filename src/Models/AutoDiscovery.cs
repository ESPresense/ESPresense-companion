using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using TextExtensions;
using System.Security.Cryptography;
using System.Text;

namespace ESPresense.Models;

public class AutoDiscovery
{
    private readonly ILogger _logger;
    private readonly Device? _device;
    private (string Prefix, string? Name, bool Govee, int? Expiry)? _sent;

    public DiscoveryRecord Message { get; set; }
    public string DiscoveryId { get; internal set; }
    public string Component { get; internal set; }

    public AutoDiscovery(string component, Device dev, string? discoveryId = null, string? sourceType = null, ILogger<AutoDiscovery>? logger = null)
    {
        _logger = logger ?? NullLogger<AutoDiscovery>.Instance;
        _device = dev;
        DiscoveryId = discoveryId ?? $"espresense-{dev.Id}".ToSnakeCase();
        Component = component;

        Message = new DiscoveryRecord()
        {
            Name = dev.Name,
            UniqueId = $"espresense-companion-{dev.Id}",
            StateTopic = MqttTopics.CompanionDeviceState(dev.Id),
            JsonAttributesTopic = MqttTopics.DeviceAttributes(dev.Id),
            EntityStatusTopic = MqttTopics.CompanionStatus,
            Device = DeviceMetadata(dev),
            Origin = new OriginRecord { Name = "ESPresense Companion" },
            SourceType = sourceType
        };
    }

    public AutoDiscovery(string component, string discoveryId, DiscoveryRecord message, ILogger<AutoDiscovery>? logger = null)
    {
        _logger = logger ?? NullLogger<AutoDiscovery>.Instance;
        DiscoveryId = discoveryId;
        Component = component;
        Message = message;
    }

    public void Invalidate() => _sent = null;

    public async Task Send(IMqttCoordinator mqtt, Device? device = null)
    {
        // The idle loop also checks for renames. Skip rebuilding and serializing unchanged configs.
        device ??= _device;
        var prefix = mqtt.DiscoveryTopic;
        var current = (prefix, device?.Name, device?.IsGoveeH5105 == true, Message.ExpireAfter);
        if (_sent == current) return;
        if (device != null)
        {
            Message.Device = DeviceMetadata(device);
            if (Component == "device_tracker") Message.Name = device.Name;
        }
        _logger.LogDebug("[+] Discovery {Component} {DiscoveryId}", Component, DiscoveryId);
        await mqtt.EnqueueAsync(MqttTopics.DiscoveryConfig(prefix, Component, DiscoveryId), MqttPayloads.Discovery(Message), true);
        _sent = current;
    }

    public async Task Delete(IMqttCoordinator mqtt)
    {
        _logger.LogDebug("[-] Discovery {Component} {DiscoveryId}", Component, DiscoveryId);
        await mqtt.EnqueueAsync(MqttTopics.DiscoveryConfig(mqtt.DiscoveryTopic, Component, DiscoveryId), null, true);
        Invalidate();
    }

    private static DeviceRecord DeviceMetadata(Device device)
    {
        var name = device.Name ?? device.Id;
        var h5105 = device.IsGoveeH5105 || name.StartsWith("GVH5105_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Govee_H5105_", StringComparison.OrdinalIgnoreCase)
            || device.Id.StartsWith("name:gvh5105_", StringComparison.OrdinalIgnoreCase)
            || device.Id.StartsWith("name:govee_h5105_", StringComparison.OrdinalIgnoreCase);
        return new DeviceRecord
        {
            Name = name,
            Identifiers = [$"espresense-{device.Id}"],
            Manufacturer = h5105 ? "Govee" : "ESPresense",
            Model = h5105 ? "H5105" : "Companion",
            SwVersion = h5105 ? null : "1.0.0"
        };
    }

    private static readonly string[] SensorFields = ["temperature", "humidity", "battery"];

    internal static AutoDiscovery Sensor(Device device, string field, int timeout)
    {
        if (!SensorFields.Contains(field)) throw new ArgumentOutOfRangeException(nameof(field));
        // Hash the full ID: lossy punctuation replacement would merge distinct devices.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device.Id.ToLowerInvariant()))).ToLowerInvariant();
        return new AutoDiscovery("sensor", $"espresense-sensor-{hash}-{field}", new DiscoveryRecord
        {
            Name = field == "temperature" ? "Temperature" : field == "humidity" ? "Humidity" : "Battery",
            UniqueId = $"espresense-companion-{device.Id}-{field}",
            StateTopic = MqttTopics.SensorState(device.Id, field),
            DeviceClass = field,
            UnitOfMeasurement = field == "temperature" ? "°C" : "%",
            StateClass = "measurement",
            EntityCategory = field == "battery" ? "diagnostic" : null,
            ExpireAfter = timeout,
            Availability = [new AvailabilityRecord { Topic = MqttTopics.CompanionStatus },
                new AvailabilityRecord { Topic = MqttTopics.SensorAvailability(device.Id, field) }],
            AvailabilityMode = "all",
            Device = DeviceMetadata(device),
            Origin = new OriginRecord { Name = "ESPresense Companion" }
        });
    }

    internal static string? DeviceIdFromStateTopic(string component, string? topic)
    {
        if (topic == null) return null;
        var parts = topic.Split('/');
        if (component == "device_tracker" && parts is ["espresense", "companion", var id] && id.Length > 0)
            return id;
        if (component == "sensor" && parts is ["espresense", "companion", var sensorId, "sensors", var field]
            && sensorId.Length > 0 && sensorId.IndexOfAny(['+', '#']) < 0 && SensorFields.Contains(field)) return sensorId;
        return null;
    }

    internal static bool TryDeserialize(string topic, string payload, out AutoDiscovery? msg, string discoveryTopic = "homeassistant", ILogger<AutoDiscovery>? logger = null)
    {
        logger ??= NullLogger<AutoDiscovery>.Instance;
        var parts = topic.Split("/");
        if (parts.Length != 4 || parts[0] != discoveryTopic || parts[3] != "config")
        {
            logger.LogDebug("Invalid topic structure");
            msg = null;
            return false;
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            msg = null;
            return false;
        }

        try
        {
            var discovery = JsonSerializer.Deserialize<DiscoveryRecord>(payload, JsonDefaults.MqttRead);
            if (discovery == null)
            {
                logger.LogWarning("Failed to deserialize discovery message");
                msg = null;
                return false;
            }

            if (discovery?.Origin?.Name != "ESPresense Companion")
            {
                var origin = discovery?.Origin?.Name;
                if (origin != null) logger.LogDebug("Ignoring discovery message from origin: {Origin}", origin);
                msg = null;
                return false;
            }

            msg = new AutoDiscovery(parts[1], parts[2], discovery, logger);
            return true;
        }
        catch (JsonException ex)
        {
            logger.LogWarning("Failed to deserialize discovery message: {Message}", ex.Message);
            msg = null;
            return false;
        }
    }

    public class AvailabilityRecord
    {
        [JsonPropertyName("topic")] public string? Topic { get; set; }
    }

    public class DiscoveryRecord
    {
        [JsonPropertyName("device_class")] public string? DeviceClass { get; set; }
        [JsonPropertyName("unit_of_measurement")] public string? UnitOfMeasurement { get; set; }
        [JsonPropertyName("state_class")] public string? StateClass { get; set; }
        [JsonPropertyName("entity_category")] public string? EntityCategory { get; set; }
        [JsonPropertyName("expire_after")] public int? ExpireAfter { get; set; }
        [JsonPropertyName("availability")] public AvailabilityRecord[]? Availability { get; set; }
        [JsonPropertyName("availability_mode")] public string? AvailabilityMode { get; set; }

        [JsonPropertyName("name")] public string? Name { get; set; }

        [JsonPropertyName("unique_id")] public string? UniqueId { get; set; }

        [JsonPropertyName("state_topic")] public string? StateTopic { get; set; }

        [JsonPropertyName("json_attributes_topic")] public string? JsonAttributesTopic { get; set; }

        [JsonPropertyName("availability_topic")] public string? EntityStatusTopic { get; set; }

        [JsonPropertyName("device")] public DeviceRecord? Device { get; set; }

        [JsonPropertyName("origin")] public OriginRecord? Origin { get; set; }

        [JsonPropertyName("source_type")] public string? SourceType { get; set; }
    }

    public class DeviceRecord
    {
        [JsonPropertyName("name")] public string? Name { get; set; }

        [JsonPropertyName("manufacturer")] public string? Manufacturer { get; set; }

        [JsonPropertyName("model")] public string? Model { get; set; }

        [JsonPropertyName("sw_version")] public string? SwVersion { get; set; }

        [JsonPropertyName("identifiers")] public string[]? Identifiers { get; set; }
    }

    public class OriginRecord
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
    }
}