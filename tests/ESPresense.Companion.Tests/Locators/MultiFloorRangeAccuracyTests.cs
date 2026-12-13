using ESPresense.Locators;
using ESPresense.Models;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Moq;

namespace ESPresense.Companion.Tests.Locators;

[TestFixture]
public class MultiFloorRangeAccuracyTests
{
    private ConfigLoader _loader = null!;
    private State _state = null!;
    private string _configDir = null!;

    [SetUp]
    public async Task Setup()
    {
        _configDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_configDir);
        await File.WriteAllTextAsync(Path.Combine(_configDir, "config.yaml"), "floors: []\n");
        _loader = new ConfigLoader(_configDir);
        await _loader.LoadAsync();
        _state = new State(_loader, new NodeTelemetryStore(new Mock<IMqttCoordinator>().Object));
    }

    [TearDown]
    public async Task TearDown()
    {
        await _loader.StopAsync(CancellationToken.None);
        _loader.Dispose();
        Directory.Delete(_configDir, true);
    }

    [TestCase(1.3, 0)]
    [TestCase(3.2, 0)]
    [TestCase(4.3, 0)]
    [TestCase(1.3, 0.03)]
    [TestCase(4.3, 0.03)]
    public void Locate_UsesRangesToChooseFloorEvenWhenClosestNodeIsDownstairs(double deviceZ, double logNoise)
    {
        var config = _loader.Config!;
        config.Locators.MultiFloor.Weighting.Props = new Dictionary<string, double> { ["sigma"] = 0.25 };
        config.Floors = new[]
        {
            new ConfigFloor { Id = "ground", Bounds = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 10.0, 8.0, 3.0 } } },
            new ConfigFloor { Id = "upper", Bounds = new[] { new[] { 0.0, 0.0, 3.0 }, new[] { 10.0, 8.0, 6.0 } } }
        };
        // The downstairs node under the device is physically closest even for upstairs truth.
        // Distant nodes on both floors must still supply the geometry that resolves its height.
        var layout = new[]
        {
            (new Point3D(4, 4, 2.8), "ground"),
            (new Point3D(0, 0, 1), "ground"), (new Point3D(10, 0, 2), "ground"),
            (new Point3D(0, 8, 0.5), "ground"), (new Point3D(10, 8, 1.5), "ground"),
            (new Point3D(0, 0, 4), "upper"), (new Point3D(10, 0, 5), "upper"),
            (new Point3D(0, 8, 5.3), "upper"), (new Point3D(10, 8, 3.7), "upper")
        };
        config.Nodes = layout.Select((n, i) => new ConfigNode
        {
            Id = $"n{i}", Point = new[] { n.Item1.X, n.Item1.Y, n.Item1.Z }, Floors = new[] { n.Item2 }
        }).ToArray();
        _state.Apply(config);

        var random = new Random(7301);
        for (var sample = 0; sample < 12; sample++)
        {
            var truth = new Point3D(3.5 + random.NextDouble(), 3.5 + random.NextDouble(), deviceZ);
            var device = new Device("test-device", null, TimeSpan.FromSeconds(30));
            foreach (var node in _state.Nodes.Values.OrderBy(n => n.Id))
            {
                // Bounded multiplicative range noise, corresponding to additive RSSI noise.
                var distance = truth.DistanceTo(node.Location) * Math.Exp(logNoise * (2 * random.NextDouble() - 1));
                device.Nodes[node.Id] = new DeviceToNode(device, node)
                {
                    Distance = distance, DistVar = Math.Pow(distance * logNoise, 2), LastHit = DateTime.UtcNow
                };
            }
            var closest = device.Nodes.Values.MinBy(n => n.Distance)!;
            Assert.That(closest.Node.Floors!.Single().Id, Is.EqualTo("ground"));
            var scenario = new Scenario(config, new MultiFloorMultilateralizer(device, _state), "MultiFloor");

            scenario.Locate();

            Assert.That(scenario.Trace?.Outcome, Is.EqualTo(LocatorOutcome.Solved), $"sample {sample}");
            Assert.That(scenario.Fit.DistanceTo(truth), Is.LessThan(logNoise == 0 ? 0.03 : 0.5), $"sample {sample}: {scenario.Fit}");
            Assert.That(scenario.Floor?.Id, Is.EqualTo(deviceZ < 3 ? "ground" : "upper"), $"sample {sample}");
        }
    }
}
