using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace ESPresense.Services;

/// <param name="loggerFactory">Supplied by DI. Also logs the discovery entries of the devices this tracker creates.</param>
public class DeviceTracker(State state, IMqttCoordinator mqtt, TelemetryService tele, GlobalEventDispatcher globalEventDispatcher, DeviceSettingsStore deviceSettingsStore, ILoggerFactory loggerFactory) : BackgroundService
{
    /// <summary>For tests and tools that build a DeviceTracker by hand: its loggers discard everything.</summary>
    public DeviceTracker(State state, IMqttCoordinator mqtt, TelemetryService tele, GlobalEventDispatcher globalEventDispatcher, DeviceSettingsStore deviceSettingsStore)
        : this(state, mqtt, tele, globalEventDispatcher, deviceSettingsStore, NullLoggerFactory.Instance)
    {
    }

    private readonly ILogger<DeviceTracker> _logger = loggerFactory.CreateLogger<DeviceTracker>();
    private readonly ILogger<AutoDiscovery> _discoveryLogger = loggerFactory.CreateLogger<AutoDiscovery>();

    // Coalescing work sets: a device heard by N nodes is marked N times but processed/located once per pass.
    private readonly DirtyDeviceSet _toProcess = new();
    internal sealed record LocateWork(Device Device, DeviceToNode[]? Readings);
    private readonly DirtyDeviceSet _toLocate = new();
    private readonly Dictionary<string, LocateWork> _released = new(StringComparer.OrdinalIgnoreCase);
    private readonly RangeRounds _rounds = new();

    // Discovery ids whose retained config we cleared ourselves (untrack). The clear echoes back through our own
    // subscription and must not be mistaken for an external delete. Entries expire after SelfClearTtl.
    private readonly ConcurrentDictionary<string, DateTime> _selfClearedDiscoveryIds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SelfClearTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Attaches MQTT event handlers to manage device discovery, messages and attributes, then runs background processing loops.
    /// </summary>
    /// <param name="stoppingToken">Cancellation token that stops the background processing tasks.</param>
    /// <remarks>
    /// - Subscribes handlers to MQTT events to:
    ///   - Forward raw device messages to the global event dispatcher.
    ///   - Count malformed messages in telemetry.
    ///   - Handle discovery and deletion of device_tracker autodiscovery entries (creates Device entries for discovered trackers).
    ///   - Process incoming device messages: update node and device state, telemetry counters, and enqueue devices for processing or locating.
    ///   - Restore a device's LastSeen from attributes when available.
    /// - Starts and awaits two long-running background tasks: ProcessDevicesAsync and CheckIdleDevicesAsync, which consume internal dirty sets to evaluate and locate devices.
    /// </remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        mqtt.DeviceMessageReceivedAsync += (e) =>
        {
            globalEventDispatcher.OnDeviceMessageReceived(e);
            return Task.CompletedTask;
        };

        mqtt.MqttMessageMalformed += (s, e) => { tele.IncrementMalformedMessages(); };

        mqtt.PreviousDeviceDiscovered += (s, arg) => OnPreviousDeviceDiscovered(arg);
        mqtt.DeviceMessageReceivedAsync += OnDeviceMessageReceivedAsync;

        // Handle device attributes to restore LastSeen values
        mqtt.DeviceAttributesReceivedAsync += async arg =>
        {
            if (state.Devices.TryGetValue(arg.DeviceId, out var device))
            {
                // Check if the attributes contain last_seen
                if (arg.Attributes.TryGetValue("last_seen", out var lastSeenObj) && lastSeenObj != null)
                {
                    try
                    {
                        var lastSeen = ReadLastSeen(lastSeenObj);

                        if (device.LastSeen == null)
                        {
                            device.LastSeen = lastSeen;
                            _logger.LogInformation("Restored Last Seen for device {DeviceId} to {LastSeen}", arg.DeviceId, lastSeen);
                        }
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to parse last_seen for device {DeviceId}", arg.DeviceId); }
                }
            }
        };

        // Start background tasks to process devices asynchronously
        var processTask = ProcessDevicesAsync(stoppingToken);
        var idleCheckTask = CheckIdleDevicesAsync(stoppingToken);

        await Task.WhenAll(processTask, idleCheckTask, WakeRoundsAsync(stoppingToken));
    }

    private async Task WakeRoundsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        while (await timer.WaitForNextTickAsync(ct))
            _rounds.WakeDue(state, _toProcess, Environment.TickCount64);
    }

    /// <summary>
    /// Handles a Home Assistant discovery message previously published by the companion: creates a tracked
    /// device for a device_tracker entry, or removes the device when the retained message was cleared.
    /// </summary>
    internal void OnPreviousDeviceDiscovered(PreviousDeviceDiscoveredEventArgs arg)
    {
        if (arg.AutoDiscover == null)
        {
            // A stale entry had no echo (e.g. read-only mode publishes nothing), so this clear is a real external one.
            if (_selfClearedDiscoveryIds.TryRemove(arg.DiscoveryId, out var clearedAt) && DateTime.UtcNow - clearedAt <= SelfClearTtl)
            {
                // Echo of the clear we published when the device stopped being tracked; the device stays.
                _logger.LogDebug("Ignoring our own discovery clear for {DiscoveryId}", arg.DiscoveryId);
                return;
            }

            // The retained discovery message was cleared externally: remove the device it advertised. The topic
            // only carries the discovery id, so resolve the device through the discovery entries it published.
            var deviceId = arg.DeviceId ?? FindDeviceIdByDiscoveryId(arg.DiscoveryId);
            if (deviceId != null && state.Devices.TryRemove(deviceId, out var removedDevice))
            {
                _logger.LogInformation("[-] Removed device: {Device} (disc)", removedDevice);
                tele.UpdateDevicesCount(state.Devices.Count);
                globalEventDispatcher.OnDeviceRemoved(removedDevice.Id);
            }
            else
            {
                _logger.LogDebug("Device not found for deletion: {DiscoveryId}", arg.DiscoveryId);
            }
            return;
        }

        var autoDiscover = arg.AutoDiscover;
        if (autoDiscover.Component != "device_tracker")
        {
            _logger.LogDebug("Ignoring, component isn't device_tracker ({Component})", autoDiscover.Component);
            return;
        }
        var discoveredId = arg.DeviceId ?? autoDiscover.Message?.StateTopic?.Split("/").Last();
        if (discoveredId == null) return;
        bool isNode = discoveredId.StartsWith("node:");
        if (isNode) return;

        // Discovery is how an excluded device comes back from the dead: we hold no state across
        // restarts, so we rebuild from retained discovery messages -- including ones we published
        // before the device was excluded. Creating it here with Track=true republishes it to Home
        // Assistant, and only the next check untracks and deletes it again, so every restart
        // resurrects the entity it just removed. Honour the exclusion before it exists.
        if (state.IsExcluded(discoveredId, autoDiscover.Message?.Name))
        {
            _logger.LogDebug("Ignoring excluded device {DeviceId} (disc)", discoveredId);
            return;
        }

        state.Devices.GetOrAdd(discoveredId, id =>
        {
            var d = new Device(id, autoDiscover.DiscoveryId, TimeSpan.FromSeconds(state.Config?.Timeout ?? 30), _discoveryLogger) { Name = autoDiscover.Message?.Name, Track = true, Check = true, LastCalculated = DateTime.UtcNow };
            d.KalmanFilter.Settings = state.KalmanSettings;
            foreach (var scenario in state.ScenarioFactory.Create(d)) d.Scenarios.Add(scenario);
            _logger.LogInformation("[+] Track: {Device} (disc)", d);
            return d;
        });
    }

    private string? FindDeviceIdByDiscoveryId(string discoveryId)
    {
        return state.Devices.Values
            .FirstOrDefault(d => d.HassAutoDiscovery.Any(ad => ad.Component == "device_tracker" && string.Equals(ad.DiscoveryId, discoveryId, StringComparison.OrdinalIgnoreCase)))
            ?.Id;
    }

    /// <summary>
    /// Records that we are about to clear the retained discovery config for <paramref name="discoveryId"/>, so the
    /// echo of that clear is not treated as an external delete. Stale entries are pruned on every insert.
    /// </summary>
    internal void RememberSelfClear(string discoveryId, DateTime? clearedAt = null)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in _selfClearedDiscoveryIds)
        {
            if (now - entry.Value > SelfClearTtl)
                _selfClearedDiscoveryIds.TryRemove(entry.Key, out _);
        }
        _selfClearedDiscoveryIds[discoveryId] = clearedAt ?? now;
    }

    /// <summary>
    /// Handles a device (or node-as-transmitter) measurement from a node and marks the device for processing.
    /// </summary>
    internal Task OnDeviceMessageReceivedAsync(DeviceMessageEventArgs arg)
    {
        bool isNode = arg.DeviceId.StartsWith("node:");

        var rx = state.Nodes.GetOrAdd(arg.NodeId, id =>
        {
            if (tele.AddUnknownNode(id))
                _logger.LogWarning("Unknown node {NodeId}", id);
            return new Node(id, NodeSourceType.Discovered);
        });

        if (isNode && state.Nodes.TryGetValue(arg.DeviceId.Substring(5), out var tx))
        {
            rx.Nodes.GetOrAdd(tx.Id, f => new NodeToNode(tx, rx)).ReadMessage(arg.Payload);
            if (tx is { HasLocation: true, Stationary: true })
            {
                if (rx is { HasLocation: true, Stationary: true }) // both nodes are stationary
                    tx.RxNodes.GetOrAdd(arg.NodeId, f => new RxNode { Tx = tx, Rx = rx }).ReadMessage(arg.Payload);
            }
            else isNode = false; // if transmitter is not stationary, treat it as a device
        }
        else isNode = false; // if transmitter is not configured, treat it as a device

        if (!isNode)
        {
            if (rx.HasLocation)
            {
                tele.IncrementMessages();
                var device = state.Devices.GetOrAdd(arg.DeviceId, id =>
                {
                    var d = new Device(id, null, TimeSpan.FromSeconds(state.Config?.Timeout ?? 30), _discoveryLogger) { Check = true };
                    d.KalmanFilter.Settings = state.KalmanSettings;
                    foreach (var scenario in state.ScenarioFactory.Create(d)) d.Scenarios.Add(scenario);
                    return d;
                });
                tele.UpdateDevicesCount(state.Devices.Count);
                lock (device.RoundGate)
                {
                    var moved = device.Nodes.GetOrAdd(arg.NodeId, f => new DeviceToNode(device, rx)).ReadMessage(arg.Payload);
                    if (moved) tele.IncrementMoved();
                    if ((device.Track || device.Check) && !device.IsAnchored && device.Scenarios.Any(s => s.IsMultiFloor))
                        _rounds.Receive(device, rx, Environment.TickCount64, DateTime.UtcNow);
                }
                _toProcess.Mark(device.Id);
            }
            else
            {
                tele.IncrementSkipped();
            }
        }
        return Task.CompletedTask;
    }

    private async Task ProcessDevicesAsync(CancellationToken stoppingToken)
    {
        await foreach (var deviceId in _toProcess.ReadAllAsync(stoppingToken))
        {
            if (stoppingToken.IsCancellationRequested) break;
            if (!state.Devices.TryGetValue(deviceId, out var device)) continue; // removed while pending
            var trackChanged = await CheckDeviceAsync(device);
            lock (device.RoundGate)
            {
                if (_rounds.ShouldWait(device, Environment.TickCount64)) continue;
                if (device.Track)
                {
                    MarkForLocate(device);
                    continue;
                }
            }
            globalEventDispatcher.OnDeviceChanged(device, trackChanged);
        }
    }

    private async Task CheckIdleDevicesAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

            MarkIdleDevices(DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Queues every tracked device that has never been located, or was last located more than its timeout ago,
    /// so it gets re-evaluated (and, if still tracked, re-located) even when no node is reporting it.
    /// </summary>
    internal void MarkIdleDevices(DateTime now)
    {
        foreach (var device in state.Devices.Values)
        {
            if (device.Track
                && (device.LastCalculated is null || now - device.LastCalculated.Value > device.Timeout))
            {
                _toProcess.Mark(device.Id);
            }
        }
    }

    private async Task<bool> CheckDeviceAsync(Device device)
    {
        var wasTracked = device.Track;
        var settings = deviceSettingsStore.Get(device.Id);
        if ((settings?.HasAnchor ?? false) && !device.IsAnchored)
        {
            // Apply anchor settings to device
            deviceSettingsStore.ApplyToDevice(device.Id, settings);

            // Only take the fast-path if device actually has a valid anchor after applying
            if (device.IsAnchored)
            {
                device.Track = true;
                device.Check = false;
                if (!wasTracked)
                {
                    tele.UpdateTrackedDevices(state.Devices.Values.Count(a => a.Track));
                    _logger.LogInformation("[+] Track {Device} (anchored)", device);
                    foreach (var ad in device.HassAutoDiscovery)
                        await ad.Send(mqtt);
                    return true;
                }
                return false;
            }
            else
            {
                _logger.LogWarning("Anchor failed to apply for device {DeviceId} - falling back to normal tracking", device.Id);
            }
            // If anchor failed to apply, fall through to normal tracking logic
        }

        if (device.Check)
        {
            _logger.LogDebug("Checking {Device}", device);
            var decision = state.TrackingRules.ShouldTrack(device.Id, device.Name);
            if (decision.ConfiguredName != null) device.Name = decision.ConfiguredName;
            device.Track = decision.Track;
            device.Check = false;
        }
        if (device.Track != wasTracked)
        {
            tele.UpdateTrackedDevices(state.Devices.Values.Count(a => a.Track));
            if (device.Track)
            {
                _logger.LogInformation("[+] Track {Device}", device);
                foreach (var ad in device.HassAutoDiscovery)
                    await ad.Send(mqtt);
            }
            else
            {
                _logger.LogInformation("[-] Track {Device}", device);
                foreach (var ad in device.HassAutoDiscovery)
                {
                    RememberSelfClear(ad.DiscoveryId);
                    await ad.Delete(mqtt);
                }
            }
            return true;
        }
        return false;
    }

    internal async IAsyncEnumerable<LocateWork> GetConsumingEnumerable([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var id in _toLocate.ReadAllAsync(cancellationToken))
        {
            LocateWork? work;
            lock (_released) _released.Remove(id, out work);
            if (work != null && CanLocate(work.Device)) yield return work;
        }
    }

    internal bool CanLocate(Device device)
    {
        if (!state.Devices.TryGetValue(device.Id, out var current) || current != device || !device.Track) return false;
        if (!device.Check) return true;
        _toProcess.Mark(device.Id);
        return false;
    }

    internal void MarkForLocate(Device device)
    {
        var readings = device.Scenarios.Any(s => s.IsMultiFloor) ? device.CurrentReadings() : null;
        lock (_released)
        {
            if (!CanLocate(device)) return;
            _released[device.Id] = new LocateWork(device, readings);
            _toLocate.Mark(device.Id);
        }
    }

    internal void Retry(LocateWork work)
    {
        lock (_released)
        {
            if (CanLocate(work.Device) && _released.TryAdd(work.Device.Id, work))
                _toLocate.Mark(work.Device.Id);
        }
    }

    /// <summary>Number of devices currently queued for locating.</summary>
    internal int PendingLocateCount => _toLocate.Count;

    /// <summary>Number of devices currently queued for processing.</summary>
    internal int PendingProcessCount => _toProcess.Count;

    /// <summary>
    /// The <c>last_seen</c> attribute the Companion published (an ISO 8601 string, see <see cref="DeviceReport.AttributesJson"/>),
    /// as <see cref="DeviceAttributesHandler"/> hands it over: a <see cref="JsonElement"/>. An ISO string keeps its kind
    /// (<c>Z</c> is UTC, an offset becomes local time, none is unspecified) as Newtonsoft's parse did; any other string
    /// falls back to <see cref="DateTime.TryParse(string?, out DateTime)"/>. Anything else is null.
    /// </summary>
    internal static DateTime? ReadLastSeen(object? value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.String } element)
        {
            if (element.TryGetDateTime(out var iso)) return iso;
            value = element.GetString();
        }

        return value is string text && DateTime.TryParse(text, out var parsed) ? parsed : null;
    }
}
