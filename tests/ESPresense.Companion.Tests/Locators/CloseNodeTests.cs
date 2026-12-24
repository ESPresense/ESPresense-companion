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

    private void Heard(string node, double rssi, double? offset = 0, double secondsAgo = 0) =>
        _device.Nodes[node] = new DeviceToNode(_device, _fx.State.Nodes[node])
        {
            Rssi = rssi,
            RssiRxOffset = offset,
            RefRssi = -65,
            LastHit = DateTime.UtcNow.AddSeconds(-secondsAgo)
        };

    private readonly DateTime _start = DateTime.UtcNow;

    private string? RoomAt(double seconds)
    {
        CloseNode.Update(_device, _fx.State.Floors.Values, _start.AddSeconds(seconds));
        return _device.CloseNode?.Room.Name;
    }

    private string? SettledRoom()
    {
        CloseNode.Clear(_device);
        RoomAt(0);
        return RoomAt(5);
    }

    [TestCase("bedroom", "Bedroom")]
    [TestCase("outside_wall", "Family", Description = "only one room is at an outside wall")]
    [TestCase("shared_wall", null, Description = "it cannot tell Kitchen from Family")]
    [TestCase("landing", null, Description = "between rooms")]
    [TestCase("basement", null, Description = "below the first floor, not in its Kitchen")]
    [TestCase("unplaced", null)]
    public void TheNodesPlaceDecidesTheRoom(string node, string? expected)
    {
        Heard(node, -60);
        Heard("bathroom", -72);
        Assert.That(SettledRoom(), Is.EqualTo(expected));
    }

    [TestCase(-60, -70, "Bedroom", Description = "exactly 10 dB louder")]
    [TestCase(-60, -69, null, Description = "loudest, but not by enough")]
    [TestCase(-75, -90, "Bedroom", Description = "10 dB below its strength at 1 m")]
    [TestCase(-76, -90, null, Description = "too weak to be beside it")]
    public void ItMustBeMuchLouderAndStrong(double rssi, double next, string? expected)
    {
        Heard("bedroom", rssi);
        Heard("bathroom", next);
        Assert.That(SettledRoom(), Is.EqualTo(expected));
    }

    [Test]
    public void ReceiverOffsetsDoNotDecide()
    {
        Heard("bedroom", -58, offset: 12);
        Heard("bathroom", -70);
        Assert.That(SettledRoom(), Is.Null, "both nodes received -70 dBm");

        Heard("bedroom", -72, offset: -12);
        Assert.That(SettledRoom(), Is.EqualTo("Bedroom"), "it received -60 dBm");
    }

    [Test]
    public void TheLeadMustLast_AndEndsBelowTheLowerLimit()
    {
        Heard("bedroom", -60);
        Heard("bathroom", -72);
        Assert.That(RoomAt(0), Is.Null);
        Assert.That(RoomAt(4), Is.Null);

        Heard("bathroom", -69);
        Assert.That(RoomAt(4.5), Is.Null);
        Heard("bathroom", -72);
        Assert.That(RoomAt(5), Is.Null, "the lead was lost, so the time starts again");
        Assert.That(RoomAt(9.9), Is.Null);
        Assert.That(RoomAt(10), Is.EqualTo("Bedroom"));

        Heard("bathroom", -67);
        Assert.That(RoomAt(11), Is.EqualTo("Bedroom"), "7 dB keeps it");
        Heard("bathroom", -66);
        Assert.That(RoomAt(12), Is.Null, "6 dB does not");
    }

    [Test]
    public void AnotherNodeTakingTheLeadEndsItAtOnce()
    {
        Heard("bedroom", -60);
        Heard("bathroom", -72);
        Assert.That(SettledRoom(), Is.EqualTo("Bedroom"));

        Heard("bathroom", -48);
        Assert.That(RoomAt(6), Is.Null);
        Assert.That(RoomAt(11), Is.EqualTo("Bathroom"));
    }

    [Test]
    public void OnlyCurrentReadingsAreCompared()
    {
        Heard("bedroom", -60);
        Assert.That(SettledRoom(), Is.Null, "one node leaves nothing to compare with");

        Heard("bathroom", -62, secondsAgo: 60);
        Assert.That(SettledRoom(), Is.Null, "an expired reading is not a second node");

        Heard("landing", -80);
        Assert.That(SettledRoom(), Is.EqualTo("Bedroom"), "the expired reading no longer competes");
    }

    [Test]
    public async Task PublishedRoomFollowsTheNode_ThenReturnsToTheScenario()
    {
        var bathroom = _fx.State.Floors["second"].Rooms.Values.Single(r => r.Name == "Bathroom");
        var fit = new Point3D(4.8, 2, 4); // 20 cm on the wrong side of the wall
        _device.Scenarios.Add(new Scenario(null, new FixedAt(fit, bathroom), "second"));
        _device.KalmanFilter.Reset(fit);

        var reports = new List<DeviceReport>();
        var changes = new List<bool>();
        var publisher = new Mock<IDeviceStatePublisher>();
        publisher.Setup(p => p.Reported(_device)).Returns(new ReportedDeviceState());
        publisher.Setup(p => p.PublishAsync(_device, It.IsAny<DeviceReport>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((Device _, DeviceReport r, bool changed, CancellationToken _) => { reports.Add(r); changes.Add(changed); })
            .ReturnsAsync(true);
        var locator = new MultiScenarioLocator(null!, _fx.State, publisher.Object, Mock.Of<IDeviceHistoryWriter>(),
            new GlobalEventDispatcher(), Mock.Of<ILeaseService>(), NullLogger<MultiScenarioLocator>.Instance);

        Heard("bedroom", -60);
        Heard("bathroom", -72);
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bathroom"), "not yet for 5 seconds");
        _device.LeadingNode = (_fx.State.Nodes["bedroom"], DateTime.UtcNow.AddSeconds(-5));
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bedroom"));
        Assert.That(changes[^1], Is.True, "announced even if the other floor's room has the same name");
        await locator.ProcessDevice(_device);
        Assert.That(changes[^1], Is.False, "announced once");
        Assert.That(reports[^1].BestScenario, Is.EqualTo("second"));
        Assert.That(reports[^1].Location!.Value.X, Is.EqualTo(4.8).Within(0.01), "the position stays with the fit");
        Assert.That(_device.Room?.Name, Is.EqualTo("Bedroom"), "the UI shows the published room");
        Assert.That(DeviceExplanation.From(_device).Hints, Has.Some.Contains("much louder than any other node"));

        Heard("bathroom", -66);
        await locator.ProcessDevice(_device);
        Assert.That(_device.CloseNode, Is.Null);
        Assert.That(reports[^1].State, Is.EqualTo("Bedroom"), "held like any other room change");
        Assert.That(DeviceExplanation.From(_device).Hints, Has.Some.Contains("has left Bedroom"));
        _device.OutsideSince = DateTime.UtcNow.AddSeconds(-10);
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bathroom"));

        Heard("bathroom", -72);
        _device.SetAnchor(new DeviceAnchor(fit, _fx.State.Floors["second"], bathroom));
        await locator.ProcessDevice(_device);
        Assert.That(reports[^1].State, Is.EqualTo("Bathroom"), "an anchor sets its own room");
        Assert.That(_device.CloseNode, Is.Null);
    }

    private sealed class FixedAt(Point3D location, Room room) : ILocate
    {
        private bool _located;

        public bool Locate(Scenario scenario)
        {
            scenario.ResetLocation(location);
            scenario.Confidence = 80;
            scenario.Room = room;
            scenario.Floor = room.Floor;
            return !_located && (_located = true); // moved only the first time
        }
    }
}
