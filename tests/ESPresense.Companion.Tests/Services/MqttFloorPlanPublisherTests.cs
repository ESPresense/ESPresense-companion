using System.Collections.Concurrent;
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
    public void FloorTopicsContainStandaloneSvgWithMetricBoundsAndEscapedNames()
    {
        var config = Setup();
        config.Floors[1].Id = "up/stairs#2";
        var payloads = MqttFloorPlanPublisher.Build(config);
        Assert.That(payloads.Keys, Is.EquivalentTo(new[]
        {
            "espresense/map/floor/ground", "espresense/map/floor/up%2Fstairs%232"
        }));
        var svg = XElement.Parse(payloads["espresense/map/floor/ground"]);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.That(svg.Name, Is.EqualTo(ns + "svg"));
        Assert.That((string?)svg.Attribute("data-name"), Is.EqualTo("Ground & first"));
        Assert.That((double)svg.Attribute("data-min-x")!, Is.LessThan(0));
        Assert.That((double)svg.Attribute("data-max-y")!, Is.GreaterThan(10));
        Assert.That((bool)svg.Attribute("data-flip-y")!, Is.True);
        Assert.That((string?)svg.Elements(ns + "polygon").Single().Attribute("data-room"), Is.EqualTo("hall"));
        Assert.That(svg.Elements(ns + "circle").Count(), Is.EqualTo(1));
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
            .Select(message => message.Topic), Is.EqualTo(new[] { ground, upstairs }));
        var initial = client.Published.Single(message => message.Topic == ground);
        Assert.That(initial.Retain, Is.True);
        Assert.That(initial.Payload, Is.Not.Empty);

        var count = client.Published.Count;
        await connection.RefreshFloorPlanAsync();
        Assert.That(client.Published, Has.Count.EqualTo(count));
        config.Floors[0].Rooms![0].Points![0][0] = 0.5;
        await connection.RefreshFloorPlanAsync();
        var changes = client.Published.Skip(count).ToArray();
        Assert.That(changes.Select(message => message.Topic), Is.EqualTo(new[] { ground }));
        Assert.That(changes[0].Payload, Is.Not.EqualTo(initial.Payload));

        config.Floors[1].Publish = false;
        await connection.RefreshFloorPlanAsync();
        config.Floors[0].Publish = false;
        await connection.RefreshFloorPlanAsync();
        Assert.That(client.Published.TakeLast(2).Select(message => (message.Topic, message.Payload == null)), Is.EqualTo(new[]
        {
            (upstairs, true), (ground, true)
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
            new FakeMqttClient.Publish(oldFloorTopic, null, true)
        }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AppliesRefreshRequestedWhileInitialMapPublicationIsInFlight(bool disablePublishing)
    {
        var config = Setup();
        var ground = MqttTopics.CompanionMapFloor("ground");
        var initialPayload = MqttFloorPlanPublisher.Build(config)[ground];
        var publisher = Publisher(config);
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeMqttClient
        {
            PublishGate = (topic, cancellationToken) => topic == ground && publishStarted.TrySetResult()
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

        var latestPayload = disablePublishing ? null : MqttFloorPlanPublisher.Build(config)[ground];
        var maps = client.Published.Where(message => message.Topic == ground).ToArray();
        Assert.That(maps, Is.EqualTo(new[]
        {
            new FakeMqttClient.Publish(ground, initialPayload, true),
            new FakeMqttClient.Publish(ground, latestPayload, true)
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
        await WaitForPublishedAsync(client, message => message.Topic == upstairs);

        Assert.That(attempts.ToArray(), Is.EqualTo(new[] { ground, upstairs, upstairs }));
        Assert.That(client.Subscribed.Count(topic => topic == MqttTopics.CompanionMapFloors), Is.EqualTo(1));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task RetriesFailedFloorClearsWithoutRepeatingCompletedClears()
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

        Assert.That(clears.ToArray(), Is.EqualTo(new[] { ground, upstairs, upstairs }));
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

        config.Floors = [floors[0]];
        await connection.RefreshFloorPlanAsync();
        Assert.That(retained.ContainsKey(upstairs), Is.False);

        config.Floors = floors;
        await connection.RefreshFloorPlanAsync();

        Assert.That(retained.GetValueOrDefault(upstairs), Is.EqualTo(upstairsImage));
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
