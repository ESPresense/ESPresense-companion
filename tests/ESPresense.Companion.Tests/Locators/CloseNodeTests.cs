using ESPresense.Companion.Tests.Models;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Locators;
using ESPresense.Models;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Locators;

/// <summary>"A device beside a node" in specs/fusion.md.</summary>
public class CloseNodeTests
{
    private const string Yaml = """
        floors:
          - id: first
            name: First Floor
            bounds: [[0, 0, 0], [10, 10, 3]]
            rooms:
              - name: Kitchen
                points: [[0, 0], [5, 0], [5, 5], [0, 5]]
              - name: Family
                points: [[5, 0], [10, 0], [10, 5], [5, 5]]
          - id: second
            name: Second Floor
            bounds: [[0, 0, 3], [10, 10, 6]]
            rooms:
              - name: Bathroom
                points: [[0, 0], [5, 0], [5, 5], [0, 5]]
              - name: Bedroom
                points: [[5, 0], [10, 0], [10, 5], [5, 5]]
        nodes:
          - { id: bedroom, point: [5.2, 2, 4], floors: ["second"] }
          - { id: bathroom, point: [0.5, 2, 4], floors: ["second"] }
          - { id: shared_wall, point: [5.05, 2, 1], floors: ["first"] }
          - { id: outside_wall, point: [10.05, 2, 1], floors: ["first"] }
          - { id: landing, point: [5, 8, 4], floors: ["second"] }
          - { id: basement, point: [2, 2, -0.5], floors: ["first"] }
          - { id: unplaced, floors: ["first"] }
        """;

    private YamlStateFixture _fx = null!;
    private Device _device = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fx = await YamlStateFixture.LoadAsync(Yaml);
        _device = new Device("test:beside", null, TimeSpan.FromSeconds(30));
    }

    [TearDown]
    public async Task TearDown() => await _fx.DisposeAsync();

    private void Heard(string node, double rssi, double distance, double secondsAgo = 0) =>
        _device.Nodes[node] = new DeviceToNode(_device, _fx.State.Nodes[node])
        {
            Rssi = rssi,
            Distance = distance,
            LastHit = DateTime.UtcNow.AddSeconds(-secondsAgo)
        };

    private string? Room() => CloseNode.Find(_device, _fx.State.Floors.Values)?.Room.Name;

    [TestCase("bedroom", "Bedroom")]
    [TestCase("outside_wall", "Family", Description = "only one room is at an outside wall")]
    [TestCase("shared_wall", null, Description = "it cannot tell Kitchen from Family")]
    [TestCase("landing", null, Description = "between rooms")]
    [TestCase("basement", null, Description = "below the first floor, not in its Kitchen")]
    [TestCase("unplaced", null)]
    public void TheNodesPlaceDecidesTheRoom(string node, string? expected)
    {
        Heard(node, -60, 0.4);
        Heard("bathroom", -72, 1.5);
        Assert.That(Room(), Is.EqualTo(expected));
    }

    [TestCase(-70, 0.4, "Bedroom", Description = "exactly 10 dB louder")]
    [TestCase(-69, 0.4, null, Description = "loudest, but not by enough")]
    [TestCase(-72, 2.5, "Bedroom")]
    [TestCase(-72, 2.6, null, Description = "too far away to be beside it")]
    [TestCase(-72, double.NaN, null)]
    public void ItMustBeMuchLouderAndClose(double nextRssi, double distance, string? expected)
    {
        Heard("bedroom", -60, distance);
        Heard("bathroom", nextRssi, 1.5);
        Assert.That(Room(), Is.EqualTo(expected));
    }

    [Test]
    public void OnlyCurrentReadingsAreCompared()
    {
        Heard("bedroom", -60, 0.4);
        Assert.That(Room(), Is.Null, "one node leaves nothing to compare with");

        Heard("bathroom", -62, 0.5, secondsAgo: 60);
        Assert.That(Room(), Is.Null, "an expired reading is not a second node");

        Heard("landing", -80, 6);
        Assert.That(Room(), Is.EqualTo("Bedroom"), "the expired reading no longer competes");
    }

    [Test]
    public async Task PublishedRoomFollowsTheNode_ThenReturnsToTheScenario()
    {
        var bathroom = _fx.State.Floors["second"].Rooms.Values.Single(r => r.Name == "Bathroom");
        var fit = new Point3D(4.8, 2, 4); // 20 cm on the wrong side of the wall
        _device.Scenarios.Add(new Scenario(null, new FixedAt(fit, bathroom), "second"));
        _device.KalmanFilter.Reset(fit);

        var reports = new List<DeviceReport>();
        var publisher = new Mock<IDeviceStatePublisher>();
        publisher.Setup(p => p.Reported(_device)).Returns(new ReportedDeviceState());
        publisher.Setup(p => p.PublishAsync(_device, It.IsAny<DeviceReport>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((Device _, DeviceReport r, bool _, CancellationToken _) => reports.Add(r))
            .ReturnsAsync(true);
        var locator = new MultiScenarioLocator(null!, _fx.State, publisher.Object, Mock.Of<IDeviceHistoryWriter>(),
            new GlobalEventDispatcher(), Mock.Of<ILeaseService>(), NullLogger<MultiScenarioLocator>.Instance);

        Heard("bedroom", -60, 0.4);
        Heard("bathroom", -72, 1.5);
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bedroom"));
        Assert.That(reports[^1].BestScenario, Is.EqualTo("second"));
        Assert.That(reports[^1].Location!.Value.X, Is.EqualTo(4.8).Within(0.01), "the position stays with the fit");
        Assert.That(_device.Room?.Name, Is.EqualTo("Bedroom"), "the UI shows the published room");
        Assert.That(DeviceExplanation.From(_device).Hints, Has.Some.Contains("much louder than any other node"));

        Heard("bathroom", -66, 1);
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bathroom"));

        Heard("bathroom", -72, 1.5);
        _device.SetAnchor(new DeviceAnchor(fit, _fx.State.Floors["second"], bathroom));
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bathroom"), "an anchor sets its own room");
        Assert.That(_device.CloseNode, Is.Null);
    }

    private sealed class FixedAt(Point3D location, Room room) : ILocate
    {
        public bool Locate(Scenario scenario)
        {
            scenario.ResetLocation(location);
            scenario.Confidence = 80;
            scenario.Room = room;
            scenario.Floor = room.Floor;
            return true;
        }
    }
}
