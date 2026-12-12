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

    [Test]
    public void SnapshotContainsStandaloneFloorImagesAndRevisionChangesWithGeometry()
    {
        var config = Setup();
        var payload = MqttFloorPlanPublisher.Build(config);
        using var json = JsonDocument.Parse(payload!);
        var root = json.RootElement;
        Assert.That(root.GetProperty("version").GetInt32(), Is.EqualTo(1));
        var floor = root.GetProperty("floors")[0];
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
        Assert.That(MqttFloorPlanPublisher.Build(config), Is.EqualTo(payload));

        config.Floors[0].Rooms![0].Points![0][0] = 0.5;
        using var updated = JsonDocument.Parse(MqttFloorPlanPublisher.Build(config)!);
        Assert.That(updated.RootElement.GetProperty("revision").GetString(),
            Is.Not.EqualTo(root.GetProperty("revision").GetString()));
    }

    [Test]
    public async Task PublishesRetainedOnConnectAndReloadAndClearsWhenDisabled()
    {
        var config = Setup();
        MqttFloorPlanPublisher publisher = new(() => config, NullLogger.Instance);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);
        await connection.GetClientAsync();
        var initial = client.Published.Where(message => message.Topic == MqttTopics.CompanionMap).Single();
        Assert.That(initial.Retain, Is.True);
        Assert.That(initial.Payload, Is.Not.Empty);

        await connection.RefreshFloorPlanAsync();
        config.Floors[0].Rooms![0].Points![0][0] = 0.5;
        await connection.RefreshFloorPlanAsync();
        config.Mqtt.PublishMap = false;
        await connection.RefreshFloorPlanAsync();

        var maps = client.Published.Where(message => message.Topic == MqttTopics.CompanionMap).ToArray();
        Assert.That(maps, Has.Length.EqualTo(3));
        Assert.That(maps[1].Payload, Is.Not.EqualTo(initial.Payload));
        Assert.That(maps[2], Is.EqualTo(new FakeMqttClient.Publish(MqttTopics.CompanionMap, null, true)));
        Assert.That(client.ConnectCalls, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AppliesRefreshRequestedWhileInitialMapPublicationIsInFlight(bool disablePublishing)
    {
        var config = Setup();
        var initialPayload = MqttFloorPlanPublisher.Build(config);
        MqttFloorPlanPublisher publisher = new(() => config, NullLogger.Instance);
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

        var latestPayload = disablePublishing ? null : MqttFloorPlanPublisher.Build(config);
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
        MqttFloorPlanPublisher publisher = new(() => config, NullLogger.Instance);
        var client = new FakeMqttClient();
        using var connection = new MqttConnection(() => Task.FromResult<(ConfigMqtt?, ConfigMqtt)>((config.Mqtt, config.Mqtt)),
            () => client, NullLogger.Instance, publisher);

        await connection.GetClientAsync();
        await connection.RefreshFloorPlanAsync();

        Assert.That(client.Published.Select(message => message.Topic), Does.Not.Contain(MqttTopics.CompanionMap));
    }
}
