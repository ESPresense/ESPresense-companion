using ESPresense.Locators;
using ESPresense.Models;
using ESPresense.Optimizers;
using ESPresense.Services;
using ESPresense.Utils;
using MathNet.Spatial.Euclidean;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Optimizers;

public class DirectionalAntennaTests
{
    private static readonly ConfigAntenna Profile = new() { GMaxDb = 4, PatternExponent = 0.3, BackLoss = 8 };

    [TestCase(null, null)]
    [TestCase(90, null)]
    [TestCase(null, 0)]
    public void MissingEitherAngleIsIsotropic(double? az, double? el)
        => Assert.That(AntennaGain.Db(Profile, az, el, Point3D.Origin, new Point3D(0, 5, 0)), Is.Zero);

    [Test]
    public void BoresightAndBackLobeHaveConfiguredGainDifference()
    {
        Assert.That(AntennaGain.Db(Profile, 0, 0, Point3D.Origin, new Point3D(0, 5, 0)), Is.EqualTo(4).Within(1e-10));
        Assert.That(AntennaGain.Db(Profile, 0, 0, Point3D.Origin, new Point3D(0, -5, 0)), Is.EqualTo(-4).Within(1e-10));
    }

    [Test]
    public void PredictAndRangingScoreUseTheSameGainAndQuantizedAngles()
    {
        var rx = new OptNode { Id = "rx", Location = Point3D.Origin, Antenna = Profile };
        var tx = new OptNode { Id = "anchor", Location = new Point3D(0, 5, 0), IsAnchor = true };
        var snapshot = new OptimizationSnapshot { Measures = new() { new Measure { Rx = rx, Tx = tx, Rssi = -59 + 4 - 30 * Math.Log10(5), RssiRxOffset = 0, RefRssi = -59 } } };
        var proposal = new OptimizationResults { Nodes = new() { ["rx"] = new() { Absorption = 3, Azimuth = 359, Elevation = 1 } } }.QuantizeForApplication();
        var score = proposal.Evaluate(new() { snapshot }, id => new NodeSettings(id));
        Assert.That(score.RMSE, Is.LessThan(1e-10));
        Assert.That(proposal.Nodes["rx"].Azimuth, Is.Zero);
        proposal.Nodes["rx"].Elevation = null;
        Assert.That(proposal.Evaluate(new() { snapshot }, id => new NodeSettings(id)).RMSE, Is.GreaterThan(1));
    }

    [Test]
    public async Task OrientationPersistsOnCompanionTopicAndResetClearsIt()
    {
        var mqtt = new Mock<IMqttCoordinator>();
        mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>())).Returns(Task.CompletedTask);
        using var store = new NodeSettingsStore(mqtt.Object, NullLogger<NodeSettingsStore>.Instance);
        await store.Set("rx", new NodeSettings("rx") { Calibration = { Azimuth = 90, Elevation = 15 } });
        Assert.That(store.Get("rx").Calibration.Azimuth, Is.EqualTo(90));
        mqtt.Verify(m => m.EnqueueAsync("espresense/companion/antenna/rx/orientation", It.Is<string>(s => s.Contains("90") && s.Contains("15")), true), Times.Once);
        mqtt.Verify(m => m.EnqueueAsync(It.Is<string>(s => s.StartsWith("espresense/rooms/")), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        await store.ResetCalibration("rx");
        Assert.That(store.Get("rx").Calibration.Azimuth, Is.Null);
        Assert.That(store.Get("rx").Calibration.Elevation, Is.Null);
        mqtt.Verify(m => m.EnqueueAsync("espresense/companion/antenna/rx/orientation", null, true), Times.Once);
    }

    [Test]
    public void JointFitLearnsDirectionalReceiverWithoutFittingAnchorTransmitters()
    {
        using var configLoader = new ConfigLoader(Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString()));
        var mqtt = new Mock<IMqttCoordinator>();
        var state = new State(configLoader, new NodeTelemetryStore(mqtt.Object));
        state.Apply(new Config { Optimization = new ConfigOptimization { Enabled = true } });
        var rx = new OptNode { Id = "rx", Location = Point3D.Origin, Antenna = Profile };
        var os = new OptimizationSnapshot();
        for (int az = 15; az < 360; az += 30)
        for (int el = -45; el <= 45; el += 45)
        {
            double a = az * Math.PI / 180, e = el * Math.PI / 180;
            var p = new Point3D(5 * Math.Sin(a) * Math.Cos(e), 5 * Math.Cos(a) * Math.Cos(e), 5 * Math.Sin(e));
            os.Measures.Add(new Measure { Rx = rx, Tx = new OptNode { Id = $"anchor-{az}-{el}", Location = p, IsAnchor = true }, Rssi = -59 - 30 * Math.Log10(5) + AntennaGain.Db(Profile, 90, 15, rx.Location, p), RefRssi = -59, RssiRxOffset = 0 });
        }
        var fitted = new PerNodeAbsorptionRxTx(state, NullLogger<PerNodeAbsorptionRxTx>.Instance).Optimize(os, new());
        Assert.That(fitted.Nodes.Keys, Is.EquivalentTo(new[] { "rx" }));
        Assert.That(fitted.Nodes["rx"].Azimuth, Is.EqualTo(90).Within(15));
        Assert.That(fitted.Nodes["rx"].Elevation, Is.EqualTo(15).Within(15));
        Assert.That(fitted.Evaluate(new() { os }, id => new NodeSettings(id)).RMSE, Is.LessThan(0.5));
        rx.Antenna = null;
        var isotropic = new PerNodeAbsorptionRxTx(state, NullLogger<PerNodeAbsorptionRxTx>.Instance).Optimize(os, new());
        Assert.That(isotropic.Nodes["rx"].Azimuth, Is.Null);
        Assert.That(isotropic.Nodes["rx"].Elevation, Is.Null);
    }

    [Test]
    public async Task RetainedOrientationSurvivesStoreRestartAndFirmwareEcho()
    {
        var mqtt = new Mock<IMqttCoordinator>();
        var ready = new TaskCompletionSource<Func<MQTTnet.MqttApplicationMessageReceivedEventArgs, Task>>();
        mqtt.SetupAdd(m => m.MqttMessageReceivedAsync += It.IsAny<Func<MQTTnet.MqttApplicationMessageReceivedEventArgs, Task>>())
            .Callback<Func<MQTTnet.MqttApplicationMessageReceivedEventArgs, Task>>(h => ready.TrySetResult(h));
        using var store = new NodeSettingsStore(mqtt.Object, NullLogger<NodeSettingsStore>.Instance);
        await store.StartAsync(CancellationToken.None);
        try
        {
            var receive = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var message = new MQTTnet.MqttApplicationMessageBuilder().WithTopic("espresense/companion/antenna/attributes/orientation").WithPayload("{\"Azimuth\":135,\"Elevation\":30}").Build();
            await receive(new MQTTnet.MqttApplicationMessageReceivedEventArgs("test", message, new MQTTnet.Packets.MqttPublishPacket(), null!));
            Assert.That(store.Get("attributes").Calibration.Azimuth, Is.EqualTo(135));
            Assert.That(store.Get("attributes").Calibration.Elevation, Is.EqualTo(30));
        }
        finally { await store.StopAsync(CancellationToken.None); }
    }

    [Test]
    public void AnchorJudgeRemovesTheSameDirectionalGainAsTheFit()
    {
        var position = new Point3D(0, 5, 0);
        var readings = new[] { new Point3D(0, 0, 0), new Point3D(4, 0, 0), new Point3D(0, 8, 0) }
            .Select((p, i) => new AnchorReading($"rx{i}", p, -59 - 30 * Math.Log10(p.DistanceTo(position)) + AntennaGain.Db(Profile, 0, 0, p, position), Profile)).ToList();
        var anchors = new[] { new AnchorReadings("anchor", position, readings) };
        var score = AnchorFit.Evaluate(anchors, _ => (0, 3), (r, p) => AntennaGain.Db(r.Antenna, 0, 0, r.RxLocation, p));
        Assert.That(score["anchor"].Sse, Is.LessThan(1e-15));
        Assert.That(AnchorFit.Evaluate(anchors, _ => (0, 3))["anchor"].Sse, Is.GreaterThan(1));
    }

    [Test]
    public void SnapshotKeepsReceiverProfileWhenTheNodeWasSeenAsATransmitterFirst()
    {
        using var cl = new ConfigLoader(Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString()));
        var state = new State(cl, new NodeTelemetryStore(Mock.Of<IMqttCoordinator>()));
        state.Apply(new Config { Nodes = new[] { new ConfigNode { Id = "a", Antenna = "pcb_ifa", Point = new double[] { 0, 0, 0 } }, new ConfigNode { Id = "b", Point = new double[] { 0, 5, 0 } } } });
        var a = state.Nodes["a"]; var b = state.Nodes["b"];
        a.RxNodes["b"] = new() { Tx = a, Rx = b, LastHit = DateTime.UtcNow };
        b.RxNodes["a"] = new() { Tx = b, Rx = a, LastHit = DateTime.UtcNow };
        var snapshot = state.ReadMeasures();
        var receiver = snapshot.Measures.Single(m => m.Rx.Id == "a").Rx;
        Assert.That(receiver.Antenna, Is.Not.Null);
        receiver.Antenna!.GMaxDb = 99;
        Assert.That(a.AntennaProfile!.GMaxDb, Is.Not.EqualTo(99), "Snapshots must own their antenna metadata");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RefinementUpdatesTheKalmanFilterOnceOrDiscardsTheTrial(bool abandon)
    {
        var actual = new Scenario(null, Mock.Of<ILocate>(), "actual");
        var expected = new Scenario(null, Mock.Of<ILocate>(), "expected");
        actual.ResetLocation(Point3D.Origin);
        expected.ResetLocation(Point3D.Origin);
        actual.BeginRefinement();
        actual.UpdateLocation(new Point3D(10, 0, 0));
        actual.UpdateLocation(new Point3D(7, 0, 0));
        actual.UpdateLocation(new Point3D(5, 0, 0));
        actual.EndRefinement(!abandon);
        if (!abandon) expected.UpdateLocation(new Point3D(5, 0, 0));
        Assert.That(actual.Location, Is.EqualTo(expected.Location));
        Assert.That(actual.Fit, Is.EqualTo(expected.Fit));
        Assert.That(actual.LastLocation, Is.EqualTo(expected.LastLocation));
    }

    private sealed class Probe(Device d, Floor f, State s, bool fail) : BaseMultilateralizer(d, f, s)
    {
        public readonly List<DeviceToNode[]> Passes = new();
        public readonly List<double> Distances = new();
        protected override bool LocateCore(Scenario scenario)
        {
            InitializeScenario(scenario, out var nodes, out _);
            Passes.Add(nodes);
            Distances.Add(nodes[0].Distance);
            if (fail && Passes.Count == 2) throw new InvalidOperationException("probe");
            scenario.UpdateLocation(new Point3D(0, 5, 0));
            scenario.Confidence = 100;
            return true;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LocalizationEnrichesDetachedReadingsAndAlwaysCleansUp(bool fail)
    {
        var mqtt = new Mock<IMqttCoordinator>();
        mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>())).Returns(Task.CompletedTask);
        using var store = new NodeSettingsStore(mqtt.Object, NullLogger<NodeSettingsStore>.Instance);
        using var cl = new ConfigLoader(Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString()));
        var state = new State(cl, new NodeTelemetryStore(mqtt.Object), NullLoggerFactory.Instance, store);
        state.Apply(new Config { Floors = new[] { new ConfigFloor { Id = "floor" } }, Nodes = new[] { new ConfigNode { Id = "rx", Antenna = "pcb_ifa", Floors = new[] { "floor" }, Point = new double[] { 0, 0, 0 } } } });
        await store.Set("rx", new NodeSettings("rx") { Calibration = { Azimuth = 0, Elevation = 0, Absorption = 3 } });
        var device = new Device("device", null, TimeSpan.FromSeconds(30));
        device.Nodes["rx"] = new(device, state.Nodes["rx"]) { Distance = 5, LastHit = DateTime.UtcNow };
        var locator = new Probe(device, state.Floors["floor"], state, fail);
        var scenario = new Scenario(state.Config, locator, "probe");
        if (fail) Assert.Throws<InvalidOperationException>(() => locator.Locate(scenario));
        else locator.Locate(scenario);
        Assert.That(locator.Distances[1], Is.GreaterThan(5));
        Assert.That(locator.Passes[0][0], Is.SameAs(locator.Passes[1][0]));
        Assert.That(locator.Passes[0][0].Distance, Is.EqualTo(5));
        Assert.That(device.Nodes["rx"].Distance, Is.EqualTo(5));
    }
}
