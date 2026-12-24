using ESPresense.Companion.Tests.Models;
using ESPresense.Controllers;
using ESPresense.Events;
using ESPresense.Locators;
using ESPresense.Models;
using ESPresense.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Locators;

/// <summary>"Changing rooms" in specs/fusion.md.</summary>
public class RoomHoldTests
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
              - name: Hall
                points: [[0, 5], [10, 5], [10, 6], [0, 6]]
          - id: second
            name: Second Floor
            bounds: [[0, 0, 3], [10, 10, 6]]
            rooms:
              - name: Bedroom
                points: [[5, 0], [10, 0], [10, 5], [5, 5]]
              - name: Office
                points: [[0, 0], [5, 0], [5, 5], [0, 5]]
              - name: Hall
                points: [[0, 5], [10, 5], [10, 6], [0, 6]]
        nodes:
          - { id: bedroom, point: [7, 2, 4], floors: ["second"] }
        """;

    private readonly DateTime _start = DateTime.UtcNow;
    private YamlStateFixture _fx = null!;
    private Device _device = null!;
    private Scenario _scenario = null!;

    [SetUp]
    public async Task SetUp()
    {
        _fx = await YamlStateFixture.LoadAsync(Yaml);
        _device = new Device("test:hold", null, TimeSpan.FromSeconds(30));
        _scenario = new Scenario(null, new StaysPut(), "first");
        _device.Scenarios.Add(_scenario);
    }

    [TearDown]
    public async Task TearDown() => await _fx.DisposeAsync();

    /// <summary>Puts the scenario in a room, or between rooms on a floor, and returns what is reported.</summary>
    private string? At(double seconds, string floor, string? room)
    {
        Place(floor, room);
        RoomHold.Update(_device, _scenario, _start.AddSeconds(seconds));
        return _device.Reported!.Room?.Name ?? _device.Reported.Floor?.Name;
    }

    private void Place(string floor, string? room)
    {
        _scenario.Floor = _fx.State.Floors[floor];
        _scenario.Room = room == null ? null : _fx.State.Floors[floor].Rooms.Values.Single(r => r.Name == room);
    }

    [Test]
    public void ArrivingIsReportedAtOnce() => Assert.That(At(0, "first", "Kitchen"), Is.EqualTo("Kitchen"));

    [Test]
    public void AShortTripOutIsNotReported_AndDoesNotCountTowardsTheNext()
    {
        At(0, "first", "Kitchen");
        Assert.That(At(1, "first", "Family"), Is.EqualTo("Kitchen"));
        Assert.That(At(10, "first", "Family"), Is.EqualTo("Kitchen"));
        Assert.That(At(10.5, "first", "Kitchen"), Is.EqualTo("Kitchen"));
        Assert.That(At(12, "first", "Family"), Is.EqualTo("Kitchen"));
        Assert.That(At(21.9, "first", "Family"), Is.EqualTo("Kitchen"));
        Assert.That(At(22, "first", "Family"), Is.EqualTo("Family"));
    }

    [Test]
    public void FlickerBetweenNewRooms_DoesNotKeepTheOldOne()
    {
        At(0, "first", "Kitchen");
        At(1, "first", "Hall");
        At(5, "first", "Family");
        Assert.That(At(11, "first", "Hall"), Is.EqualTo("Hall"));
    }

    [Test]
    public void FlickerOnANewFloor_DoesNotKeepTheOldFloor()
    {
        At(0, "first", "Kitchen");
        At(1, "second", "Bedroom");
        At(4, "second", null);
        At(8, "second", "Office");
        Assert.That(At(11, "second", "Bedroom"), Is.EqualTo("Bedroom"));
    }

    [Test]
    public void BetweenRooms_IsHeldAndReportedLikeARoom()
    {
        At(0, "second", "Bedroom");
        Assert.That(At(1, "second", null), Is.EqualTo("Bedroom"));
        Assert.That(At(11, "second", null), Is.EqualTo("Second Floor"));
        Assert.That(At(12, "second", "Office"), Is.EqualTo("Second Floor"));
        Assert.That(At(13, "second", null), Is.EqualTo("Second Floor"));
    }

    [Test]
    public void SameRoomNameOnAnotherFloor_IsAnotherRoom()
    {
        At(0, "first", "Hall");
        At(1, "second", "Hall");
        Assert.That(_device.Reported!.Floor!.Id, Is.EqualTo("first"));
        At(11, "second", "Hall");
        Assert.That(_device.Reported!.Floor!.Id, Is.EqualTo("second"));
    }

    [Test]
    public void BesideANode_IsReportedAtOnce_AndHeldAfterwards()
    {
        At(0, "first", "Kitchen");
        var bedroom = _fx.State.Floors["second"].Rooms.Values.Single(r => r.Name == "Bedroom");
        _device.CloseNode = new CloseNode(_fx.State.Nodes["bedroom"], bedroom);
        Assert.That(At(1, "first", "Kitchen"), Is.EqualTo("Bedroom"));

        _device.CloseNode = null;
        Assert.That(At(2, "first", "Kitchen"), Is.EqualTo("Bedroom"));
        Assert.That(At(12, "first", "Kitchen"), Is.EqualTo("Kitchen"));
    }

    [Test]
    public void ADeviceThatGoesQuiet_IsQueuedWhenTheWaitEnds()
    {
        var tracker = new DeviceTracker(_fx.State, null!, null!, null!, null!);
        _device.Track = true;
        _device.LastCalculated = _start.AddSeconds(1);
        _fx.State.Devices[_device.Id] = _device;
        At(0, "first", "Kitchen");
        At(1, "first", "Family");

        tracker.MarkIdleDevices(_start.AddSeconds(10.9));
        Assert.That(tracker.PendingProcessCount, Is.Zero);

        tracker.MarkIdleDevices(_start.AddSeconds(11));
        Assert.That(tracker.PendingProcessCount, Is.EqualTo(1));

        Assert.That(At(11, "first", "Family"), Is.EqualTo("Family"));
        Assert.That(RoomHold.IsDue(_device, _start.AddSeconds(20)), Is.False, "reported, so not queued again");
    }

    [Test]
    public async Task PublishedState_IsHeld_ButNotWhenAwayOrAnchored()
    {
        var published = new List<string?>();
        var publisher = new Mock<IDeviceStatePublisher>();
        publisher.Setup(p => p.Reported(_device)).Returns(new ReportedDeviceState());
        publisher.Setup(p => p.PublishAsync(_device, It.IsAny<DeviceReport>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((Device _, DeviceReport r, bool _, CancellationToken _) => published.Add(r.State))
            .ReturnsAsync(true);
        var locator = new MultiScenarioLocator(null!, _fx.State, publisher.Object, Mock.Of<IDeviceHistoryWriter>(),
            new GlobalEventDispatcher(), Mock.Of<ILeaseService>(), NullLogger<MultiScenarioLocator>.Instance);
        _scenario.UpdateLocation(new MathNet.Spatial.Euclidean.Point3D(2, 2, 1));
        _scenario.Confidence = 80;

        async Task Locate(string room)
        {
            Place("first", room);
            await locator.ProcessDevice(_device);
        }

        _scenario.LastHit = DateTime.UtcNow;
        await Locate("Kitchen");
        await Locate("Family");
        Assert.That(published, Is.EqualTo(new[] { "Kitchen", "Kitchen" }));
        Assert.That(_device.Room?.Name, Is.EqualTo("Kitchen"), "the UI shows the published room");

        _scenario.LastHit = DateTime.UtcNow.AddMinutes(-5);
        await Locate("Family");
        Assert.That(published[^1], Is.EqualTo(DeviceReport.NotHome));

        _scenario.LastHit = DateTime.UtcNow;
        _scenario.Confidence = 80;
        await Locate("Family");
        Assert.That(published[^1], Is.EqualTo("Family"), "back home, reported at once");

        _device.SetAnchor(new DeviceAnchor(new MathNet.Spatial.Euclidean.Point3D(2, 2, 1), _scenario.Floor, null));
        await Locate("Family");
        Assert.That(_device.Reported, Is.Null);
    }

    private sealed class StaysPut : ILocate
    {
        public bool Locate(Scenario scenario) => false;
    }
}
