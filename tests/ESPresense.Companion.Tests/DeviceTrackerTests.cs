using System.Reflection;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Locators;
using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;

namespace ESPresense.Companion.Tests;

public class DeviceTrackerTests
{
    private IList<TestData> testDatas = new List<TestData>();

    private string _configDir = null!;
    private ConfigLoader _configLoader = null!;
    private Mock<MqttCoordinator> _mockMqttCoordinator = null!;
    private State _state = null!;
    private TelemetryService _telemetryService = null!;
    private GlobalEventDispatcher _eventDispatcher = null!;
    private DeviceTracker _deviceTracker = null!;
    private readonly List<string> _removedDeviceIds = new();

    [SetUp]
    public async Task Setup()
    {
        await using var example = Assembly.GetExecutingAssembly().GetManifestResourceStream("ESPresense.Companion.Tests.TestData.stationary.jsonp") ?? throw new Exception("Could not find embedded stationary.jsonp");
        using var sr = new StreamReader(example);
        while (true)
        {
            var line = await sr.ReadLineAsync();
            if (line == null) break;
            var testData = System.Text.Json.JsonSerializer.Deserialize<TestData>(line, JsonDefaults.MqttRead);
            if (testData!=null) testDatas.Add(testData);
        }

        _configDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_configDir);

        _configLoader = new ConfigLoader(_configDir);
        var supervisorLoader = new SupervisorConfigLoader(NullLogger<SupervisorConfigLoader>.Instance);
        _mockMqttCoordinator = new Mock<MqttCoordinator>(_configLoader, NullLogger<MqttCoordinator>.Instance, new MqttNetLogger(), supervisorLoader) { CallBase = true };
        _mockMqttCoordinator.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>())).Returns(Task.CompletedTask);

        _state = new State(_configLoader, new NodeTelemetryStore(_mockMqttCoordinator.Object));
        _telemetryService = new TelemetryService(_mockMqttCoordinator.Object);
        var deviceSettingsStore = new DeviceSettingsStore(_mockMqttCoordinator.Object, _state);

        _eventDispatcher = new GlobalEventDispatcher();
        _removedDeviceIds.Clear();
        _eventDispatcher.DeviceRemoved += (_, e) => _removedDeviceIds.Add(e.DeviceId);

        _deviceTracker = new DeviceTracker(_state, _mockMqttCoordinator.Object, _telemetryService, _eventDispatcher, deviceSettingsStore);

        // Wire the discovery handler the same way ExecuteAsync does, without starting the background loops.
        _mockMqttCoordinator.Object.PreviousDeviceDiscovered += (_, arg) => _deviceTracker.OnPreviousDeviceDiscovered(arg);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_configDir))
            Directory.Delete(_configDir, recursive: true);
    }

    [Test]
    public void TestMultiScenarioLocator()
    {
        var configLoader = new ConfigLoader("config");
        var mqtt = new MqttCoordinator(configLoader, null, null, null);

        // Create the NodeTelemetryStore instance that's now required by State constructor
        var nodeTelemetryStore = new NodeTelemetryStore(mqtt); // Use the existing mqtt instance
        var state = new State(configLoader, nodeTelemetryStore);
        var deviceSettingsStore = new DeviceSettingsStore(mqtt, state);

        var locator = new DeviceTracker(state, mqtt, new TelemetryService(mqtt), new GlobalEventDispatcher(), deviceSettingsStore);

        Assert.That(locator.PendingProcessCount, Is.EqualTo(0));
        Assert.That(locator.PendingLocateCount, Is.EqualTo(0));
    }

    // ---------------------------------------------------------------------
    // Coalescing locate queue
    // ---------------------------------------------------------------------

    private async Task<List<Device>> DrainLocateQueueAsync(TimeSpan quietPeriod, Action<Device>? onYield = null)
    {
        using var cts = new CancellationTokenSource(quietPeriod);
        var yielded = new List<Device>();
        try
        {
            await foreach (var device in _deviceTracker.GetConsumingEnumerable(cts.Token))
            {
                yielded.Add(device);
                onYield?.Invoke(device);
            }
        }
        catch (OperationCanceledException)
        {
            // expected: nothing more to yield within the quiet period
        }
        return yielded;
    }

    [Test]
    public async Task GetConsumingEnumerable_YieldsDeviceOnceWhenMarkedRepeatedly()
    {
        var device = new Device("coalesced", null, TimeSpan.FromSeconds(30));
        _state.Devices[device.Id] = device;

        for (var i = 0; i < 5; i++)
            _deviceTracker.MarkForLocate(device.Id);

        Assert.That(_deviceTracker.PendingLocateCount, Is.EqualTo(1));

        var yielded = await DrainLocateQueueAsync(TimeSpan.FromMilliseconds(500));

        Assert.That(yielded, Has.Count.EqualTo(1));
        Assert.That(yielded[0], Is.SameAs(device));
        Assert.That(_deviceTracker.PendingLocateCount, Is.EqualTo(0));
    }

    [Test]
    public async Task GetConsumingEnumerable_YieldsInFirstMarkedOrder()
    {
        var a = new Device("a", null, TimeSpan.FromSeconds(30));
        var b = new Device("b", null, TimeSpan.FromSeconds(30));
        _state.Devices[a.Id] = a;
        _state.Devices[b.Id] = b;

        _deviceTracker.MarkForLocate(b.Id);
        _deviceTracker.MarkForLocate(a.Id);
        _deviceTracker.MarkForLocate(b.Id);

        var yielded = await DrainLocateQueueAsync(TimeSpan.FromMilliseconds(500));

        Assert.That(yielded.Select(d => d.Id), Is.EqualTo(new[] { "b", "a" }));
    }

    [Test]
    public async Task GetConsumingEnumerable_YieldsAgainWhenMarkedAfterDequeue()
    {
        var device = new Device("again", null, TimeSpan.FromSeconds(30));
        _state.Devices[device.Id] = device;
        _deviceTracker.MarkForLocate(device.Id);

        var remarked = false;
        var yielded = await DrainLocateQueueAsync(TimeSpan.FromMilliseconds(500), d =>
        {
            // A message arriving while the device is being located must queue it for the next pass.
            if (remarked) return;
            remarked = true;
            _deviceTracker.MarkForLocate(d.Id);
        });

        Assert.That(yielded, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task GetConsumingEnumerable_SkipsDeviceRemovedWhilePending()
    {
        var kept = new Device("kept", null, TimeSpan.FromSeconds(30));
        _state.Devices[kept.Id] = kept;

        _deviceTracker.MarkForLocate("gone");
        _deviceTracker.MarkForLocate(kept.Id);

        var yielded = await DrainLocateQueueAsync(TimeSpan.FromMilliseconds(500));

        Assert.That(yielded, Has.Count.EqualTo(1));
        Assert.That(yielded[0], Is.SameAs(kept));
    }

    [Test]
    public async Task OnDeviceMessageReceived_CoalescesMessagesFromManyNodes()
    {
        foreach (var nodeId in new[] { "n1", "n2", "n3" })
        {
            var node = new Node(nodeId, NodeSourceType.Config);
            node.Update(new Config(), new ConfigNode { Id = nodeId, Name = nodeId, Point = new[] { 0.0, 0.0, 0.0 } }, Enumerable.Empty<Floor>());
            _state.Nodes[nodeId] = node;
        }

        for (var i = 0; i < 5; i++)
        {
            var nodeId = $"n{(i % 3) + 1}";
            await _deviceTracker.OnDeviceMessageReceivedAsync(new DeviceMessageEventArgs
            {
                DeviceId = "phone",
                NodeId = nodeId,
                Payload = new DeviceMessage { Distance = 1.0 + i, Rssi = -70, RefRssi = -59 }
            });
        }

        Assert.That(_state.Devices.ContainsKey("phone"), Is.True);
        Assert.That(_state.Devices["phone"].Nodes.Count, Is.EqualTo(3), "each node that heard the device is recorded");
        Assert.That(_deviceTracker.PendingProcessCount, Is.EqualTo(1), "five messages coalesce into a single pending entry");
    }

    [Test]
    public async Task LiveBatchExcludesACachedReceiverAndStaysFrozenWhileConsumed()
    {
        var d = new Device("phone", null, TimeSpan.FromSeconds(30)) { Track = true };
        _state.Devices[d.Id] = d;
        var n = new Node("new", NodeSourceType.Config);
        n.Update(new Config(), new ConfigNode { Id = n.Id, Point = [0, 0, 0] }, []);
        _state.Nodes[n.Id] = n;
        d.Nodes["old"] = new DeviceToNode(d, new Node("old", NodeSourceType.Config))
            { LastHit = DateTime.UtcNow, Distance = 9 };
        await _deviceTracker.StartAsync(CancellationToken.None);
        try
        {
            var message = new DeviceMessageEventArgs { DeviceId = d.Id, NodeId = n.Id,
                Payload = new DeviceMessage { Distance = 2 } };
            await _deviceTracker.OnDeviceMessageReceivedAsync(message);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using (var expired = _deviceTracker.GetConsumingEnumerable(timeout.Token, () => false).GetAsyncEnumerator())
                Assert.That(await expired.MoveNextAsync(), Is.False);
            await using var results = _deviceTracker.GetConsumingEnumerable(timeout.Token).GetAsyncEnumerator();
            Assert.That(await results.MoveNextAsync(), Is.True);
            message.Payload.Distance = 4;
            await _deviceTracker.OnDeviceMessageReceivedAsync(message);
            Assert.That(results.Current.CurrentReadings().Select(r => r.Distance), Is.EqualTo(new[] { 2d }));
            Assert.That(await results.MoveNextAsync(), Is.True);
            Assert.That(results.Current.CurrentReadings().Select(r => r.Distance), Is.EqualTo(new[] { 4d }));
        }
        finally { await _deviceTracker.StopAsync(CancellationToken.None); }
    }

    [Test]
    public async Task ExpiredRoomGetsMaintenanceWhileOneReceiverRemainsCurrent()
    {
        var config = new Config { Timeout = 30 };
        config.Filtering.MinReceivers = 2;
        _state.Apply(config);
        var d = new Device("phone", null, TimeSpan.FromSeconds(30)) { Track = true };
        d.BestScenario = new Scenario(config, new NearestNode(d, _state), "room")
            { LastHit = DateTime.UtcNow.AddMinutes(-1), Confidence = 50 };
        d.LastCalculated = DateTime.UtcNow;
        _state.Devices[d.Id] = d;
        var n = new Node("current", NodeSourceType.Config);
        n.Update(config, new ConfigNode { Id = n.Id, Point = [0, 0, 0] }, []);
        _state.Nodes[n.Id] = n;
        await _deviceTracker.OnDeviceMessageReceivedAsync(new DeviceMessageEventArgs
        {
            DeviceId = d.Id, NodeId = n.Id, Payload = new DeviceMessage { Distance = 2 }
        });
        await _deviceTracker.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var results = _deviceTracker.GetConsumingEnumerable(timeout.Token).GetAsyncEnumerator();
            Assert.That(await results.MoveNextAsync(), Is.True);
            Assert.That(results.Current.Nodes[n.Id].Current, Is.True);
            Assert.That(results.Current.CurrentReadings(), Is.Empty);
        }
        finally { await _deviceTracker.StopAsync(CancellationToken.None); }
    }

    // ---------------------------------------------------------------------
    // Discovery create / delete
    // ---------------------------------------------------------------------

    private const string DiscoveryTopic = "homeassistant/device_tracker/espresense_test_device/config";

    /// <summary>Delivers a discovery message through the coordinator's real inbound routing.</summary>
    private Task DeliverDiscoveryAsync(string topic, string? payload) =>
        _mockMqttCoordinator.Object.OnMqttMessageReceived(ESPresense.Companion.Tests.Services.MqttRoutingCharacterizationTests.Message(topic, payload));

    [Test]
    public async Task DiscoveryMessage_WithPayloadCreatesTrackedDevice()
    {
        PreviousDeviceDiscoveredEventArgs? received = null;
        _mockMqttCoordinator.Object.PreviousDeviceDiscovered += (_, arg) => received = arg;

        var payload = JsonConvert.SerializeObject(new
        {
            name = "Test Device",
            unique_id = "espresense-companion-test-device",
            state_topic = "espresense/companion/test-device",
            origin = new { name = "ESPresense Companion" }
        });

        await DeliverDiscoveryAsync(DiscoveryTopic, payload);

        Assert.That(received, Is.Not.Null);
        Assert.That(received!.Topic, Is.EqualTo(DiscoveryTopic));
        Assert.That(received.DiscoveryId, Is.EqualTo("espresense_test_device"));
        Assert.That(received.DeviceId, Is.EqualTo("test-device"));
        Assert.That(received.AutoDiscover, Is.Not.Null);

        Assert.That(_state.Devices.TryGetValue("test-device", out var device), Is.True);
        Assert.That(device!.Track, Is.True);
        Assert.That(device.Name, Is.EqualTo("Test Device"));
        Assert.That(device.HassAutoDiscovery.Single().DiscoveryId, Is.EqualTo("espresense_test_device"));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public async Task DiscoveryMessage_EmptyPayloadRemovesDevice(string? payload)
    {
        PreviousDeviceDiscoveredEventArgs? received = null;
        _mockMqttCoordinator.Object.PreviousDeviceDiscovered += (_, arg) => received = arg;

        // Device created earlier from a retained discovery message carrying this discovery id
        var device = new Device("test-device", "espresense_test_device", TimeSpan.FromSeconds(30)) { Track = true };
        _state.Devices[device.Id] = device;

        await DeliverDiscoveryAsync(DiscoveryTopic, payload);

        Assert.That(received, Is.Not.Null, "an empty payload is a retained-message clear, not a malformed message");
        Assert.That(received!.AutoDiscover, Is.Null);
        Assert.That(received.DeviceId, Is.Null);
        Assert.That(received.DiscoveryId, Is.EqualTo("espresense_test_device"));
        Assert.That(_state.Devices.ContainsKey("test-device"), Is.False, "device removed from State.Devices");
        Assert.That(_removedDeviceIds, Is.EqualTo(new[] { "test-device" }), "DeviceRemoved raised so clients drop the device");
    }

    [Test]
    public async Task DiscoveryMessage_EmptyPayloadRemovesDeviceCreatedFromMessages()
    {
        // Devices created from node messages get the default discovery id, which is what the companion publishes
        // to the discovery topic, so a clear of that topic must find them too.
        var device = new Device("test-device", null, TimeSpan.FromSeconds(30)) { Track = true };
        _state.Devices[device.Id] = device;
        var topic = $"homeassistant/device_tracker/{device.HassAutoDiscovery.Single().DiscoveryId}/config";

        await DeliverDiscoveryAsync(topic, "");

        Assert.That(_state.Devices.ContainsKey("test-device"), Is.False);
    }

    [Test]
    public async Task DiscoveryMessage_EmptyPayloadForUnknownDeviceIsIgnored()
    {
        var other = new Device("other", null, TimeSpan.FromSeconds(30));
        _state.Devices[other.Id] = other;

        await DeliverDiscoveryAsync("homeassistant/device_tracker/espresense_nobody/config", "");

        Assert.That(_state.Devices.Count, Is.EqualTo(1));
        Assert.That(_state.Devices.ContainsKey("other"), Is.True);
    }

    private static Task<bool> CheckDeviceAsync(DeviceTracker tracker, Device device)
    {
        var checkMethod = typeof(DeviceTracker).GetMethod("CheckDeviceAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        return (Task<bool>)checkMethod!.Invoke(tracker, new object[] { device })!;
    }

    [Test]
    public async Task CheckDevice_AppliesTheConfiguredNameForALiteralId()
    {
        await File.WriteAllTextAsync(Path.Combine(_configDir, "config.yaml"), """
            devices:
              - id: "test:named"
                name: "Configured Name"
            """);
        await _configLoader.LoadAsync();

        var device = new Device("test:named", null, TimeSpan.FromSeconds(30)) { Name = "Advertised", Check = true };
        _state.Devices[device.Id] = device;

        Assert.That(await CheckDeviceAsync(_deviceTracker, device), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(device.Track, Is.True);
            Assert.That(device.Name, Is.EqualTo("Configured Name"));
        });
    }

    [Test]
    public async Task UntrackClearEcho_DoesNotRemoveDevice_ButExternalClearDoes()
    {
        // Tracked device with no config match: the next check untracks it, which publishes a retained clear
        // of its discovery config. That clear echoes back through our own subscription.
        var device = new Device("test-device", null, TimeSpan.FromSeconds(30)) { Track = true, Check = true };
        _state.Devices[device.Id] = device;
        var discoveryId = device.HassAutoDiscovery.Single().DiscoveryId;
        var topic = $"homeassistant/device_tracker/{discoveryId}/config";

        var trackChanged = await CheckDeviceAsync(_deviceTracker, device);
        Assert.That(trackChanged, Is.True);
        Assert.That(device.Track, Is.False);
        _mockMqttCoordinator.Verify(m => m.EnqueueAsync(topic, null, true), Times.Once, "untrack publishes the discovery clear");

        // (a) the echo of our own clear must not evict the device
        await DeliverDiscoveryAsync(topic, "");
        Assert.That(_state.Devices.ContainsKey("test-device"), Is.True, "self-published clear keeps the device");
        Assert.That(_removedDeviceIds, Is.Empty);

        // (b) a later clear with no registry entry is external and removes it
        await DeliverDiscoveryAsync(topic, "");
        Assert.That(_state.Devices.ContainsKey("test-device"), Is.False, "external clear removes the device");
        Assert.That(_removedDeviceIds, Is.EqualTo(new[] { "test-device" }));
    }

    [Test]
    public async Task ExternalClear_WithoutRegistryEntry_RemovesDevice()
    {
        var device = new Device("test-device", null, TimeSpan.FromSeconds(30)) { Track = true };
        _state.Devices[device.Id] = device;
        var topic = $"homeassistant/device_tracker/{device.HassAutoDiscovery.Single().DiscoveryId}/config";

        await DeliverDiscoveryAsync(topic, "");

        Assert.That(_state.Devices.ContainsKey("test-device"), Is.False);
        Assert.That(_removedDeviceIds, Is.EqualTo(new[] { "test-device" }));
    }

    [Test]
    public void MarkIdleDevices_QueuesTrackedDeviceThatWasNeverLocated()
    {
        // Message-created devices never set LastCalculated; they must still be picked up by the idle check.
        var never = new Device("never-located", null, TimeSpan.FromSeconds(30)) { Track = true };
        var recent = new Device("recent", null, TimeSpan.FromSeconds(30)) { Track = true, LastCalculated = DateTime.UtcNow };
        var stale = new Device("stale", null, TimeSpan.FromSeconds(30)) { Track = true, LastCalculated = DateTime.UtcNow.AddMinutes(-5) };
        var untracked = new Device("untracked", null, TimeSpan.FromSeconds(30)) { Track = false };
        foreach (var d in new[] { never, recent, stale, untracked }) _state.Devices[d.Id] = d;

        _deviceTracker.MarkIdleDevices(DateTime.UtcNow);

        Assert.That(_deviceTracker.PendingProcessCount, Is.EqualTo(2), "never-located and stale devices are queued; recent and untracked are not");
    }

    [Test]
    public void OnPreviousDeviceDiscovered_IgnoresEchoOfOurOwnClear()
    {
        var device = new Device("echo", null, TimeSpan.FromSeconds(30));
        _state.Devices[device.Id] = device;
        _deviceTracker.RememberSelfClear("disc-echo");

        _deviceTracker.OnPreviousDeviceDiscovered(DiscoveryClear("disc-echo", device.Id));

        Assert.That(_state.Devices.ContainsKey(device.Id), Is.True);
    }

    [Test]
    public void OnPreviousDeviceDiscovered_StaleSelfClearDoesNotHideExternalDelete()
    {
        // Read-only mode publishes nothing, so no echo ever consumes the entry; a later external clear must still delete.
        var device = new Device("stale-echo", null, TimeSpan.FromSeconds(30));
        _state.Devices[device.Id] = device;
        _deviceTracker.RememberSelfClear("disc-stale", DateTime.UtcNow.AddMinutes(-6));

        _deviceTracker.OnPreviousDeviceDiscovered(DiscoveryClear("disc-stale", device.Id));

        Assert.That(_state.Devices.ContainsKey(device.Id), Is.False);
    }

    private static PreviousDeviceDiscoveredEventArgs DiscoveryClear(string discoveryId, string deviceId) => new()
    {
        Topic = $"homeassistant/device_tracker/{discoveryId}/config",
        DiscoveryId = discoveryId,
        DeviceId = deviceId,
        AutoDiscover = null
    };

    [Test]
    public void OnPreviousDeviceDiscovered_DeleteUsesDeviceIdWhenProvided()
    {
        var device = new Device("by-id", null, TimeSpan.FromSeconds(30));
        _state.Devices[device.Id] = device;

        _deviceTracker.OnPreviousDeviceDiscovered(new PreviousDeviceDiscoveredEventArgs
        {
            Topic = "homeassistant/device_tracker/whatever/config",
            DiscoveryId = "whatever",
            DeviceId = "by-id",
            AutoDiscover = null
        });

        Assert.That(_state.Devices.ContainsKey("by-id"), Is.False);
    }

    // ---------------------------------------------------------------------
    // last_seen restore from retained attributes (#1854)
    // ---------------------------------------------------------------------

    private static object? AttributeValue(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(json, JsonDefaults.MqttRead)!["last_seen"];

    [Test]
    public void ReadLastSeen_PublishedUtcStamp_IsUtc()
    {
        var value = AttributeValue("""{"last_seen":"2026-11-05T14:02:40.2543849Z"}""");
        Assert.That(value, Is.TypeOf<System.Text.Json.JsonElement>());

        var lastSeen = DeviceTracker.ReadLastSeen(value);

        Assert.That(lastSeen, Is.EqualTo(new DateTime(2026, 11, 5, 14, 2, 40, DateTimeKind.Utc).AddTicks(2543849)));
        Assert.That(lastSeen!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    [Test]
    public void ReadLastSeen_NonIsoString_FallsBackToDateTimeParse()
    {
        Assert.That(DeviceTracker.ReadLastSeen(AttributeValue("""{"last_seen":"5 Nov 2026 14:02"}""")), Is.EqualTo(new DateTime(2026, 11, 5, 14, 2, 0)));
    }

    [TestCase("""{"last_seen":null}""")]
    [TestCase("""{"last_seen":"not a date"}""")]
    [TestCase("""{"last_seen":1730815360}""")]
    public void ReadLastSeen_NothingUsable_IsNull(string json)
    {
        Assert.That(DeviceTracker.ReadLastSeen(AttributeValue(json)), Is.Null);
    }
}
