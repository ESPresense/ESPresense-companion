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
    public async Task Exclusion_RoundTripsYamlAndCloneWithoutSharingTheList()
    {
        await using var fx = await YamlStateFixture.LoadAsync("optimization:\n  exclude: [anchor:fridge, excluded]\n");
        var original = fx.State.Config!.Optimization;
        var clone = original.Clone();

        clone.Exclude[0] = "different";

        Assert.That(original.Exclude, Is.EqualTo(new[] { "anchor:fridge", "excluded" }));
        await fx.Loader.SaveSectionAsync("optimization", original);
        Assert.That(fx.Loader.Config!.Optimization.Exclude, Is.EqualTo(original.Exclude));
        Assert.That(new ConfigOptimization().Exclude, Is.Empty, "existing configurations keep every calibration source enabled");
    }

    [Test]
    public async Task ExcludedNode_LeavesBothCalibrationRolesButKeepsItsLocationAndReadings()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Layout + "\noptimization:\n  exclude: [EXCLUDED]\n");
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
        await using var fx = await YamlStateFixture.LoadAsync(Layout + "\noptimization:\n  exclude: [ANCHOR:FRIDGE]\n");
        var anchor = AddReadings(fx.State);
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

        fx.State.Config!.Optimization.Exclude = Array.Empty<string>();
        Assert.That(fx.State.ReadMeasures().Measures.Count(m => m.Tx.IsAnchor), Is.EqualTo(2),
            "re-enabling an anchor allows current readings again without recreating its position");
    }

    [Test]
    public async Task Exclusions_MatchWholeIdsRatherThanPrefixesOrWildcards()
    {
        await using var fx = await YamlStateFixture.LoadAsync(Layout + "\noptimization:\n  exclude: [anchor, excl, '*']\n");
        AddReadings(fx.State);

        Assert.That(fx.State.ReadMeasures().Measures, Has.Count.EqualTo(4));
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

        await fx.Loader.UpdateOptimizationAsync(optimization => optimization.Exclude = new[] { badAnchor.Id });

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

        await fx.Loader.UpdateOptimizationAsync(optimization => optimization.Exclude = new[] { "EXCLUDED" });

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

        await fx.Loader.UpdateOptimizationAsync(optimization => optimization.Exclude = Array.Empty<string>());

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
