using ESPresense.Models;
using ESPresense.Optimizers;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Models;

public class CalibrationExclusionTests
{
    private const string Layout = """
        nodes:
          - id: excluded
            name: Excluded
            point: [0, 0, 1]
          - id: kept
            name: Kept
            point: [4, 0, 1]
        """;

    private const string LayoutWithExcludedNode = """
        nodes:
          - id: excluded
            name: Excluded
            point: [0, 0, 1]
            calibrate: false
          - id: kept
            name: Kept
            point: [4, 0, 1]
        """;

    private static Task SetNodeCalibrate(YamlStateFixture fx, bool calibrate) =>
        fx.Loader.UpdateNodesAsync(nodes => nodes.Single(n => n.GetId() == "excluded").Calibrate = calibrate);

    private static Device AddReadings(State state)
    {
        var excluded = state.Nodes["excluded"];
        var kept = state.Nodes["kept"];
        foreach (var (tx, rx) in new[] { (excluded, kept), (kept, excluded) })
            tx.RxNodes[rx.Id] = new RxNode
            {
                Tx = tx, Rx = rx, Rssi = -75, RefRssi = -59, Distance = 4, LastHit = DateTime.UtcNow
            };

        var device = new Device("anchor:fridge", null, TimeSpan.FromSeconds(30)) { Name = "Anchor" };
        device.SetAnchor(new DeviceAnchor(new Point3D(2, 2, 1), null, null));
        foreach (var node in new[] { excluded, kept })
            device.Nodes[node.Id] = new DeviceToNode(device, node)
            {
                Rssi = -70, RefRssi = -65, Distance = 3, LastHit = DateTime.UtcNow
            };
        state.Devices[device.Id] = device;
        return device;
    }

    [Test]
    public async Task CalibrateFlag_RoundTripsYamlAndCloneAndDefaultsToUsed()
    {
        await using var fx = await YamlStateFixture.LoadAsync(LayoutWithExcludedNode);
        var nodes = fx.State.Config!.Nodes;

        Assert.That(nodes.Select(n => n.Calibrate), Is.EqualTo(new[] { false, true }));
        Assert.That(nodes[0].Clone().Calibrate, Is.False);
        Assert.That(new ConfigNode().Calibrate, Is.True, "existing configurations keep every node in calibration");
        Assert.That(fx.State.Nodes["excluded"].Calibrate, Is.False);
        Assert.That(fx.State.CalibrationExcluded(), Is.EquivalentTo(new[] { "excluded" }));
    }

    [Test]
    public async Task ExcludedNode_LeavesBothCalibrationRolesButKeepsItsLocationAndReadings()
    {
        await using var fx = await YamlStateFixture.LoadAsync(LayoutWithExcludedNode);
        var anchor = AddReadings(fx.State);
        var node = fx.State.Nodes["excluded"];
        var before = node.Location;

        var measures = fx.State.ReadMeasures().Measures;

        Assert.That(measures, Has.Count.EqualTo(1));
        Assert.That(measures[0].Tx.Id, Is.EqualTo(anchor.Id));
        Assert.That(measures[0].Rx.Id, Is.EqualTo("kept"));
        Assert.Multiple(() =>
        {
            Assert.That(node.Stationary, Is.True);
            Assert.That(node.Location, Is.EqualTo(before));
            Assert.That(node.RxNodes, Has.Count.EqualTo(1));
            Assert.That(anchor.Nodes, Contains.Key(node.Id));
        });

        var settings = new NodeSettingsStore(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        var calibration = new CalibrationService(fx.State, settings).Calculate();
        Assert.That(calibration.Excluded, Is.EquivalentTo(new[] { "Excluded" }));
        var matrix = calibration.Matrix;
        Assert.That(matrix["Excluded"], Contains.Key("Kept"), "raw link diagnostics remain available after opting out");
        Assert.That(matrix["Anchor"], Contains.Key("Excluded"));
    }

    [Test]
    public async Task ExcludedAnchor_KeepsItsAnchoredPositionAndRawDiagnostics()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Layout);
        var anchor = AddReadings(fx.State);
        anchor.Calibrate = false;
        var before = anchor.Location;

        var measures = fx.State.ReadMeasures().Measures;

        Assert.That(measures, Has.Count.EqualTo(2), "the two node-to-node measurements remain eligible");
        Assert.That(measures.All(m => !m.Tx.IsAnchor), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(anchor.IsAnchored, Is.True);
            Assert.That(anchor.Location, Is.EqualTo(before));
            Assert.That(anchor.Nodes, Has.Count.EqualTo(2));
        });

        var settings = new NodeSettingsStore(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        var calibration = new CalibrationService(fx.State, settings).Calculate();
        Assert.That(calibration.Excluded, Is.EquivalentTo(new[] { "Anchor" }));
        Assert.That(calibration.Matrix["Anchor"], Has.Count.EqualTo(2));

        anchor.Calibrate = true;
        Assert.That(fx.State.ReadMeasures().Measures.Count(m => m.Tx.IsAnchor), Is.EqualTo(2),
            "re-enabling an anchor allows current readings again without recreating its position");
    }

    [Test]
    public async Task ExcludingBadAnchor_RecalculatesEligibleMetricsAndResetsBestWhileKeepingItsLinksVisible()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Layout);
        var badAnchor = AddReadings(fx.State);
        badAnchor.Nodes["excluded"].Distance = 30;
        badAnchor.Nodes["kept"].Distance = 40;
        for (var i = 0; i < 2; i++)
        {
            var reference = new Device($"reference:{i}", null, TimeSpan.FromSeconds(30)) { Name = $"Reference {i}" };
            var location = new Point3D(1 + 2 * i, 2 + 2 * i, 1);
            reference.SetAnchor(new DeviceAnchor(location, null, null));
            foreach (var node in fx.State.Nodes.Values)
                reference.Nodes[node.Id] = new DeviceToNode(reference, node)
                {
                    Distance = location.DistanceTo(node.Location), RefRssi = -65, Rssi = -70, LastHit = DateTime.UtcNow
                };
            fx.State.Devices[reference.Id] = reference;
        }
        using var settings = new NodeSettingsStore(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        var service = new CalibrationService(fx.State, settings);
        var before = service.Calculate();
        Assert.That(before.RMSE, Is.GreaterThan(10));
        Assert.That(before.BestRMSE, Is.EqualTo(before.RMSE), "enough links establish a best-seen baseline");

        // As when the device's settings arrive over MQTT with the flag turned off.
        using var deviceSettings = new DeviceSettingsStore(Mock.Of<IMqttCoordinator>(), fx.State);
        deviceSettings.ApplyToDevice(badAnchor.Id, new DeviceSettings { Name = "Anchor", X = 2, Y = 2, Z = 1, Calibrate = false });
        Assert.That(badAnchor.IsAnchored, Is.True);

        var reset = fx.State.RecordCalibrationMetrics(null, null);
        Assert.That(reset, Is.EqualTo(((double?)null, (double?)null)),
            "best-seen metrics for the previous eligibility set must not survive a policy change");
        var after = service.Calculate();
        Assert.Multiple(() =>
        {
            Assert.That(after.RMSE, Is.Zero.Within(1e-9));
            Assert.That(after.R, Is.EqualTo(1).Within(1e-9));
            Assert.That(after.BestRMSE, Is.Zero.Within(1e-9));
            Assert.That(after.Matrix["Anchor"]["Excluded"].Distance, Is.EqualTo(30));
            Assert.That(after.Matrix["Anchor"]["Kept"].Distance, Is.EqualTo(40));
            Assert.That(after.Excluded, Contains.Item("Anchor"));
        });
    }

    [Test]
    public void FullyExcludedHistory_DropsEmptyTimestampsAndStaysEmptyOnReenable()
    {
        var snapshot = new OptimizationSnapshot
        {
            Timestamp = DateTime.UtcNow.AddMinutes(-20),
            Measures = new List<Measure>
            {
                new()
                {
                    Tx = new OptNode { Id = "blocked", Location = new Point3D(0, 0, 0) },
                    Rx = new OptNode { Id = "kept", Location = new Point3D(4, 0, 0) }
                }
            }
        };
        var store = new OptimizationSnapshotStore();
        store.AddRange(new[] { snapshot });

        store.Exclude(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BLOCKED" });

        Assert.That(store.ToArray(), Is.Empty, "an empty old snapshot must not count as mature calibration history");
        Assert.That(store.MeasurementCount, Is.Zero);
        store.Exclude(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Assert.That(store.ToArray(), Is.Empty);
    }

    [Test]
    public async Task ConfigReload_PurgesRunnerHistoryAndDiagnosticsWithoutResurrectingSamplesOnReenable()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Layout);
        AddReadings(fx.State);
        using var settings = new NodeSettingsStore(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        using var runner = new OptimizationRunner(fx.State, settings, NullLogger<OptimizationRunner>.Instance,
            fx.Loader, Mock.Of<ILeaseService>(), NullLoggerFactory.Instance);
        var now = DateTime.UtcNow;
        var history = Enumerable.Range(0, 4).Select(i =>
        {
            var snapshot = fx.State.ReadMeasures();
            snapshot.Timestamp = now.AddMinutes(-20 + 6 * i);
            return snapshot;
        }).ToArray();
        runner.Snapshots.AddRange(history);
        var diagnostics = new OptimizerDebugService(runner, fx.State);
        Assert.That(diagnostics.GetStatus().MeasurementCount, Is.EqualTo(16));
        Assert.That(diagnostics.GetMeasures().Cells, Has.Count.EqualTo(4));
        fx.State.OptimizerState.TrainingSamples = 8;
        fx.State.OptimizerState.ValidationSamples = 8;

        await SetNodeCalibrate(fx, false);

        var status = diagnostics.GetStatus();
        var training = diagnostics.GetMeasures();
        Assert.Multiple(() =>
        {
            Assert.That(status.SnapshotCount, Is.EqualTo(4));
            Assert.That(status.MeasurementCount, Is.EqualTo(4));
            Assert.That(status.Split!.TrainingMeasures, Is.EqualTo(2));
            Assert.That(status.Split.ValidationMeasures, Is.EqualTo(2));
            Assert.That(training.Cells, Has.Count.EqualTo(1));
            Assert.That(training.Cells.Single().Tx, Is.EqualTo("anchor:fridge"));
            Assert.That(training.Cells.Single().Rx, Is.EqualTo("kept"));
            Assert.That(fx.State.OptimizerState.MeasurementCount, Is.EqualTo(4));
            Assert.That(fx.State.OptimizerState.TrainingSamples, Is.Zero);
            Assert.That(fx.State.OptimizerState.ValidationSamples, Is.Zero);
        });

        await SetNodeCalibrate(fx, true);

        Assert.That(runner.Snapshots.MeasurementCount, Is.EqualTo(4),
            "re-enabling a source must not resurrect its excluded historical samples");
        Assert.That(runner.Snapshots.ToArray().Select(s => s.Measures.Count), Is.All.EqualTo(1));
        Assert.That(diagnostics.GetStatus().MeasurementCount, Is.EqualTo(4));
        Assert.That(new CalibrationService(fx.State, settings).Calculate().Excluded, Is.Empty);

        var fresh = runner.Snapshots.Take(fx.State);
        Assert.That(fresh.Measures, Has.Count.EqualTo(4), "new current readings may participate after re-enabling");
        Assert.That(diagnostics.GetStatus().MeasurementCount, Is.EqualTo(8));
    }

    [Test]
    public void HistoryExclusion_RemovesBothRolesAndPreventsOldSamplesBeingReintroduced()
    {
        var blocked = new OptNode { Id = "excluded", Location = new Point3D(0, 0, 1) };
        var kept = new OptNode { Id = "kept", Location = new Point3D(4, 0, 1) };
        var anchor = new OptNode { Id = "anchor:fridge", IsAnchor = true, Location = new Point3D(2, 2, 1) };
        var unaffected = new Measure { Tx = anchor, Rx = kept, Distance = 3, Rssi = -70, RefRssi = -65 };
        var snapshot = new OptimizationSnapshot
        {
            Timestamp = DateTime.UtcNow.AddMinutes(-5),
            Measures = new List<Measure>
            {
                new() { Tx = blocked, Rx = kept }, new() { Tx = kept, Rx = blocked },
                new() { Tx = anchor, Rx = blocked }, unaffected
            }
        };
        var store = new OptimizationSnapshotStore();
        store.AddRange(new[] { snapshot });
        var racingSnapshot = new OptimizationSnapshot
        {
            Timestamp = snapshot.Timestamp,
            Measures = new List<Measure>(snapshot.Measures)
        };

        store.Exclude(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EXCLUDED" });
        store.AddRange(new[] { racingSnapshot }); // A concurrent producer may still hold a pre-change snapshot.

        Assert.That(store.ToArray().SelectMany(s => s.Measures), Is.All.SameAs(unaffected));
        Assert.That(store.MeasurementCount, Is.EqualTo(2));
        Assert.That(store.ToArray().Select(s => s.Timestamp), Is.All.EqualTo(snapshot.Timestamp));
    }
}

public class DeviceCalibrateFlagTests
{
    [Test]
    public async Task DeviceSettings_TurnTheFlagOffAndBackOnAndTheOptimizerHistoryFollows()
    {
        await using var fx = await YamlStateFixture.LoadAsync("nodes:\n  - id: kept\n    point: [4, 0, 1]\n");
        var device = new Device("anchor:fridge", null, TimeSpan.FromSeconds(30));
        fx.State.Devices[device.Id] = device;
        using var deviceSettings = new DeviceSettingsStore(Mock.Of<IMqttCoordinator>(), fx.State);
        using var nodeSettings = new NodeSettingsStore(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        using var runner = new OptimizationRunner(fx.State, nodeSettings, NullLogger<OptimizationRunner>.Instance,
            fx.Loader, Mock.Of<ILeaseService>(), NullLoggerFactory.Instance);
        var kept = new OptNode { Id = "kept", Location = new Point3D(4, 0, 1) };
        runner.Snapshots.AddRange(new[]
        {
            new OptimizationSnapshot
            {
                Timestamp = DateTime.UtcNow,
                Measures = new List<Measure>
                {
                    new() { Tx = new OptNode { Id = device.Id, IsAnchor = true, Location = new Point3D(2, 2, 1) }, Rx = kept },
                    new() { Tx = new OptNode { Id = "other", Location = new Point3D(0, 0, 1) }, Rx = kept }
                }
            }
        });

        deviceSettings.ApplyToDevice(device.Id, new DeviceSettings { X = 2, Y = 2, Z = 1, Calibrate = false });
        runner.SyncCalibrationExclusions();

        Assert.That(device.IsAnchored, Is.True, "turning calibration off leaves the anchor in place");
        Assert.That(fx.State.CalibrationExcluded(), Is.EquivalentTo(new[] { device.Id }));
        Assert.That(runner.Snapshots.MeasurementCount, Is.EqualTo(1));

        // Settings saved before the flag existed carry no value: the device is used.
        deviceSettings.ApplyToDevice(device.Id, new DeviceSettings { X = 2, Y = 2, Z = 1 });
        Assert.That(fx.State.CalibrationExcluded(), Is.Empty);
    }

    [Test]
    public void DeviceSettingsPayload_OmitsTheFlagUnlessItIsSet()
    {
        Assert.That(ESPresense.Utils.MqttPayloads.DeviceSettings(new DeviceSettings { Id = "a" }), Does.Not.Contain("calibrate"));
        Assert.That(ESPresense.Utils.MqttPayloads.DeviceSettings(new DeviceSettings { Id = "a", Calibrate = false }), Does.Contain("\"calibrate\":false"));
    }
}
