using System.Collections.Concurrent;
using System.Globalization;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Models;
using MQTTnet;

namespace ESPresense.Services;

/// <summary>Aggregates sensor fields independently of the locator, and owns their MQTT lifecycle.</summary>
public sealed class DeviceSensorService : BackgroundService
{
    private readonly IMqttCoordinator _mqtt;
    private readonly State _state;
    private readonly DeviceSettingsStore _settings;
    private readonly ILeaseService _leases;
    private readonly ILogger<DeviceSensorService> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly ConcurrentDictionary<string, string> _discoveredTopics = new();
    private readonly Dictionary<string, SensorDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _suppressed = new(StringComparer.OrdinalIgnoreCase);
    private long _connectionVersion = -1;
    private bool _refresh;
    private TaskCompletionSource<bool> _previousStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class SensorDevice(Device device)
    {
        public Device Device { get; } = device;
        public Dictionary<string, Publication> Fields { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Publication(AutoDiscovery discovery)
    {
        public AutoDiscovery Discovery { get; } = discovery;
        public double? PublishedValue;
        public DateTimeOffset Published;
        public bool? Online;
        public bool Remove;
    }

    public DeviceSensorService(IMqttCoordinator mqtt, State state, DeviceSettingsStore settings,
        ILeaseService leases, ConfigLoader config, GlobalEventDispatcher events,
        ILogger<DeviceSensorService> logger, TimeProvider? time = null)
    {
        _mqtt = mqtt;
        _state = state;
        _settings = settings;
        _leases = leases;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        config.ConfigChanged += (_, _) => _work.Enqueue(_suppressed.Clear);
        events.DeviceRemoved += (_, e) => _work.Enqueue(() => Remove(e.DeviceId));
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _mqtt.DeviceMessageReceivedAsync += OnMessage;
        _mqtt.PreviousDeviceDiscovered += OnDiscovery;
        _mqtt.MqttMessageReceivedAsync += OnRawMessage;
        _mqtt.PreparingConnectionAsync += BeforeOnlineAsync;
        return base.StartAsync(cancellationToken);
    }

    private Task OnMessage(DeviceMessageEventArgs args)
    {
        if (!args.Retained && (args.Payload.Temperature.HasValue || args.Payload.Humidity.HasValue || args.Payload.Battery.HasValue))
        {
            var received = _time.GetUtcNow();
            _work.Enqueue(() => Receive(args, received));
        }
        return Task.CompletedTask;
    }

    internal void OnDiscovery(object? sender, PreviousDeviceDiscoveredEventArgs args)
    {
        if (args.Component != "sensor") return;
        // The connection hook runs before the background queue drains. Only use concrete
        // field topics from Companion discovery, never device patterns from config.yaml.
        if (args.AutoDiscover?.Message.StateTopic is { } topic)
            _discoveredTopics[args.DiscoveryId] = topic;
        else
            _discoveredTopics.TryRemove(args.DiscoveryId, out _);
        _work.Enqueue(() => Restore(args));
    }

    internal Task OnRawMessage(MqttApplicationMessageReceivedEventArgs args)
    {
        if (args.ApplicationMessage is { Topic: MqttTopics.CompanionStatus, Retain: true })
            _previousStatus.TrySetResult(args.ApplicationMessage.ConvertPayloadToString() == MqttTopics.Online);
        if (args.ApplicationMessage.Topic == MqttTopics.HomeAssistantStatus && args.ApplicationMessage.ConvertPayloadToString() == "online")
            _work.Enqueue(() => _refresh = true);
        return Task.CompletedTask;
    }

    // Direct client publication avoids recursively connecting through the coordinator during its handshake.
    internal async Task BeforeOnlineAsync(IMqttClient client)
    {
        // Subscription acknowledgements can arrive before MQTTnet dispatches retained messages.
        // Status is subscribed last. A new broker has no previous status, so bound the wait.
        var previous = _previousStatus.Task;
        await Task.WhenAny(previous, Task.Delay(TimeSpan.FromSeconds(1)));
        _previousStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = _leases.GetStatus(MultiScenarioLocator.LocatingLeaseName);
        if (previous.IsCompletedSuccessfully && previous.Result &&
            owner is { IsOwned: false, InstanceId: not "nobody" } && owner.ExpiresAt > _time.GetUtcNow().UtcDateTime)
            return;
        foreach (var topic in _discoveredTopics.Values)
            await client.PublishStringAsync(topic + "/availability", MqttTopics.Offline, retain: true);
    }

    private TrackDecision Tracking(string id, string? name)
    {
        if (_settings.IsRetired(id)) return TrackDecision.NotTracked;
        var decision = _state.TrackingRules.ShouldTrack(id, name);
        if (!decision.Track && _settings.Get(id)?.HasAnchor == true && !_state.IsExcluded(id, name))
            return new TrackDecision(true);
        return decision;
    }

    internal void Receive(DeviceMessageEventArgs args, DateTimeOffset? received = null)
    {
        if (args.Retained || args.DeviceId.StartsWith("node:", StringComparison.OrdinalIgnoreCase)) return;
        _devices.TryGetValue(args.DeviceId, out var sensor);
        var known = sensor?.Device ?? _state.Devices.GetValueOrDefault(args.DeviceId);
        var name = !string.IsNullOrWhiteSpace(args.Payload.Name) ? args.Payload.Name : known?.AdvertisedName ?? known?.Name;
        if (known != null) known.AdvertisedName = name;
        var decision = Tracking(args.DeviceId, name);
        if (!decision.Track) return;
        if (sensor == null)
        {
            var device = _state.Devices.GetOrAdd(args.DeviceId, id => new Device(id, null, TimeSpan.FromSeconds(_state.Config?.Timeout ?? 30)) { Check = true });
            device.AdvertisedName = name;
            sensor = new SensorDevice(device);
            _devices.Add(device.Id, sensor);
        }
        if (args.Payload.Name is { } advertised &&
            (advertised.StartsWith("GVH5105_", StringComparison.OrdinalIgnoreCase)
                || advertised.StartsWith("Govee_H5105_", StringComparison.OrdinalIgnoreCase)))
            sensor.Device.IsGoveeH5105 = true;
        sensor.Device.Name = decision.ConfiguredName ?? _settings.Get(sensor.Device.Id)?.Name ?? name;
        var now = received ?? _time.GetUtcNow();
        Update("temperature", args.Payload.Temperature);
        Update("humidity", args.Payload.Humidity);
        Update("battery", args.Payload.Battery);

        void Update(string field, double? value)
        {
            if (value is not { } v || !double.IsFinite(v) || (field != "temperature" && (v < 0 || v > 100))
                || _suppressed.Contains(args.DeviceId + "/" + field)) return;
            if (!sensor.Fields.TryGetValue(field, out var publication))
                sensor.Fields.Add(field, publication = new Publication(AutoDiscovery.Sensor(sensor.Device, field, decision.SensorTimeoutSecs)));
            if (publication.Remove) return;
            sensor.Device.LastSeen = now.UtcDateTime;
            sensor.Device.Sensors[field] = new SensorReading(v, now, args.NodeId, true);
        }
    }

    private void Restore(PreviousDeviceDiscoveredEventArgs args)
    {
        if (args.AutoDiscover == null)
        {
            foreach (var (id, sensor) in _devices)
                foreach (var (field, publication) in sensor.Fields)
                    if (publication.Discovery.DiscoveryId == args.DiscoveryId && !publication.Remove)
                    {
                        publication.Remove = true;
                        _suppressed.Add(id + "/" + field);
                    }
            return;
        }

        var discovery = args.AutoDiscover;
        if (args.DeviceId is not { } idFromTopic || discovery.Message.StateTopic is not { } topic) return;
        var fieldName = topic[(topic.LastIndexOf('/') + 1)..];
        if (!_devices.TryGetValue(idFromTopic, out var entry))
        {
            var device = _state.Devices.GetValueOrDefault(idFromTopic) ?? new Device(idFromTopic, null,
                TimeSpan.FromSeconds(_state.Config?.Timeout ?? 30)) { Name = discovery.Message.Device?.Name, Check = true };
            if (Tracking(idFromTopic, device.Name).Track)
                device = _state.Devices.GetOrAdd(idFromTopic, device);
            if (discovery.Message.Device is { Manufacturer: "Govee", Model: "H5105" }) device.IsGoveeH5105 = true;
            _devices.Add(idFromTopic, entry = new SensorDevice(device));
        }
        // Our own retained config echo must not replace a live reading or refresh its deadline.
        if (!entry.Fields.ContainsKey(fieldName))
            entry.Fields.Add(fieldName, new Publication(discovery));
    }

    private void Remove(string id)
    {
        if (_devices.TryGetValue(id, out var entry))
            foreach (var publication in entry.Fields.Values) publication.Remove = true;
    }

    internal async Task TickAsync(bool ownsLease, bool force = false)
    {
        // Drain the reports already waiting. New arrivals belong to the next pass.
        for (var remaining = _work.Count; remaining > 0 && _work.TryDequeue(out var work); remaining--)
            work();

        var publish = ownsLease && !_mqtt.IsReadOnly;
        var connectionVersion = _mqtt.ConnectionVersion;
        var refresh = force || _refresh || _connectionVersion != connectionVersion;
        foreach (var (id, entry) in _devices.ToArray())
        {
            var advertised = entry.Device.AdvertisedName ?? entry.Device.Name;
            var decision = Tracking(id, advertised);
            var name = decision.ConfiguredName ?? _settings.Get(id)?.Name ?? advertised;
            if (decision.Track && name != null) entry.Device.Name = name;
            foreach (var (field, publication) in entry.Fields.ToArray())
            {
                if (publication.Remove || !decision.Track)
                {
                    entry.Device.Sensors.TryRemove(field, out _);
                    if (!publish) continue;
                    await publication.Discovery.Delete(_mqtt);
                    await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(id, field), null, true);
                    await _mqtt.EnqueueAsync(MqttTopics.SensorState(id, field), null, true);
                    entry.Fields.Remove(field);
                    continue;
                }

                entry.Device.Sensors.TryGetValue(field, out var sample);
                var fresh = sample != null && _time.GetUtcNow() - sample.LastReceived < TimeSpan.FromSeconds(decision.SensorTimeoutSecs);
                if (sample != null && sample.Available != fresh)
                    entry.Device.Sensors[field] = sample with { Available = fresh };
                if (publish)
                    await PublishField(entry.Device, field, publication, fresh ? sample : null, decision.SensorTimeoutSecs, refresh);
            }
            if (entry.Fields.Count == 0) _devices.Remove(id);
        }
        _connectionVersion = connectionVersion;
        _refresh = !publish;
    }

    private async Task PublishField(Device device, string field, Publication publication, SensorReading? sample, int timeout, bool refresh)
    {
        publication.Discovery.Message.ExpireAfter = timeout;
        if (refresh) publication.Discovery.Invalidate();
        if (sample == null && (publication.Online != false || refresh))
        {
            await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(device.Id, field), MqttTopics.Offline, true);
            publication.Online = false;
        }
        await publication.Discovery.Send(_mqtt, device);
        if (sample == null) return;

        var now = _time.GetUtcNow();
        var heartbeat = TimeSpan.FromSeconds(Math.Min(30, timeout / 2.0));
        if (refresh || publication.PublishedValue != sample.Value || publication.Online != true || now - publication.Published >= heartbeat)
        {
            await _mqtt.EnqueueAsync(MqttTopics.SensorState(device.Id, field), sample.Value.ToString("G", CultureInfo.InvariantCulture));
            publication.PublishedValue = sample.Value;
            publication.Published = now;
        }
        if (publication.Online != true || refresh)
        {
            await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(device.Id, field), MqttTopics.Online, true);
            publication.Online = true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await TickAsync(_leases.HasLease(MultiScenarioLocator.LocatingLeaseName));
                    await Task.Delay(500, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Sensor processing failed; retrying");
                    await Task.Delay(1000, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            _mqtt.DeviceMessageReceivedAsync -= OnMessage;
            _mqtt.PreviousDeviceDiscovered -= OnDiscovery;
            _mqtt.MqttMessageReceivedAsync -= OnRawMessage;
            _mqtt.PreparingConnectionAsync -= BeforeOnlineAsync;
        }
    }
}
