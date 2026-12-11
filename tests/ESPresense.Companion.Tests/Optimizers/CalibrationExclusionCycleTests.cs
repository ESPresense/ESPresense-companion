using ESPresense.Companion.Tests.Models;
using ESPresense.Models;
using ESPresense.Optimizers;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ESPresense.Companion.Tests.Optimizers;

public class CalibrationExclusionCycleTests
{
    private static OptimizationSnapshot HistoricalSnapshot()
    {
        var receiver = new OptNode { Id = "rx", Location = new Point3D(0, 0, 0) };
        var snapshot = new OptimizationSnapshot();
        for (var i = 0; i < 5; i++)
        {
            var distance = i + 2;
            snapshot.Measures.Add(new Measure
            {
                Tx = new OptNode { Id = $"tx{i}", Location = new Point3D(distance, 0, 0) },
                Rx = receiver, Rssi = -59 - 30 * Math.Log10(distance), RefRssi = -59, Distance = distance
            });
        }
        var blocked = new OptNode { Id = "blocked", Location = new Point3D(3, 3, 0) };
        snapshot.Measures.Add(new Measure { Tx = blocked, Rx = receiver, Rssi = -20, RefRssi = -59, Distance = 1 });
        snapshot.Measures.Add(new Measure { Tx = receiver, Rx = blocked, Rssi = -100, RefRssi = -59, Distance = 50 });
        snapshot.Measures.Add(new Measure
        {
            Tx = new OptNode { Id = "anchor:fridge", IsAnchor = true, Location = new Point3D(2, 2, 0) },
            Rx = receiver, Rssi = -10, RefRssi = -72, Distance = 0.1
        });
        return snapshot;
    }

    private sealed class ProbeOptimizer(Action? duringFit = null) : IOptimizer
    {
        public string Name => "Probe";
        public OptimizationSnapshot? Training { get; private set; }
        public string[] SettingsIds { get; private set; } = Array.Empty<string>();

        public OptimizationResults Optimize(OptimizationSnapshot os, Dictionary<string, NodeSettings> existingSettings)
        {
            Training = os;
            SettingsIds = existingSettings.Keys.ToArray();
            duringFit?.Invoke();
            return new OptimizationResults
            {
                Nodes = new Dictionary<string, ProposedValues>
                {
                    ["rx"] = new() { Absorption = 3 },
                    ["blocked"] = new() { Absorption = 4, TxRefRssi = -50 }
                }
            };
        }
    }

    [Test]
    public void Exclusion_FiltersHistoricalTrainingAndValidationAndStripsExcludedProposals()
    {
        var training = HistoricalSnapshot();
        var heldOut = HistoricalSnapshot();
        var optimizer = new ProbeOptimizer();
        var config = new ConfigOptimization();
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BlOcKeD", "ANCHOR:FRIDGE" };

        var cycle = OptimizationCycle.Evaluate(training, new[] { training, heldOut }, config,
            new[] { optimizer }, id => new NodeSettings(id), dryRun: true, DateTime.UtcNow, excluded);

        Assert.Multiple(() =>
        {
            Assert.That(optimizer.Training!.Measures, Has.Count.EqualTo(5));
            Assert.That(optimizer.SettingsIds, Does.Not.Contain("blocked"));
            Assert.That(optimizer.SettingsIds, Does.Not.Contain("anchor:fridge"));
            Assert.That(cycle.Report.TrainingMeasures, Is.EqualTo(5));
            Assert.That(cycle.Report.Baseline.Samples, Is.EqualTo(5));
            Assert.That(cycle.Report.EvalSnapshots, Is.EqualTo(1));
            Assert.That(cycle.Report.Proposals.Single().Nodes.Keys, Does.Not.Contain("blocked"));
            Assert.That(cycle.SelectedResults, Is.Not.Null, "the remaining exact-fit receiver proposal still wins");
            Assert.That(cycle.SelectedResults!.Nodes.Keys, Is.EquivalentTo(new[] { "rx" }));
            Assert.That(cycle.Residuals!.Nodes.Select(n => n.Id), Does.Not.Contain("blocked"));
            Assert.That(cycle.Residuals.Nodes.Select(n => n.Id), Does.Not.Contain("anchor:fridge"));
        });
    }

    [Test]
    public async Task ExclusionChangedDuringFit_DoesNotPublishTheOldPolicyProposal()
    {
        await using var fx = await YamlStateFixture.LoadAsync("optimization:\n  enabled: true\n");
        var mqtt = new Mock<IMqttCoordinator>();
        mqtt.Setup(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>())).Returns(Task.CompletedTask);
        var settings = new NodeSettingsStore(mqtt.Object, NullLogger<NodeSettingsStore>.Instance);
        var runner = new OptimizationRunner(fx.State, settings, NullLogger<OptimizationRunner>.Instance,
            fx.Loader, Mock.Of<ILeaseService>(), NullLoggerFactory.Instance);
        var policy = fx.State.Config!.Optimization;
        var snapshot = HistoricalSnapshot();
        snapshot.Measures.RemoveAll(m => m.Tx.Id == "blocked" || m.Rx.Id == "blocked" || m.Tx.IsAnchor);
        var optimizer = new ProbeOptimizer(() =>
            fx.State.Devices["rx"] = new Device("rx", null, TimeSpan.FromSeconds(30)) { Calibrate = false });

        await runner.RunCycleAsync(snapshot, new[] { snapshot }, policy, new List<IOptimizer> { optimizer });

        mqtt.Verify(m => m.EnqueueAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
        Assert.That(runner.LastCycle!.Report.Applied, Is.False);
    }

    [Test]
    public async Task QueuedDryRun_UsesExclusionsSavedWhileItWaited()
    {
        await using var fx = await YamlStateFixture.LoadAsync("optimization:\n  enabled: false\n");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var reads = 0;
        var settings = new Mock<NodeSettingsStore>(Mock.Of<IMqttCoordinator>(), NullLogger<NodeSettingsStore>.Instance);
        settings.Setup(s => s.Get(It.IsAny<string>())).Returns((string id) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release the first dry run.");
            }
            return new NodeSettings(id);
        });
        var runner = new OptimizationRunner(fx.State, settings.Object, NullLogger<OptimizationRunner>.Instance,
            fx.Loader, Mock.Of<ILeaseService>(), NullLoggerFactory.Instance);
        runner.Snapshots.AddRange(Enumerable.Range(0, 4).Select(i =>
        {
            var snapshot = HistoricalSnapshot();
            snapshot.Timestamp = DateTime.UtcNow.AddMinutes(i - 4);
            return snapshot;
        }));

        var first = runner.DryRunAsync(null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = runner.DryRunAsync(null);
        try
        {
            fx.State.Devices["anchor:fridge"] = new Device("anchor:fridge", null, TimeSpan.FromSeconds(30)) { Calibrate = false };
        }
        finally
        {
            release.Set();
        }

        Assert.ThrowsAsync<OptimizerUnavailableException>(async () => await first,
            "a running dry result must not describe the old calibration sources as current");
        var result = await queued;
        Assert.That(result.Report.TrainingMeasures, Is.EqualTo(14));
        Assert.That(result.Report.Baseline.Samples, Is.EqualTo(14));
        Assert.That(result.Residuals?.Nodes.Select(n => n.Id), Does.Not.Contain("anchor:fridge"));
    }
}
