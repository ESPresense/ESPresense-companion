using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using ESPresense.Models;
using ESPresense.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;

namespace ESPresense.Companion.Tests.Services;

public class MqttFloorPlanPublisherTests
{
    private static Config Setup() => new()
    {
        Mqtt = new ConfigMqtt { Host = "broker.test" },
        Floors = [
            new ConfigFloor {
                Id = "ground", Name = "Ground & first", Bounds = [[0, 0, 0], [4, 10, 2]],
                Rooms = [new ConfigRoom { Id = "hall", Name = "Hall", Points = [[0, 0], [4, 0], [2, 2]] }]
            },
            new ConfigFloor { Id = "upstairs", Bounds = [[0, 0], [4, 8]] }
        ],
        Nodes = [new ConfigNode { Id = "receiver-1", Point = [1, 1, 0], Floors = ["ground"] }]
    };

    private static MqttFloorPlanPublisher Publisher(Config config) =>
        new(() => config, NullLogger.Instance) { RetainedReadWindow = TimeSpan.Zero, RetryDelay = TimeSpan.FromMilliseconds(10) };

    [Test]
    public void SnapshotContainsStandaloneFloorImagesAndRevisionChangesWithGeometry()
    {
        var config = Setup();
        config.Floors[1].Id = "up/stairs#2";
        var (manifest, payloads) = MqttFloorPlanPublisher.Build(config);
        using var json = JsonDocument.Parse(manifest!);
        var root = json.RootElement;
        Assert.That(root.GetProperty("version").GetInt32(), Is.EqualTo(2));
        Assert.That(payloads.Keys, Is.EquivalentTo(new[]
        {
            "espresense/map/floor/ground", "espresense/map/floor/up%2Fstairs%232"
        }));
        using var floorReport = JsonDocument.Parse(payloads[MqttTopics.CompanionMapFloor("ground")]);
        Assert.That(floorReport.RootElement.GetProperty("revision").GetString(),
            Is.EqualTo(root.GetProperty("floors")[0].GetProperty("revision").GetString()));
        var floor = floorReport.RootElement.GetProperty("floor");
        var bounds = floor.GetProperty("bounds");
        Assert.That(bounds.GetProperty("minX").GetDouble(), Is.LessThan(0));
        Assert.That(bounds.GetProperty("maxY").GetDouble(), Is.GreaterThan(10));
        Assert.That(bounds.GetProperty("flipY").GetBoolean(), Is.True);
        Assert.That(floor.GetProperty("rooms")[0].GetProperty("id").GetString(), Is.EqualTo("hall"));
        var svg = XElement.Parse(floor.GetProperty("svg").GetString()!);
        XNamespace expected = "http://www.w3.org/2000/svg";
        Assert.That(svg.Name, Is.EqualTo(expected + "svg"));
        Assert.That(svg.Elements(expected + "polygon").Count(), Is.EqualTo(1));
        Assert.That(svg.Elements(expected + "circle").Count(), Is.EqualTo(1));
        Assert.That(root.GetProperty("floors").GetArrayLength(), Is.EqualTo(2));
        Assert.That(MqttFloorPlanPublisher.Build(config).Manifest, Is.EqualTo(manifest));

        config.Floors[0].Rooms![0].Points![0][0] = 0.5;
        var updated = MqttFloorPlanPublisher.Build(config);
        using var updatedIndex = JsonDocument.Parse(updated.Manifest!);
        Assert.That(updatedIndex.RootElement.GetProperty("revision").GetString(),
            Is.Not.EqualTo(root.GetProperty("revision").GetString()));
        var upstairs = MqttTopics.CompanionMapFloor("up/stairs#2");
        Assert.That(updated.Floors[upstairs], Is.EqualTo(payloads[upstairs]));
    }

    [Test]
    public async Task PublishesRetainedByDefaultOnConnectAndReloadAndClearsWhenDisabled()
    {
        var config = Setup();
        var publisher = Publisher(config);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);
        var ground = MqttTopics.CompanionMapFloor("ground");
        var upstairs = MqttTopics.CompanionMapFloor("upstairs");
        await connection.GetClientAsync();
        Assert.That(client.Published.Where(message => message.Topic.StartsWith("espresense/map/"))
            .Select(message => message.Topic), Is.EqualTo(new[] { ground, upstairs, "espresense/map/config" }));
        var initial = client.Published.Single(message => message.Topic == ground);
        Assert.That(initial.Retain, Is.True);
        Assert.That(initial.Payload, Is.Not.Empty);

        var count = client.Published.Count;
        await connection.RefreshFloorPlanAsync();
        Assert.That(client.Published, Has.Count.EqualTo(count));
        config.Floors[0].Rooms![0].Points![0][0] = 0.5;
        await connection.RefreshFloorPlanAsync();
        var changes = client.Published.Skip(count).ToArray();
        Assert.That(changes.Select(message => message.Topic), Is.EqualTo(new[] { ground, MqttTopics.CompanionMap }));
        Assert.That(changes[0].Payload, Is.Not.EqualTo(initial.Payload));

        config.Floors[1].Publish = false;
        await connection.RefreshFloorPlanAsync();
        using var index = JsonDocument.Parse(client.Published.Last(message => message.Topic == MqttTopics.CompanionMap).Payload!);
        Assert.That(index.RootElement.GetProperty("floors").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()),
            Is.EqualTo(new[] { "ground" }));
        config.Floors[0].Publish = false;
        await connection.RefreshFloorPlanAsync();
        Assert.That(client.Published.TakeLast(4).Select(message => (message.Topic, message.Payload == null)), Is.EqualTo(new[]
        {
            (MqttTopics.CompanionMap, false), (upstairs, true), (MqttTopics.CompanionMap, true), (ground, true)
        }));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task ClearsFloorTopicsLeftByAnEarlierInstanceWhenPublishingIsDisabled()
    {
        var config = Setup();
        foreach (var floor in config.Floors) floor.Publish = false;
        var publisher = Publisher(config);
        var client = new FakeMqttClient();
        var oldFloorTopic = MqttTopics.CompanionMapFloor("removed");
        client.OnSubscribed = async filter =>
        {
            if (filter != MqttTopics.CompanionMapFloors) return;
            await client.DeliverAsync(oldFloorTopic, "former floor plan", retain: true);
            await client.DeliverAsync("espresense/companion/keep/attributes", "{}", retain: true);
        };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);

        await connection.GetClientAsync();

        await connection.RefreshFloorPlanAsync();
        Assert.That(client.Subscribed.Count(topic => topic == "espresense/map/floor/+"), Is.EqualTo(1));
        Assert.That(client.Published.Where(message => message.Payload == null), Is.EqualTo(new[]
        {
            new FakeMqttClient.Publish(MqttTopics.CompanionMap, null, true),
            new FakeMqttClient.Publish(oldFloorTopic, null, true)
        }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AppliesRefreshRequestedWhileInitialMapPublicationIsInFlight(bool disablePublishing)
    {
        var config = Setup();
        var initialPayload = MqttFloorPlanPublisher.Build(config).Manifest;
        var publisher = Publisher(config);
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeMqttClient
        {
            PublishGate = (topic, cancellationToken) => topic == MqttTopics.CompanionMap && publishStarted.TrySetResult()
                ? acknowledgePublish.Task.WaitAsync(cancellationToken)
                : Task.CompletedTask
        };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt.Clone(), config.Mqtt.Clone())),
            () => client, NullLogger.Instance, publisher);

        var connecting = connection.GetClientAsync();
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await publishStarted.Task.WaitAsync(timeout);
            if (disablePublishing)
                foreach (var floor in config.Floors) floor.Publish = false;
            else
                config.Floors[0].Rooms![0].Points![0][0] = 0.5;
            connection.OnConfigChanged(config.Mqtt);
            await connection.RefreshFloorPlanAsync();
        }
        finally
        {
            acknowledgePublish.TrySetResult();
        }
        await connecting.WaitAsync(timeout);

        var latestPayload = disablePublishing ? null : MqttFloorPlanPublisher.Build(config).Manifest;
        var maps = client.Published.Where(message => message.Topic == MqttTopics.CompanionMap).ToArray();
        Assert.That(maps, Is.EqualTo(new[]
        {
            new FakeMqttClient.Publish(MqttTopics.CompanionMap, initialPayload, true),
            new FakeMqttClient.Publish(MqttTopics.CompanionMap, latestPayload, true)
        }));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RetriesInterruptedFloorPublicationWithoutRepeatingAcknowledgedFloors(bool timeout)
    {
        var config = Setup();
        var attempts = new ConcurrentQueue<string>();
        var rejected = false;
        var ground = MqttTopics.CompanionMapFloor("ground");
        var upstairs = MqttTopics.CompanionMapFloor("upstairs");
        var client = new FakeMqttClient
        {
            PublishReason = message =>
            {
                if (message.Topic.StartsWith("espresense/map/")) attempts.Enqueue(message.Topic);
                if (message.Topic != upstairs || rejected) return MqttClientPublishReasonCode.Success;
                rejected = true;
                if (timeout) throw new OperationCanceledException("Simulate the publish deadline expiring");
                return MqttClientPublishReasonCode.UnspecifiedError;
            }
        };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, Publisher(config));

        await connection.GetClientAsync();
        await WaitForPublishedAsync(client, message => message.Topic == MqttTopics.CompanionMap);

        Assert.That(attempts.ToArray(), Is.EqualTo(new[] { ground, upstairs, upstairs, MqttTopics.CompanionMap }));
        Assert.That(client.Subscribed.Count(topic => topic == MqttTopics.CompanionMapFloors), Is.EqualTo(1));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task RetriesFailedIndexAndFloorClearsWithoutRepeatingCompletedClears()
    {
        var config = Setup();
        var clears = new ConcurrentQueue<string>();
        var rejected = new HashSet<string>();
        var ground = MqttTopics.CompanionMapFloor("ground");
        var upstairs = MqttTopics.CompanionMapFloor("upstairs");
        var client = new FakeMqttClient
        {
            PublishReason = message =>
            {
                if (!message.Payload.IsEmpty) return MqttClientPublishReasonCode.Success;
                clears.Enqueue(message.Topic);
                return message.Topic != ground && rejected.Add(message.Topic)
                    ? MqttClientPublishReasonCode.UnspecifiedError
                    : MqttClientPublishReasonCode.Success;
            }
        };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, Publisher(config));
        await connection.GetClientAsync();

        foreach (var floor in config.Floors) floor.Publish = false;
        await connection.RefreshFloorPlanAsync();
        await WaitForPublishedAsync(client, message => message.Topic == upstairs && message.Payload == null);

        Assert.That(clears.ToArray(), Is.EqualTo(new[] { MqttTopics.CompanionMap, ground, upstairs, MqttTopics.CompanionMap, upstairs }));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task RepublishesRestoredFloorIfItsClearWasNotAcknowledged()
    {
        var config = Setup();
        var floors = config.Floors;
        var upstairs = MqttTopics.CompanionMapFloor("upstairs");
        var retained = new Dictionary<string, string>();
        var client = new FakeMqttClient
        {
            PublishReason = message =>
            {
                if (!message.Payload.IsEmpty) retained[message.Topic] = message.ConvertPayloadToString();
                else
                {
                    retained.Remove(message.Topic);
                    if (message.Topic == upstairs) throw new OperationCanceledException("Simulate losing the clear acknowledgment");
                }
                return MqttClientPublishReasonCode.Success;
            }
        };
        var publisher = new MqttFloorPlanPublisher(() => config, NullLogger.Instance)
        {
            RetainedReadWindow = TimeSpan.Zero,
            RetryDelay = TimeSpan.FromMinutes(1)
        };
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);
        await connection.GetClientAsync();
        var upstairsImage = retained[upstairs];
        var originalIndex = retained[MqttTopics.CompanionMap];

        config.Floors = [floors[0]];
        await connection.RefreshFloorPlanAsync();
        Assert.That(retained.ContainsKey(upstairs), Is.False);

        config.Floors = floors;
        await connection.RefreshFloorPlanAsync();

        Assert.That(retained.GetValueOrDefault(upstairs), Is.EqualTo(upstairsImage));
        Assert.That(retained[MqttTopics.CompanionMap], Is.EqualTo(originalIndex));
    }

    [Test]
    public async Task RetriesRetainedDiscoveryWhenBrokerInitiallyDeniesSubscription()
    {
        var config = Setup();
        foreach (var floor in config.Floors) floor.Publish = false;
        var oldFloor = MqttTopics.CompanionMapFloor("removed");
        var denied = false;
        var client = new FakeMqttClient
        {
            SubscribeReason = topic =>
            {
                if (topic != MqttTopics.CompanionMapFloors || denied) return MqttClientSubscribeResultCode.GrantedQoS0;
                denied = true;
                return MqttClientSubscribeResultCode.NotAuthorized;
            }
        };
        client.OnSubscribed = topic => topic == MqttTopics.CompanionMapFloors
            ? client.DeliverAsync(oldFloor, "former floor plan", retain: true) : Task.CompletedTask;
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, Publisher(config));

        await connection.GetClientAsync();
        await WaitForPublishedAsync(client, message => message.Topic == oldFloor && message.Payload == null);

        Assert.That(client.Subscribed.Count(topic => topic == MqttTopics.CompanionMapFloors), Is.EqualTo(2));
        Assert.That(client.Unsubscribed, Is.EqualTo(new[] { MqttTopics.CompanionMapFloors }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CancelledDiscoveryStillUnsubscribes(bool cancelBeforeSubAck)
    {
        var client = new FakeMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("broker.test").Build());
        using var cancel = new CancellationTokenSource();
        client.OnSubscribed = _ =>
        {
            cancel.Cancel();
            return cancelBeforeSubAck ? Task.FromCanceled(cancel.Token) : Task.CompletedTask;
        };

        Assert.ThrowsAsync<TaskCanceledException>(() =>
            MqttRetainedTopics.ReadAsync(client, MqttTopics.CompanionMapFloors, TimeSpan.FromSeconds(1), cancel.Token));
        Assert.That(client.Unsubscribed, Is.EqualTo(new[] { MqttTopics.CompanionMapFloors }));
    }

    private static async Task WaitForPublishedAsync(FakeMqttClient client, Func<FakeMqttClient.Publish, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!client.PublishedSnapshot().Any(predicate)) await Task.Delay(5, timeout.Token);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadOnlyLeavesRetainedMapsUntouched(bool publishMap)
    {
        var config = Setup();
        config.Mqtt.ReadOnly = true;
        foreach (var floor in config.Floors) floor.Publish = publishMap;
        var publisher = Publisher(config);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);

        await connection.GetClientAsync();
        await connection.RefreshFloorPlanAsync();

        Assert.That(client.Subscribed, Does.Not.Contain(MqttTopics.CompanionMapFloors));
        Assert.That(client.Published.Any(message => message.Topic.StartsWith("espresense/map/")), Is.False);
    }
}
