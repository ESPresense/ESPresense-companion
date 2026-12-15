using System.Text.Json;
using ESPresense.Controllers;
using ESPresense.Models;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Models;

public class StateAnchorTests
{
    private readonly Point3D _reference = new(3, 4, 12);
    private readonly List<(string Topic, string? Payload)> _sent = [];
    private readonly Mock<IDeviceHistoryWriter> _history = new();
    private State _state = null!;
    private Device _device = null!;
    private MultiScenarioLocator _locator = null!;
    private DeviceStatePublisher _publisher = null!;
    private const string StateTopic = "espresense/companion/test:anchor";
    private const string Attributes = StateTopic + "/attributes";

    [SetUp]
    public void SetUp()
    {
        _sent.Clear();
        var mqtt = new Mock<IMqttCoordinator>();
        mqtt.Setup(m => m.TryEnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), true))
            .Callback<string, string?, bool>((t, p, _) => _sent.Add((t, p)))
            .ReturnsAsync(true);
        _state = new State(new ConfigLoader(""), new NodeTelemetryStore(mqtt.Object));
        // Equal ranges put the calculated position at the origin.
        _state.Apply(new Config
        {
            Locators = new ConfigLocators { NadarayaWatson = new() { Enabled = true }, NearestNode = new() { Enabled = true } },
            Floors = [new ConfigFloor { Id = "floor", Name = "Floor", Bounds = [[-5, -5, -1], [10, 10, 15]] }],
            Nodes =
            [
                new ConfigNode { Id = "a", Point = [-1, -1, 0] },
                new ConfigNode { Id = "b", Point = [1, 0, 0] },
                new ConfigNode { Id = "c", Point = [0, 1, 0] }
            ]
        });
        _device = new Device("test:anchor", null, TimeSpan.FromSeconds(30)) { Track = true, Calibrate = false };
        _device.SetAnchor(new DeviceAnchor(_reference, _state.Floors["floor"], null));
        foreach (var scenario in _state.GetScenarios(_device)) _device.Scenarios.Add(scenario);
        foreach (var (id, node) in _state.Nodes)
            _device.Nodes[id] = new DeviceToNode(_device, node) { Distance = 2, LastHit = DateTime.UtcNow };

        _publisher = new DeviceStatePublisher(mqtt.Object);
        _history.Invocations.Clear();
        _locator = new MultiScenarioLocator(null!, _state, _publisher, _history.Object, new GlobalEventDispatcher(),
            Mock.Of<ILeaseService>(), NullLogger<MultiScenarioLocator>.Instance);
    }

    [TearDown]
    public void TearDown() => _locator.Dispose();

    private JsonElement LastAttributes() => JsonSerializer.Deserialize<JsonElement>(_sent.Last(s => s.Topic == Attributes).Payload!);

    [Test]
    public async Task Solved_ReportsDistanceToFilteredPositionAndKeepsAnchor()
    {
        await _locator.ProcessDevice(_device);
        var attributes = LastAttributes();

        Assert.That(_device.CalculatedLocation, Is.EqualTo(new Point3D()));
        Assert.That(_device.Location, Is.EqualTo(_reference));
        Assert.That(_sent.Select(s => s.Topic), Is.EqualTo(new[] { StateTopic, Attributes }));
        Assert.That(_sent[0].Payload, Is.EqualTo("Floor"));
        Assert.That(attributes.GetProperty("x").GetDouble(), Is.EqualTo(3));
        Assert.That(attributes.GetProperty("y").GetDouble(), Is.EqualTo(4));
        Assert.That(attributes.GetProperty("z").GetDouble(), Is.EqualTo(12));
        Assert.That(attributes.GetProperty("confidence").GetInt32(), Is.EqualTo(100));
        Assert.That(attributes.GetProperty("best_scenario").GetString(), Is.EqualTo("Anchored"));
        Assert.That(attributes.GetProperty("error").GetDouble(), Is.EqualTo(13));
        Assert.That(attributes.GetProperty("last_seen").GetDateTime(), Is.EqualTo(_device.Nodes.Values.Max(n => n.LastHit)));
        _history.VerifyNoOtherCalls();

        _sent.Clear();
        await _locator.ProcessDevice(_device);
        Assert.That(_sent, Is.Empty);
    }

    [Test]
    public async Task MovingAnchor_DoesNotSeedFilterAndZeroErrorIsExplicit()
    {
        await _locator.ProcessDevice(_device);
        _sent.Clear();
        _device.SetAnchor(new DeviceAnchor(new Point3D(), _state.Floors["floor"], null));
        await _locator.ProcessDevice(_device);

        Assert.That(_sent.Single().Topic, Is.EqualTo(Attributes));
        Assert.That(LastAttributes().GetProperty("error").GetDouble(), Is.Zero);
    }

    [Test]
    public async Task CalculatedMovement_AccumulatesFromLastSuccessfulReport()
    {
        await _locator.ProcessDevice(_device);
        _sent.Clear();
        var first = _publisher.Reported(_device);
        _publisher.Remember(_device, first with { AnchorFix = new Point3D(0.05, 0, 0) });
        await _locator.ProcessDevice(_device);
        Assert.That(_sent, Is.Empty);

        _publisher.Remember(_device, first with { AnchorFix = new Point3D(0.11, 0, 0) });
        await _locator.ProcessDevice(_device);
        Assert.That(_sent.Single().Topic, Is.EqualTo(Attributes));
        Assert.That(_publisher.Reported(_device).AnchorFix, Is.EqualTo(_device.CalculatedLocation));
    }

    [Test]
    public async Task FallbackClearsErrorAndRegainingFixRestoresItWithoutStateChanges()
    {
        await _locator.ProcessDevice(_device);
        _sent.Clear();
        _device.Nodes["a"].LastHit = null;
        await _locator.ProcessDevice(_device);
        Assert.That(_sent.Single().Topic, Is.EqualTo(Attributes));
        Assert.That(LastAttributes().TryGetProperty("error", out _), Is.False);

        _device.Nodes["a"].LastHit = DateTime.UtcNow;
        await _locator.ProcessDevice(_device);
        Assert.That(_sent.Select(s => s.Topic), Is.EqualTo(new[] { Attributes, Attributes }));
        Assert.That(LastAttributes().GetProperty("error").GetDouble(), Is.EqualTo(_device.CalculatedLocation!.Value.DistanceTo(_reference)));
    }

    [Test]
    public async Task SilentAnchor_ReportsNotHomeAndRemovesError()
    {
        await _locator.ProcessDevice(_device);
        _sent.Clear();
        foreach (var n in _device.Nodes.Values) n.LastHit = DateTime.UtcNow.AddMinutes(-1);
        await _locator.ProcessDevice(_device);

        Assert.That(_sent[0], Is.EqualTo((StateTopic, "not_home")));
        Assert.That(LastAttributes().TryGetProperty("error", out _), Is.False);
        Assert.That(_device.Location, Is.EqualTo(_reference));
    }

    [Test]
    public async Task UnknownAnchorRoomAndFloor_DoNotInheritTheCalculatedPlace()
    {
        _device.SetAnchor(new DeviceAnchor(_reference, null, null));
        await _locator.ProcessDevice(_device);

        Assert.That(_device.BestScenario!.Floor, Is.Not.Null);
        Assert.That(_device.Floor, Is.Null);
        Assert.That(_device.Room, Is.Null);
        Assert.That(_sent[0], Is.EqualTo((StateTopic, "not_home")));
        Assert.That(LastAttributes().GetProperty("error").GetDouble(), Is.EqualTo(13));
    }

    [Test]
    public async Task Unanchoring_RepublishesOrdinaryAttributesEvenIfNothingMoved()
    {
        await _locator.ProcessDevice(_device);
        _sent.Clear();
        _device.SetAnchor(null);
        await _locator.ProcessDevice(_device);

        Assert.That(_sent.Single().Topic, Is.EqualTo(Attributes));
        Assert.That(LastAttributes().TryGetProperty("error", out _), Is.False);
        Assert.That(_device.Location, Is.EqualTo(_device.CalculatedLocation));
        Assert.That(LastAttributes().GetProperty("best_scenario").GetString(), Is.EqualTo("Floor"));
    }

    [Test]
    public async Task UnanchoringWithoutANewPosition_ReplacesRetainedErrorWithLastSeen()
    {
        await _locator.ProcessDevice(_device);
        var seen = _device.LastSeen;
        _sent.Clear();
        _device.SetAnchor(null);
        foreach (var node in _device.Nodes.Values) node.LastHit = null;
        foreach (var scenario in _device.Scenarios) scenario.LastHit = null;
        await _locator.ProcessDevice(_device);

        Assert.That(_sent[0], Is.EqualTo((StateTopic, "not_home")));
        Assert.That(LastAttributes().EnumerateObject().Single().Name, Is.EqualTo("last_seen"));
        Assert.That(LastAttributes().GetProperty("last_seen").GetDateTime(), Is.EqualTo(seen));
        _history.VerifyNoOtherCalls();
    }
}
