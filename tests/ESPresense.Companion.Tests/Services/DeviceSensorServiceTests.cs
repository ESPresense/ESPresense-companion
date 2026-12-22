using System.Text.Json;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;

namespace ESPresense.Companion.Tests.Services;

public class DeviceSensorServiceTests
{
    private const string Id = "name:gvh5105_1128";
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private Clock _clock = null!;
    private ConfigLoader _loader = null!;
    private State _state = null!;
    private Config _config = null!;
    private Mock<IMqttCoordinator> _mqtt = null!;
    private Mock<DeviceSettingsStore> _settings = null!;
    private Mock<ILeaseService> _leases = null!;
    private DeviceSensorService _service = null!;
    private readonly List<(string Topic, string? Payload, bool Retain)> _sent = [];
    private string _directory = null!;

    [SetUp]
    public void Setup()
    {
        _sent.Clear();
        _clock = new Clock();
        _directory = Path.Combine(Path.GetTempPath(), "companion-sensor-" + Guid.NewGuid());
        Directory.CreateDirectory(_directory);
        _loader = new ConfigLoader(_directory);
        _mqtt = new Mock<IMqttCoordinator>();
        _mqtt.SetupGet(m => m.DiscoveryTopic).Returns("homeassistant");
        _mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Callback<string, string?, bool>((t, p, r) => _sent.Add((t, p, r))).Returns(Task.CompletedTask);
        _state = new State(_loader, new NodeTelemetryStore(_mqtt.Object));
        _config = new Config { Devices = [new ConfigDevice { Id = Id, SensorTimeoutSecs = 10 }] };
        _state.Apply(_config);
        _settings = new Mock<DeviceSettingsStore>(_mqtt.Object, _state);
        _leases = new Mock<ILeaseService>();
        _service = new DeviceSensorService(_mqtt.Object, _state, _settings.Object, _leases.Object,
            _loader, new GlobalEventDispatcher(), NullLogger<DeviceSensorService>.Instance, _clock);
    }

    [TearDown]
    public void Cleanup()
    {
        _service.Dispose();
        _loader.Dispose();
        Directory.Delete(_directory, true);
    }

    private void Report(string node = "a", double? temp = 21.6, double? rh = 47.5, double? batt = 100,
        string id = Id, bool retained = false) => _service.Receive(new DeviceMessageEventArgs
        {
            DeviceId = id, NodeId = node, Retained = retained,
            Payload = new DeviceMessage { Name = id == Id ? "GVH5105_1128" : "GVH5105_3D93",
                Temperature = temp, Humidity = rh, Battery = batt }
        });

    private string? Last(string topic) => _sent.LastOrDefault(s => s.Topic == topic).Payload;
    private string? Value(string field) => Last(MqttTopics.SensorState(Id, field));
    private string? Availability(string field) => Last(MqttTopics.SensorAvailability(Id, field));
    private List<JsonDocument> Configs() => _sent.Where(s => s.Topic.EndsWith("/config") && s.Payload != null)
        .Select(s => JsonDocument.Parse(s.Payload!)).ToList();

    [Test]
    public async Task ReceiversMerge_EntitiesShareTrackerDevice_EvenBeforeLocationIsKnown()
    {
        Report("a");
        Report("b", temp: 22);
        await _service.TickAsync(true);
        var sensor = _state.Devices[Id];
        Assert.Multiple(() =>
        {
            Assert.That(Value("temperature"), Is.EqualTo("22"));
            Assert.That(Value("humidity"), Is.EqualTo("47.5"));
            Assert.That(Configs(), Has.Count.EqualTo(3));
            Assert.That(sensor.Scenarios, Is.Empty);
            Assert.That(_state.ShouldTrack(sensor), Is.True);
        });
        await sensor.HassAutoDiscovery.Single().Send(_mqtt.Object);
        var configs = Configs();
        Assert.That(configs.Select(c => c.RootElement.GetProperty("device").GetProperty("identifiers")[0].GetString()).Distinct(),
            Is.EqualTo(new[] { "espresense-" + Id }));
        Assert.That(configs.Select(c => c.RootElement.GetProperty("unique_id").GetString()).Distinct().Count(), Is.EqualTo(4));
        Assert.That(configs.All(c => c.RootElement.GetProperty("device").GetProperty("manufacturer").GetString() == "Govee"), Is.True);
        Assert.That(configs.All(c => !c.RootElement.GetProperty("device").TryGetProperty("sw_version", out _)), Is.True);
        Assert.That(_sent.Where(s => s.Topic.Contains("/sensors/") && !s.Topic.EndsWith("availability")).All(s => !s.Retain), Is.True);
    }

    [Test]
    public void SensorCreatedDevice_IsQueuedForTrackingEvaluation()
    {
        Report();
        Assert.That(_state.Devices[Id].Check, Is.True);
    }

    [Test]
    public async Task DifferentGoveesRemainSeparate()
    {
        const string second = "name:gvh5105_3d93";
        _config.Devices = [.._config.Devices, new ConfigDevice { Id = second }];
        _state.Apply(_config);
        Report();
        Report(id: second, temp: 18);
        await _service.TickAsync(true);
        Assert.That(Configs(), Has.Count.EqualTo(6));
        Assert.That(Configs().Select(c => c.RootElement.GetProperty("device").GetProperty("identifiers")[0].GetString()).Distinct().Count(), Is.EqualTo(2));
    }

    [Test]
    public async Task ExpiryIsPerField_HeartbeatDoesNotRefreshReception_AndLiveRecoveryWorks()
    {
        Report();
        await _service.TickAsync(true);
        _clock.Now += TimeSpan.FromSeconds(6);
        await _service.TickAsync(true);
        Assert.That(_sent.Count(s => s.Topic == MqttTopics.SensorState(Id, "temperature")), Is.EqualTo(2));
        Report(temp: null, rh: null, batt: 90);
        _clock.Now += TimeSpan.FromSeconds(5);
        await _service.TickAsync(true);
        Assert.Multiple(() =>
        {
            Assert.That(Availability("temperature"), Is.EqualTo("offline"));
            Assert.That(Availability("humidity"), Is.EqualTo("offline"));
            Assert.That(Availability("battery"), Is.EqualTo("online"));
            Assert.That(Value("battery"), Is.EqualTo("90"));
        });
        Report("c", temp: 0, rh: 0, batt: 0);
        await _service.TickAsync(true);
        Assert.That(Value("temperature"), Is.EqualTo("0"));
        Assert.That(Value("humidity"), Is.EqualTo("0"));
        Assert.That(Value("battery"), Is.EqualTo("0"));
        Assert.That(Availability("temperature"), Is.EqualTo("online"));
    }

    [Test]
    public async Task InvalidValuesAndRetainedReplayDoNotCreateFreshReadings()
    {
        Report(retained: true);
        Report(temp: double.NaN, rh: 101, batt: -1);
        await _service.TickAsync(true);
        Assert.That(Configs(), Is.Empty);
        Assert.That(Value("temperature"), Is.Null);
        Report(temp: -10, rh: 0, batt: 0);
        await _service.TickAsync(true);
        _clock.Now += TimeSpan.FromSeconds(9);
        Report(retained: true, temp: 50);
        Report(temp: double.PositiveInfinity, rh: -1, batt: 101);
        _clock.Now += TimeSpan.FromSeconds(2);
        await _service.TickAsync(true);
        Assert.That(Availability("temperature"), Is.EqualTo("offline"));
        Assert.That(Value("temperature"), Is.EqualTo("-10"));
    }

    [Test]
    public async Task ExcludedAndUnmatchedDevicesDoNotPublishSensors()
    {
        _config.ExcludeDevices = [new ConfigDevice { Id = Id }];
        _state.Apply(_config);
        Report();
        await _service.TickAsync(true);
        Assert.That(_sent, Is.Empty);
        _config.ExcludeDevices = [];
        _config.Devices = [];
        _state.Apply(_config);
        Report();
        await _service.TickAsync(true);
        Assert.That(_sent, Is.Empty);
    }

    [Test]
    public async Task RemovingTrackingRuleClearsSensorTopics()
    {
        Report();
        await _service.TickAsync(true);
        _sent.Clear();
        _config.Devices = [];
        _state.Apply(_config);
        await _service.TickAsync(true);
        Assert.That(_sent.Where(s => s.Topic.EndsWith("/config") && s.Payload == null).Count(), Is.EqualTo(3));
        Assert.That(_sent.Any(s => s.Topic.Contains("/device_tracker/")), Is.False);
        Assert.That(Availability("temperature"), Is.Null);
        Assert.That(_sent.All(s => s.Retain), Is.True);
    }

    [Test]
    public async Task ReadOnlyOrNoLeaseDoesNotPublish()
    {
        Report();
        await _service.TickAsync(false);
        Assert.That(_sent, Is.Empty);
        _mqtt.SetupGet(m => m.IsReadOnly).Returns(true);
        await _service.TickAsync(true);
        Assert.That(_sent, Is.Empty);
    }

    [Test]
    public async Task RestoreStartsOffline_AndSelfDiscoveryEchoDoesNotRefreshFreshness()
    {
        var device = new Device(Id, null, TimeSpan.FromSeconds(30)) { Name = "GVH5105_1128" };
        var discovery = AutoDiscovery.Sensor(device, "temperature", 10);
        var args = new PreviousDeviceDiscoveredEventArgs { Topic = "homeassistant/sensor/x/config", Component = "sensor",
            DiscoveryId = discovery.DiscoveryId, DeviceId = Id, AutoDiscover = discovery };
        _service.OnDiscovery(null, args);
        await _service.TickAsync(true);
        Assert.That(Availability("temperature"), Is.EqualTo("offline"));
        Assert.That(Value("temperature"), Is.Null);
        Report(temp: 10, rh: null, batt: null);
        await _service.TickAsync(true);
        Assert.That(_state.Devices[Id].Sensors["temperature"].Value, Is.EqualTo(10));
        _clock.Now += TimeSpan.FromSeconds(11);
        _service.OnDiscovery(null, args);
        await _service.TickAsync(true);
        Assert.That(Availability("temperature"), Is.EqualTo("offline"));
    }

    [Test]
    public async Task ExternalSensorClearRemovesOnlyThatFieldUntilConfigChanges()
    {
        Report();
        await _service.TickAsync(true);
        var discoveryId = _sent.First(s => s.Topic.EndsWith("-temperature/config")).Topic.Split('/')[2];
        _service.OnDiscovery(null, new PreviousDeviceDiscoveredEventArgs { Topic = $"homeassistant/sensor/{discoveryId}/config",
            Component = "sensor", DiscoveryId = discoveryId });
        await _service.TickAsync(true);
        _sent.Clear();
        Report();
        await _service.TickAsync(true);
        Assert.That(Value("temperature"), Is.Null);
        Assert.That(_state.Devices.ContainsKey(Id), Is.True);
    }

    [Test]
    public async Task ConnectionChangeResendsDiscoveryAndFreshValuesWithoutRefreshingDeadline()
    {
        Report();
        await _service.TickAsync(true);
        _sent.Clear();
        _mqtt.SetupGet(m => m.ConnectionVersion).Returns(2);
        await _service.TickAsync(true);
        Assert.That(Configs(), Has.Count.EqualTo(3));
        Assert.That(Value("temperature"), Is.EqualTo("21.6"));
        _clock.Now += TimeSpan.FromSeconds(11);
        await _service.TickAsync(true, force: true);
        Assert.That(Availability("temperature"), Is.EqualTo("offline"));
        Assert.That(_sent.Count(s => s.Topic == MqttTopics.SensorState(Id, "temperature")), Is.EqualTo(1));
    }

    [Test]
    public async Task PublicationFailureIsRetried()
    {
        var fail = true;
        _mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns<string, string?, bool>((t, p, r) =>
            {
                if (fail && t.EndsWith("/config")) { fail = false; throw new IOException("broker unavailable"); }
                _sent.Add((t, p, r));
                return Task.CompletedTask;
            });
        Report();
        Assert.ThrowsAsync<IOException>(() => _service.TickAsync(true));
        await _service.TickAsync(true);
        Assert.That(Value("temperature"), Is.EqualTo("21.6"));
        Assert.That(Configs(), Has.Count.EqualTo(3));
    }

    [Test]
    public void SensorDiscoveryIdsDoNotCollideWhenPunctuationOrTrackerSuffixesMatch()
    {
        var a = AutoDiscovery.Sensor(new Device("a:b", null, TimeSpan.Zero), "temperature", 300);
        var b = AutoDiscovery.Sensor(new Device("a-b", null, TimeSpan.Zero), "temperature", 300);
        Assert.That(a.DiscoveryId, Is.Not.EqualTo(b.DiscoveryId));
        Assert.That(a.DiscoveryId, Does.Match("^[a-zA-Z0-9_-]+$"));
    }

    [Test]
    public void OptionalTelemetryPreservesZeroAndConfigClonePreservesTimeout()
    {
        var input = JsonSerializer.Deserialize<DeviceMessage>("{\"temp\":0,\"rh\":0,\"batt\":0}", JsonDefaults.MqttRead)!;
        Assert.That(input.Temperature, Is.Zero);
        Assert.That(input.Humidity, Is.Zero);
        Assert.That(input.Battery, Is.Zero);
        Assert.That(JsonSerializer.Deserialize<DeviceMessage>("{}", JsonDefaults.MqttRead)!.Temperature, Is.Null);
        var clone = _config.Clone().Devices[0];
        Assert.That(clone.SensorTimeoutSecs, Is.EqualTo(10));
    }

    private void RestoreTemperature()
    {
        var discovery = AutoDiscovery.Sensor(new Device(Id, null, TimeSpan.FromSeconds(30)), "temperature", 300);
        _service.OnDiscovery(null, new PreviousDeviceDiscoveredEventArgs
        {
            Topic = $"homeassistant/sensor/{discovery.DiscoveryId}/config", Component = "sensor",
            DiscoveryId = discovery.DiscoveryId, DeviceId = Id, AutoDiscover = discovery
        });
    }

    [Test]
    public async Task StartupResetsOnlyDiscoveredFieldsBeforeCompanionOnline()
    {
        var client = new FakeMqttClient();
        var broker = new ConfigMqtt { Host = "broker", ClientId = "sensor-test" };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((broker, broker)),
            () => client, null) { BeforeOnline = _service.BeforeOnlineAsync };
        var connecting = connection.GetClientAsync();
        // The broker has acknowledged the subscriptions, but retained delivery is still queued.
        RestoreTemperature();
        await _service.OnRawMessage(new MqttApplicationMessageReceivedEventArgs("test",
            new MqttApplicationMessageBuilder().WithTopic(MqttTopics.CompanionStatus).WithRetainFlag().WithPayload("offline").Build(),
            new MqttPublishPacket(), null!));
        await connecting;
        Assert.That(client.Published, Is.EqualTo(new[]
        {
            new FakeMqttClient.Publish(MqttTopics.SensorAvailability(Id, "temperature"), "offline", true),
            new FakeMqttClient.Publish(MqttTopics.CompanionStatus, "online", true)
        }));
        var roClient = new FakeMqttClient();
        var readOnly = broker.Clone();
        readOnly.ReadOnly = true;
        using var ro = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((readOnly, readOnly)),
            () => roClient, null) { BeforeOnline = _service.BeforeOnlineAsync };
        await ro.GetClientAsync();
        Assert.That(roClient.Published, Is.Empty);
    }

    [Test]
    public async Task CustomPrefixAndRenameUpdateConfigs_WithoutChangingEntityIdentity()
    {
        _mqtt.SetupGet(m => m.DiscoveryTopic).Returns("custom-ha");
        Report();
        await _service.TickAsync(true);
        var original = Configs().Select(c => c.RootElement.GetProperty("unique_id").GetString()).ToArray();
        Assert.That(_sent.Where(s => s.Topic.EndsWith("/config")).All(s => s.Topic.StartsWith("custom-ha/sensor/")), Is.True);
        _sent.Clear();
        _config.Devices[0].Name = "Upstairs";
        _state.Apply(_config);
        await _service.TickAsync(true);
        Assert.That(Configs().Select(c => c.RootElement.GetProperty("unique_id").GetString()), Is.EqualTo(original));
        Assert.That(Configs().All(c => c.RootElement.GetProperty("device").GetProperty("name").GetString() == "Upstairs"), Is.True);
    }

    [Test]
    public async Task TrackerDiscoveryRetriesAfterFailureAndAfterDelete()
    {
        var device = new Device(Id, null, TimeSpan.FromSeconds(30)) { Name = "GVH5105_1128" };
        var tracker = device.HassAutoDiscovery.Single();
        var fail = true;
        _mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
            .Returns<string, string?, bool>((t,p,r) =>
            {
                if (fail) { fail = false; throw new IOException("disconnected"); }
                _sent.Add((t,p,r));
                return Task.CompletedTask;
            });
        Assert.ThrowsAsync<IOException>(() => tracker.Send(_mqtt.Object));
        await tracker.Send(_mqtt.Object);
        var uniqueId = Configs().Single().RootElement.GetProperty("unique_id").GetString();
        await tracker.Delete(_mqtt.Object);
        await tracker.Send(_mqtt.Object);
        device.Name = "Renamed";
        await tracker.Send(_mqtt.Object);
        Assert.That(Configs(), Has.Count.EqualTo(3));
        Assert.That(Configs().All(c => c.RootElement.GetProperty("unique_id").GetString() == uniqueId), Is.True);
    }

    [Test]
    public async Task ExistingYamlTracksAndDiscoversWithoutExtraSettings()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "config.yaml"), """
            devices:
              - name: "*"
              - id: name:gvh5105_1128
                name: Upstairs Govee
            """);
        await _loader.LoadAsync();
        Report();
        await _service.TickAsync(true);
        var device = _state.Devices[Id];
        Assert.That(_state.ShouldTrack(device), Is.True);
        Assert.That(device.Name, Is.EqualTo("Upstairs Govee"));
        Assert.That(Configs(), Has.Count.EqualTo(3));
        Assert.That(Configs().Select(c => c.RootElement.GetProperty("expire_after").GetInt32()), Is.All.EqualTo(300));
    }

    [TestCase(0, false, true)]
    [TestCase(double.NaN, false, false)]
    [TestCase(0, true, false)]
    public async Task ValidAnchorsQualifyUnlessExcluded(double x, bool excluded, bool expected)
    {
        _config.Devices = [];
        if (excluded) _config.ExcludeDevices = [new ConfigDevice { Id = "name:*" }];
        _state.Apply(_config);
        _settings.Setup(s => s.Get(Id)).Returns(new DeviceSettings { X = x, Y = 1, Z = 2 });
        Report();
        await _service.TickAsync(true);
        Assert.That(Configs().Count, Is.EqualTo(expected ? 3 : 0));
    }

    [Test]
    public async Task RetiredIdsStopPublishingEvenIfAWildcardStillMatches()
    {
        _config.Devices = [new ConfigDevice { Name = "*" }];
        _state.Apply(_config);
        Report();
        await _service.TickAsync(true);
        _settings.Setup(s => s.IsRetired(Id)).Returns(true);
        _sent.Clear();
        Report();
        await _service.TickAsync(true);
        Assert.That(_sent.Count(s => s.Topic.EndsWith("/config") && s.Payload == null), Is.EqualTo(3));
        Assert.That(Configs(), Is.Empty);
    }

    [TestCase("name:*", null)]
    [TestCase(null, "gvh5105_*")]
    [TestCase(null, "GVH5105_1128")]
    [TestCase(null, "*")]
    public async Task MatchingTrackingRulesPublishOnlyReportedFields(string? id, string? name)
    {
        _config.Devices = [new ConfigDevice { Id = id, Name = name }];
        _state.Apply(_config);
        Report(temp: null, rh: null, batt: 0);
        await _service.TickAsync(true);
        var config = Configs().Single().RootElement;
        Assert.That(config.GetProperty("device_class").GetString(), Is.EqualTo("battery"));
        Assert.That(config.GetProperty("expire_after").GetInt32(), Is.EqualTo(300));
        Assert.That(config.GetProperty("device").GetProperty("name").GetString(), Is.EqualTo("GVH5105_1128"));
        Assert.That(Value("battery"), Is.EqualTo("0"));
    }

    [Test]
    public async Task NameChangeInLocationReportAlsoReevaluatesSensors()
    {
        _config.Devices = [new ConfigDevice { Name = "GVH*" }];
        _state.Apply(_config);
        Report();
        await _service.TickAsync(true);
        _sent.Clear();

        var device = _state.Devices[Id];
        var receiver = new Node("a", NodeSourceType.Config);
        new DeviceToNode(device, receiver).ReadMessage(new DeviceMessage { Name = "Other" });
        await _service.TickAsync(true);
        Assert.That(device.Name, Is.EqualTo("Other"));
        Assert.That(device.Sensors, Is.Empty);
        Assert.That(_sent.Count(s => s.Topic.EndsWith("/config") && s.Payload == null), Is.EqualTo(3));
    }

    [Test]
    public async Task WildcardTimeoutAndNameExclusionFollowTrackingPriority()
    {
        _config.Devices = [new ConfigDevice { Id = "name:*", SensorTimeoutSecs = 60 },
            new ConfigDevice { Name = "*", SensorTimeoutSecs = 90 }];
        _state.Apply(_config);
        Report();
        await _service.TickAsync(true);
        Assert.That(Configs().Select(c => c.RootElement.GetProperty("expire_after").GetInt32()), Is.All.EqualTo(60));
        _config.ExcludeDevices = [new ConfigDevice { Name = "GVH*" }];
        _state.Apply(_config);
        _sent.Clear();
        await _service.TickAsync(true);
        Assert.That(_sent.Count(s => s.Topic.EndsWith("/config") && s.Payload == null), Is.EqualTo(3));
        Assert.That(_state.Devices[Id].Sensors, Is.Empty);
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task DiagnosticsExpireEvenWhenNotPublishing(bool ownsLease, bool readOnly)
    {
        _mqtt.SetupGet(m => m.IsReadOnly).Returns(readOnly);
        Report("receiver");
        await _service.TickAsync(ownsLease);
        var sensor = _state.Devices[Id];
        Assert.That(sensor.Sensors["temperature"].Receiver, Is.EqualTo("receiver"));
        Assert.That(sensor.Sensors["temperature"].Available, Is.True);
        Assert.DoesNotThrow(() => JsonSerializer.Serialize(sensor, JsonDefaults.Web));
        _clock.Now += TimeSpan.FromSeconds(11);
        await _service.TickAsync(ownsLease);
        Assert.That(sensor.Sensors["temperature"].Available, Is.False);
    }

    [Test]
    public async Task QueuedReportsUseReceptionTimeRatherThanProcessingTime()
    {
        var received = _clock.Now;
        _clock.Now += TimeSpan.FromSeconds(20);
        _service.Receive(new DeviceMessageEventArgs { DeviceId = Id, NodeId = "node",
            Payload = new DeviceMessage { Temperature = 20 } }, received);
        await _service.TickAsync(true);
        Assert.That(Availability("temperature"), Is.EqualTo("offline"));
        Assert.That(Value("temperature"), Is.Null);
    }

    [Test]
    public async Task StartupWithoutDiscoveryDoesNotPublishForPatternsOrUnseenSensors()
    {
        _config.Devices = [new ConfigDevice { Id = "name:*" }, new ConfigDevice { Name = "*" }, new ConfigDevice { Id = Id }];
        _state.Apply(_config);
        var client = new FakeMqttClient();
        await _service.BeforeOnlineAsync(client);
        Assert.That(client.Published, Is.Empty);
    }

    [Test]
    public async Task StandbyConnectionDoesNotResetAvailabilityOwnedByAnotherInstance()
    {
        _leases.Setup(l => l.GetStatus("locating")).Returns(new LeaseStatus("active", _clock.Now.AddSeconds(120).UtcDateTime, false));
        await _service.OnRawMessage(new MqttApplicationMessageReceivedEventArgs("test",
            new MqttApplicationMessageBuilder().WithTopic(MqttTopics.CompanionStatus).WithRetainFlag().WithPayload("online").Build(),
            new MqttPublishPacket(), null!));
        RestoreTemperature();
        var client = new FakeMqttClient();
        var config = new ConfigMqtt { Host = "broker", ClientId = "standby" };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config, config)),
            () => client, null) { BeforeOnline = _service.BeforeOnlineAsync };
        await connection.GetClientAsync();
        Assert.That(client.Published.Any(p => p.Topic.Contains("/sensors/")), Is.False);
    }

    [Test]
    public async Task OfflinePreviousOwnerWithUnexpiredLeaseCannotReviveStaleAvailability()
    {
        _leases.Setup(l => l.GetStatus("locating")).Returns(new LeaseStatus("crashed", _clock.Now.AddSeconds(120).UtcDateTime, false));
        await _service.OnRawMessage(new MqttApplicationMessageReceivedEventArgs("test",
            new MqttApplicationMessageBuilder().WithTopic(MqttTopics.CompanionStatus).WithRetainFlag().WithPayload("offline").Build(),
            new MqttPublishPacket(), null!));
        RestoreTemperature();
        var client = new FakeMqttClient();
        var config = new ConfigMqtt { Host = "broker", ClientId = "replacement" };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config, config)),
            () => client, null) { BeforeOnline = _service.BeforeOnlineAsync };
        await connection.GetClientAsync();
        Assert.That(client.Published[0], Is.EqualTo(new FakeMqttClient.Publish(
            MqttTopics.SensorAvailability(Id, "temperature"), "offline", true)));
    }

}
