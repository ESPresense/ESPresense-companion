using System.Globalization;
using System.Threading.Channels;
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
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, SensorDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _suppressed = new(StringComparer.OrdinalIgnoreCase);
    private LeaseHandle? _lease;
    private long _connectionVersion = -1;
    private bool _refresh;
    private volatile bool _companionOnline;

    private sealed class SensorDevice(Device device)
    {
        public Device Device { get; set; } = device;
        public Dictionary<string, Reading> Fields { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Reading(AutoDiscovery discovery)
    {
        public AutoDiscovery Discovery { get; } = discovery;
        public double? Value;
        public DateTimeOffset Received;
        public string? Receiver;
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
        config.ConfigChanged += (_, _) => Queue(() => { _suppressed.Clear(); return Task.CompletedTask; });
        events.DeviceRemoved += (_, e) => Queue(() => RemoveAsync(e.DeviceId));
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _mqtt.DeviceMessageReceivedAsync += OnMessage;
        _mqtt.PreviousDeviceDiscovered += OnDiscovery;
        _mqtt.MqttMessageReceivedAsync += OnRawMessage;
        _mqtt.PreparingConnectionAsync += BeforeOnlineAsync;
        return base.StartAsync(cancellationToken);
    }

    private void Queue(Func<Task> work) => _work.Writer.TryWrite(work);

    private Task OnMessage(DeviceMessageEventArgs args)
    {
        if (!args.Retained && (args.Payload.Temperature.HasValue || args.Payload.Humidity.HasValue || args.Payload.Battery.HasValue)
            && Enrollment(args.DeviceId, args.Payload.Name) != null)
        {
            var received = _time.GetUtcNow();
            Queue(() => ReceiveAsync(args, received));
        }
        return Task.CompletedTask;
    }

    private void OnDiscovery(object? sender, PreviousDeviceDiscoveredEventArgs args)
    {
        if (args.Component == "sensor") Queue(() => RestoreAsync(args));
    }

    internal Task OnRawMessage(MqttApplicationMessageReceivedEventArgs args)
    {
        if (args.ApplicationMessage.Topic == MqttTopics.CompanionStatus)
            _companionOnline = args.ApplicationMessage.ConvertPayloadToString() == MqttTopics.Online;
        if (args.ApplicationMessage.Topic == MqttTopics.HomeAssistantStatus && args.ApplicationMessage.ConvertPayloadToString() == "online")
            Queue(() => { _refresh = true; return Task.CompletedTask; });
        return Task.CompletedTask;
    }

    // Direct client publication avoids recursively connecting through the coordinator during its handshake.
    internal async Task BeforeOnlineAsync(IMqttClient client)
    {
        var owner = _leases.GetStatus("sensors");
        if (_companionOnline && owner is { IsOwned: false } && owner.InstanceId != "nobody" && owner.ExpiresAt > _time.GetUtcNow().UtcDateTime)
            return;
        var ids = (_state.Config?.Devices ?? [])
            .Where(c => c.Sensors && !string.IsNullOrWhiteSpace(c.Id))
            .Select(c => _settings.Get(c.Id!)?.Id ?? c.Id!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var id in ids)
            foreach (var field in AutoDiscovery.SensorFields)
                await client.PublishStringAsync(MqttTopics.SensorAvailability(id, field), MqttTopics.Offline, retain: true);
    }

    private ConfigDevice? Enrollment(string id, string? name)
    {
        if (_state.IsExcluded(id, name) || _settings.IsRetired(id)) return null;
        var config = (_state.Config?.Devices ?? []).FirstOrDefault(c => c.Sensors && c.SensorTimeoutSecs > 0
            && (string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)
                || (c.Id != null && string.Equals(_settings.Get(c.Id)?.Id, id, StringComparison.OrdinalIgnoreCase))));
        return config != null && !_state.IsExcluded(id, config.Name ?? _settings.Get(id)?.Name ?? name) ? config : null;
    }

    internal Task ReceiveAsync(DeviceMessageEventArgs args, DateTimeOffset? received = null)
    {
        if (args.Retained || args.DeviceId.StartsWith("node:", StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        var config = Enrollment(args.DeviceId, args.Payload.Name);
        if (config == null) return Task.CompletedTask;
        if (!_devices.TryGetValue(args.DeviceId, out var sensor))
        {
            var device = _state.Devices.GetOrAdd(args.DeviceId, id => new Device(id, null, TimeSpan.FromSeconds(_state.Config?.Timeout ?? 30)) { Check = true });
            sensor = new SensorDevice(device);
            _devices.Add(args.DeviceId, sensor);
        }
        sensor.Device = _state.Devices.GetOrAdd(args.DeviceId, sensor.Device);
        if (args.Payload.Name is { } advertised &&
            (advertised.StartsWith("GVH5105_", StringComparison.OrdinalIgnoreCase)
                || advertised.StartsWith("Govee_H5105_", StringComparison.OrdinalIgnoreCase)))
            sensor.Device.IsGoveeH5105 = true;
        sensor.Device.Name = config.Name ?? _settings.Get(args.DeviceId)?.Name ?? args.Payload.Name ?? sensor.Device.Name;
        var now = received ?? _time.GetUtcNow();
        Update("temperature", args.Payload.Temperature);
        Update("humidity", args.Payload.Humidity);
        Update("battery", args.Payload.Battery);
        return Task.CompletedTask;

        void Update(string field, double? value)
        {
            if (value is not { } v || !double.IsFinite(v) || (field != "temperature" && (v < 0 || v > 100))
                || _suppressed.Contains(args.DeviceId + "/" + field)) return;
            if (!sensor.Fields.TryGetValue(field, out var reading))
                sensor.Fields.Add(field, reading = new Reading(AutoDiscovery.Sensor(sensor.Device, field, config.SensorTimeoutSecs)));
            if (reading.Remove) return;
            reading.Value = v;
            reading.Received = now;
            reading.Receiver = args.NodeId;
            reading.Remove = false;
            sensor.Device.LastSeen = now.UtcDateTime;
            sensor.Device.Sensors[field] = new SensorReading(v, now, args.NodeId, true);
        }
    }

    internal Task RestoreAsync(PreviousDeviceDiscoveredEventArgs args)
    {
        if (args.Component != "sensor") return Task.CompletedTask;
        if (args.AutoDiscover == null)
        {
            foreach (var (id, sensor) in _devices)
                foreach (var (field, reading) in sensor.Fields)
                    if (reading.Discovery.DiscoveryId == args.DiscoveryId && !reading.Remove)
                    {
                        reading.Remove = true;
                        _suppressed.Add(id + "/" + field);
                    }
            return Task.CompletedTask;
        }

        var discovery = args.AutoDiscover;
        var idFromTopic = AutoDiscovery.DeviceIdFromStateTopic("sensor", discovery.Message.StateTopic);
        if (idFromTopic == null) return Task.CompletedTask;
        var fieldName = discovery.Message.StateTopic!.Split('/').Last();
        if (!_devices.TryGetValue(idFromTopic, out var entry))
        {
            var device = _state.Devices.GetValueOrDefault(idFromTopic) ?? new Device(idFromTopic, null,
                TimeSpan.FromSeconds(_state.Config?.Timeout ?? 30)) { Name = discovery.Message.Device?.Name };
            if (discovery.Message.Device is { Manufacturer: "Govee", Model: "H5105" }) device.IsGoveeH5105 = true;
            _devices.Add(idFromTopic, entry = new SensorDevice(device));
        }
        // Our own retained config echo must not replace a live reading or refresh its deadline.
        if (!entry.Fields.ContainsKey(fieldName))
            entry.Fields.Add(fieldName, new Reading(discovery) { Remove = Enrollment(idFromTopic, entry.Device.Name) == null });
        return Task.CompletedTask;
    }

    internal Task RemoveAsync(string id)
    {
        if (_devices.TryGetValue(id, out var entry))
            foreach (var reading in entry.Fields.Values) reading.Remove = true;
        return Task.CompletedTask;
    }

    internal async Task TickAsync(bool ownsLease, bool force = false)
    {
        if (!ownsLease || _mqtt.IsReadOnly) return;
        var now = _time.GetUtcNow();
        var refresh = force || _refresh || _connectionVersion != _mqtt.ConnectionVersion;
        _connectionVersion = _mqtt.ConnectionVersion;
        _refresh = false;
        foreach (var (id, entry) in _devices.ToArray())
        {
            var config = Enrollment(id, entry.Device.Name);
            foreach (var (field, reading) in entry.Fields.ToArray())
            {
                if (reading.Remove || config == null)
                {
                    // Remove from the map before the broker's empty-config echo can arrive.
                    await reading.Discovery.Delete(_mqtt);
                    await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(id, field), null, true);
                    await _mqtt.EnqueueAsync(MqttTopics.SensorState(id, field), null, true);
                    entry.Fields.Remove(field);
                    entry.Device.Sensors.TryRemove(field, out _);
                    continue;
                }
                var name = config.Name ?? _settings.Get(id)?.Name;
                if (name != null) entry.Device.Name = name;
                reading.Discovery.Message.Device = AutoDiscovery.DeviceMetadata(entry.Device);
                reading.Discovery.Message.ExpireAfter = config.SensorTimeoutSecs;
                var online = reading.Value.HasValue && now - reading.Received < TimeSpan.FromSeconds(config.SensorTimeoutSecs);
                if (reading.Value.HasValue && reading.Receiver != null)
                    entry.Device.Sensors[field] = new SensorReading(reading.Value.Value, reading.Received, reading.Receiver, online);
                if (refresh) reading.Discovery.Invalidate();
                // A restored entity starts offline, even if its retained availability said online.
                if (!online && (reading.Online != false || refresh))
                {
                    await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(id, field), MqttTopics.Offline, true);
                    reading.Online = false;
                }
                await reading.Discovery.Send(_mqtt);
                if (online)
                {
                    var heartbeat = TimeSpan.FromSeconds(Math.Min(30, config.SensorTimeoutSecs / 2.0));
                    if (refresh || reading.PublishedValue != reading.Value || reading.Online != true || now - reading.Published >= heartbeat)
                    {
                        await _mqtt.EnqueueAsync(MqttTopics.SensorState(id, field), reading.Value!.Value.ToString("G", CultureInfo.InvariantCulture));
                        reading.PublishedValue = reading.Value;
                        reading.Published = now;
                    }
                    if (reading.Online != true || refresh)
                    {
                        await _mqtt.EnqueueAsync(MqttTopics.SensorAvailability(id, field), MqttTopics.Online, true);
                        reading.Online = true;
                    }
                }
            }
            if (entry.Fields.Count == 0) _devices.Remove(id);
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
                    // Bound one batch so incoming radio traffic cannot starve expiry and heartbeat publication.
                    for (var i = 0; i < 256 && _work.Reader.TryRead(out var work); i++)
                        await work();
                    if (_mqtt.IsReadOnly || (_devices.Count == 0 && !(_state.Config?.Devices ?? []).Any(c => c.Sensors)))
                        await Task.Delay(1000, stoppingToken);
                    else
                    {
                        if (_lease == null || !_lease.HasLease())
                        {
                            if (_lease != null) await _lease.DisposeAsync();
                            _lease = await _leases.AcquireAsync("sensors", TimeSpan.FromSeconds(1), stoppingToken);
                        }
                        try { await TickAsync(_lease?.HasLease() == true); }
                        catch (Exception ex) { _logger.LogWarning(ex, "Sensor publication failed; retrying"); }
                        var interval = (_state.Config?.Devices ?? []).Where(c => c.Sensors && c.SensorTimeoutSecs > 0)
                            .Select(c => Math.Min(1.0, c.SensorTimeoutSecs / 2.0)).DefaultIfEmpty(1).Min();
                        await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken);
                    }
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
            if (_lease != null) await _lease.DisposeAsync();
            _mqtt.DeviceMessageReceivedAsync -= OnMessage;
            _mqtt.PreviousDeviceDiscovered -= OnDiscovery;
            _mqtt.MqttMessageReceivedAsync -= OnRawMessage;
            _mqtt.PreparingConnectionAsync -= BeforeOnlineAsync;
        }
    }
}
