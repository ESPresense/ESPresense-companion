using System.Text.Json;
using System.Xml.Linq;
using ESPresense.Models;
using ESPresense.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace ESPresense.Companion.Tests.Services;

public class MqttFloorPlanPublisherTests
{
    private static Config Setup() => new()
    {
        Mqtt = new ConfigMqtt { Host = "broker.test", PublishMap = true },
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
        new(() => config, NullLogger.Instance) { RetainedReadWindow = TimeSpan.Zero };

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
            MqttTopics.CompanionMapFloorPrefix + "ground", MqttTopics.CompanionMapFloorPrefix + "up%2Fstairs%232"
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
    public async Task PublishesRetainedOnConnectAndReloadAndClearsWhenDisabled()
    {
        var config = Setup();
        var publisher = Publisher(config);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);
        var ground = MqttTopics.CompanionMapFloor("ground");
        var upstairs = MqttTopics.CompanionMapFloor("upstairs");
        await connection.GetClientAsync();
        Assert.That(client.Published.Where(message => message.Topic.StartsWith("espresense/companion/map/"))
            .Select(message => message.Topic), Is.EqualTo(new[] { ground, upstairs, MqttTopics.CompanionMap }));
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

        config.Floors = [config.Floors[0]];
        await connection.RefreshFloorPlanAsync();
        config.Mqtt.PublishMap = false;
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
        config.Mqtt.PublishMap = false;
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
                config.Mqtt.PublishMap = false;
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
    public async Task SkipsMapPublishesWhenUnsetOrReadOnly(bool readOnly)
    {
        var config = Setup();
        config.Mqtt.ReadOnly = readOnly;
        config.Mqtt.PublishMap = readOnly ? true : null;
        var publisher = Publisher(config);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);

        await connection.GetClientAsync();
        await connection.RefreshFloorPlanAsync();

        Assert.That(client.Published.Select(message => message.Topic), Does.Not.Contain(MqttTopics.CompanionMap));
    }
}
