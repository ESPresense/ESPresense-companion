using Microsoft.Extensions.Logging.Abstractions;
using ESPresense.Models;
using ESPresense.Optimizers;
using ESPresense.Services;
using MathNet.Spatial.Euclidean;
using Moq;

namespace ESPresense.Companion.Tests.Optimizers;

/// <summary>
/// Node-to-node data has a gauge freedom: residual = rssi(rxOffset) - txRef + 10*absorption*log10(d)
/// is unchanged when every receiver's rxOffset and every node's txRef go up k together (rssi is
/// published as raw + rxOffset, so "every transmitter k dB hot" and "every receiver k dB hot" look the
/// same). Anchored devices break it, because a device is ranged with its own rssi@1m and nothing
/// changes that: their txRef is held, not fitted. These tests build a home with known per-receiver
/// gain errors and a few anchors whose rssi@1m (-65) differs from the nodes' (-59), so holding an
/// anchor anywhere but its rssi@1m shows up as a wrong rxOffset.
/// </summary>
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class AnchorGaugeTests
{
    private State _state = null!;
    private ConfigLoader _configLoader = null!;
    private string _configDir = null!;

    private const double NodeTxRef = -59;
    private const double AnchorRefRssi = -65;
    private const double Absorption = 3.0;

    private static readonly (string Id, double X, double Y, double Z)[] NodeLayout =
    {
        ("n01", 7.5, 5.0, 1.0),
        ("n02", 0.5, 1.0, 0.5),
        ("n03", 6.0, 0.5, 0.4),
        ("n04", 15.0, 3.0, 1.2),
        ("n05", 11.0, 9.0, 0.4),
        ("n06", 3.5, 6.5, 2.0),
        ("n07", 2.0, 15.5, 0.5),
        ("n08", 13.0, 13.0, 1.0),
    };

    private static readonly (string Id, double X, double Y, double Z)[] AnchorLayout =
    {
        ("a1", 4.0, 3.0, 0.8),
        ("a2", 10.0, 11.0, 1.1),
        ("a3", 14.0, 6.5, 0.3),
    };

    /// <summary>Per-receiver gain error: the rxOffset that cancels it, so what rxOffset should come out as. All inside the default -30..5 limits even shifted by the gauge.</summary>
    private static readonly Dictionary<string, double> Bias = new()
    {
        ["n01"] = -4, ["n02"] = -9, ["n03"] = -2, ["n04"] = -12,
        ["n05"] = -7, ["n06"] = -3, ["n07"] = -10, ["n08"] = -5,
    };

    [SetUp]
    public void Setup()
    {
        var mqtt = new Mock<IMqttCoordinator>();
        _configDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "cfg", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_configDir);
        _configLoader = new ConfigLoader(_configDir);
        _state = new State(_configLoader, new NodeTelemetryStore(mqtt.Object));
        _state.Apply(new Config { Optimization = new ConfigOptimization { Enabled = true } });
    }

    [TearDown]
    public async Task TearDown()
    {
        await _configLoader.StopAsync(CancellationToken.None);
        _configLoader.Dispose();
        try { Directory.Delete(_configDir, true); } catch { /* best effort */ }
    }

    private static OptNode Node((string Id, double X, double Y, double Z) l, bool anchor) =>
        new() { Id = l.Id, Name = l.Id, Location = new Point3D(l.X, l.Y, l.Z), IsAnchor = anchor };

    /// <summary>
    /// Exact RSSI for this home, published the way the firmware does (raw + rxOffset, with rxOffset 0 at
    /// capture): rssi = txRef - bias[rx] - 10*absorption*log10(d).
    /// </summary>
    private static OptimizationSnapshot Synth(bool nodeToNode = true, bool anchors = true)
    {
        var nodes = NodeLayout.Select(l => Node(l, false)).ToList();
        var os = new OptimizationSnapshot();
        void Add(OptNode tx, OptNode rx, double txRef)
        {
            var d = rx.Location.DistanceTo(tx.Location);
            os.Measures.Add(new Measure
            {
                Rx = rx,
                Tx = tx,
                Rssi = txRef - Bias[rx.Id] - 10 * Absorption * Math.Log10(d),
                RssiRxOffset = 0,
                RefRssi = txRef,
                Distance = d,
            });
        }

        if (nodeToNode)
            foreach (var tx in nodes)
                foreach (var rx in nodes.Where(rx => !ReferenceEquals(rx, tx)))
                    Add(tx, rx, NodeTxRef);
        if (anchors)
            foreach (var anchor in AnchorLayout.Select(l => Node(l, true)))
                foreach (var rx in nodes)
                    Add(anchor, rx, AnchorRefRssi);
        return os;
    }

    private static string[] NodeIds => NodeLayout.Select(l => l.Id).ToArray();
    private static string[] AnchorIds => AnchorLayout.Select(l => l.Id).ToArray();

    /// <summary>The true calibration, optionally moved k dB along the gauge: rxOffset + k, every node's txRef + k.</summary>
    private static OptimizationResults Calibration(double k = 0)
    {
        var or = new OptimizationResults();
        foreach (var id in NodeIds)
            or.Nodes[id] = new ProposedValues { Absorption = Absorption, RxOffsetRssi = Bias[id] + k, TxRefRssi = NodeTxRef + k };
        return or;
    }

    private static NodeSettings NoSettings(string id) => new(id);

    private const double Drift = 6;

    /// <summary>
    /// An incumbent that has drifted <see cref="Drift"/> dB along the gauge: every node's txRef configured
    /// at -53 instead of -59 and every rxOffset that much high. Node-to-node it fits perfectly; anchors see the drift.
    /// </summary>
    private static NodeSettings DriftedSettings(string id)
    {
        var ns = new NodeSettings(id);
        if (!Bias.ContainsKey(id)) return ns;
        ns.Calibration.TxRefRssi = (int)(NodeTxRef + Drift);
        ns.Calibration.RxOffsetRssi = (int)(Bias[id] + Drift);
        ns.Calibration.Absorption = Absorption;
        return ns;
    }

    private IOptimizer Make() => new PerNodeAbsorptionRxTx(_state, NullLogger<PerNodeAbsorptionRxTx>.Instance);

    /// <summary>
    /// The gauge itself, in the score the runner uses: without anchors, moving the calibration along
    /// it leaves node-to-node RMSE exactly where it was, so no data can choose; with anchors held at
    /// their rssi@1m, the same move costs the anchors' links k dB each.
    /// </summary>
    [Test]
    public void Evaluate_GaugeShift_IsInvisibleNodeToNode_ButNotWithAnchors()
    {
        const double k = 5;

        var nodesOnly = new List<OptimizationSnapshot> { Synth(anchors: false) };
        var trueNodesOnly = Calibration().Evaluate(nodesOnly, NoSettings);
        var shiftedNodesOnly = Calibration(k).Evaluate(nodesOnly, NoSettings);
        Assert.That(trueNodesOnly.RMSE, Is.EqualTo(0).Within(1e-9));
        Assert.That(shiftedNodesOnly.RMSE, Is.EqualTo(trueNodesOnly.RMSE).Within(1e-9),
            "node-to-node data alone cannot see a shift along the gauge");

        var withAnchors = new List<OptimizationSnapshot> { Synth() };
        var trueWithAnchors = Calibration().Evaluate(withAnchors, NoSettings);
        var shiftedWithAnchors = Calibration(k).Evaluate(withAnchors, NoSettings);
        Assert.That(trueWithAnchors.RMSE, Is.EqualTo(0).Within(1e-9));
        Assert.That(shiftedWithAnchors.RMSE, Is.GreaterThan(1.0), "anchors held at rssi@1m must make the gauge shift cost something");
    }

    /// <summary>
    /// An anchor is scored with the rssi@1m it was heard with in both frames, whatever a proposal or
    /// the settings store says about its txRef (before this fix the runner could apply one to the
    /// device's id, and the device frame would then score the anchor at that stale value or -59).
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Evaluate_Anchor_IsScoredAtItsRefRssi(bool deviceFrame)
    {
        var anchorsOnly = new List<OptimizationSnapshot> { Synth(nodeToNode: false) };
        var proposal = Calibration();
        foreach (var id in AnchorIds) proposal.Nodes[id] = new ProposedValues { TxRefRssi = -50 };
        NodeSettings Stale(string id)
        {
            var ns = new NodeSettings(id);
            if (AnchorIds.Contains(id)) ns.Calibration.TxRefRssi = -50;
            return ns;
        }

        var eval = proposal.Evaluate(anchorsOnly, Stale, deviceFrame);

        Assert.That(eval.Samples, Is.EqualTo(AnchorIds.Length * NodeIds.Length));
        Assert.That(eval.RMSE, Is.EqualTo(0).Within(1e-9), "the anchor should be predicted from its rssi@1m, not a txRef from a proposal or the store");
    }

    /// <summary>
    /// The fit itself. The incumbent has drifted 6 dB along the gauge (<see cref="DriftedSettings"/>: every node's txRef configured
    /// at -53 instead of -59), which node-to-node data cannot see, so without anchors the txRef prior
    /// keeps the fit on the drifted side of the ridge and every rxOffset comes out ~6 dB high. With
    /// anchors, whose txRef is held at their rssi@1m, the ridge is gone: rxOffset lands on the true
    /// gain errors and the node txRefs return to -59. (For per_node_absorption this also needs the
    /// txRef prior to let go of the common shift when anchors are present; held at the drifted
    /// incumbent it pulled rxOffset 2.5 dB back toward it.)
    /// </summary>
    [Test]
    public void Optimize_AnchorsPinTheGauge()
    {
        Dictionary<string, NodeSettings> Drifted() => NodeIds.ToDictionary(id => id, DriftedSettings);

        double MeanRxOffsetError(OptimizationResults r) => NodeIds.Average(id => r.Nodes[id].RxOffsetRssi!.Value - Bias[id]);

        var free = Make().Optimize(Synth(anchors: false), Drifted());
        var pinned = Make().Optimize(Synth(), Drifted());

        var freeError = MeanRxOffsetError(free);
        var pinnedError = MeanRxOffsetError(pinned);
        TestContext.WriteLine($"mean rxOffset error without anchors {freeError:0.00} dB, with anchors {pinnedError:0.00} dB");

        Assert.That(Math.Abs(freeError), Is.GreaterThan(2), "sanity: without anchors the fit should sit on the drifted side of the gauge");
        Assert.That(pinnedError, Is.EqualTo(0).Within(0.5), "anchors should place rxOffset in absolute terms");
        foreach (var id in NodeIds)
        {
            Assert.That(pinned.Nodes[id].RxOffsetRssi, Is.EqualTo(Bias[id]).Within(1.0), $"{id} rxOffset");
            Assert.That(pinned.Nodes[id].TxRefRssi, Is.EqualTo(NodeTxRef).Within(1.0), $"{id} txRef");
        }
    }

    /// <summary>
    /// An anchored device's txRef is not a parameter: no proposal names it, so the runner never
    /// publishes calibration to a device id, and the value it is held at is its rssi@1m. With anchors
    /// only, that is visible directly: holding them anywhere but -65 would push every rxOffset off by
    /// the difference.
    /// </summary>
    [Test]
    public void Optimize_NeverProposesTxRefForAnAnchor_AndHoldsItAtRefRssi()
    {
        foreach (var os in new[] { Synth(), Synth(nodeToNode: false) })
        {
            var results = Make().Optimize(os, new Dictionary<string, NodeSettings>());

            Assert.That(results.Nodes, Is.Not.Empty);
            foreach (var id in AnchorIds)
                Assert.That(results.Nodes.TryGetValue(id, out var pv) ? pv.TxRefRssi : null, Is.Null, $"{id} is anchored; its txRef must not be proposed");
            foreach (var id in NodeIds)
                Assert.That(results.Nodes[id].RxOffsetRssi, Is.EqualTo(Bias[id]).Within(1.0), $"{id} rxOffset with the anchors held at rssi@1m");
        }
    }

    /// <summary>
    /// The acceptance limit this fix leaves in place, pinned down so it is a known behaviour rather than a
    /// surprise. From the same drifted incumbent, the anchored fit recovers the true calibration and beats
    /// the incumbent node-to-node. But the device-frame gate scores it with every node's txRef held at the
    /// incumbent's -53, so the corrected rxOffset puts the 56 node-to-node links 6 dB out to fix the 24 anchor
    /// links, and the gate turns it down. While node links outnumber anchor links, a drifted incumbent is
    /// not walked back by this gate; changing that means changing the gate, which #1859 left as is.
    /// </summary>
    [Test]
    public void Cycle_DriftedIncumbent_RecoveryIsStillRejectedByTheDeviceFrameGate()
    {
        var training = Synth();
        var heldOut = new List<OptimizationSnapshot> { training, Synth(), Synth() };
        var optimization = new ConfigOptimization { Enabled = true, MinSamples = 5 };

        var cycle = OptimizationCycle.Evaluate(training, heldOut, optimization, new[] { Make() }, DriftedSettings, dryRun: true, DateTime.UtcNow);

        var proposal = cycle.Report.Proposals.Single();
        Assert.That(training.Measures.Count(m => m.Tx.IsAnchor), Is.LessThan(training.Measures.Count(m => !m.Tx.IsAnchor)), "sanity: node links outnumber anchor links");
        foreach (var id in NodeIds)
            Assert.That(proposal.Nodes[id].RxOffsetRssi, Is.EqualTo(Bias[id]).Within(1.0), $"sanity: {id} rxOffset recovered");
        Assert.That(proposal.Gates.Improvement.Passed, Is.True, "the recovery beats the drifted incumbent on the held-out data");
        Assert.That(proposal.Gates.DeviceFrame, Is.Not.Null);
        Assert.That(proposal.Gates.DeviceFrame!.Passed, Is.False, "with node txRefs held at the drifted incumbent, the recovery loses");
        Assert.That(proposal.Decision, Is.EqualTo(OptimizerGateDecision.DeviceFrame));
        Assert.That(cycle.Selected, Is.Null);
    }

    /// <summary>
    /// An anchor reading with no usable rssi@1m has nothing to hold its txRef at. Whatever builds the
    /// measure, it must not pin the fit to 0 dBm, nor be fitted like a node (which would propose a txRef
    /// for the device's id): the fit and the scoring both leave it out.
    /// </summary>
    [Test]
    public void AnchorWithoutRssiAt1m_IsLeftOutOfTheFitAndTheScore()
    {
        var os = Synth();
        var unusable = os.Measures.Where(m => m.Tx.Id == "a1").ToList();
        foreach (var m in unusable) m.RefRssi = 0;

        Assert.That(unusable.Select(m => m.HeldTxRef), Has.All.Null, "no rssi@1m, nothing to hold");
        Assert.That(unusable.Select(m => m.IsUnusableAnchor), Has.All.True);
        Assert.That(os.Measures.Where(m => m.Tx.Id == "a2").Select(m => m.HeldTxRef), Has.All.EqualTo(AnchorRefRssi));

        var results = Make().Optimize(os, new Dictionary<string, NodeSettings>());
        Assert.That(results.Nodes.ContainsKey("a1"), Is.False, "an anchor must never get a proposal, usable or not");
        foreach (var id in NodeIds)
            Assert.That(results.Nodes[id].RxOffsetRssi, Is.EqualTo(Bias[id]).Within(1.0), $"{id} rxOffset, from the anchors that do have an rssi@1m");

        var eval = Calibration().Evaluate(new List<OptimizationSnapshot> { os }, NoSettings);
        Assert.That(eval.Samples, Is.EqualTo(os.Measures.Count - unusable.Count), "scoring skips it too");
        Assert.That(eval.RMSE, Is.EqualTo(0).Within(1e-9));
    }

    /// <summary>
    /// A wrong anchor. With anchors present nothing but the anchor links places the gauge (the txRef prior
    /// lets go of the common shift), so an anchor whose rssi@1m is off moves every rxOffset. One of three
    /// equally-heard anchors reporting 3 dB hot should move rxOffset by about a third of that, in the
    /// direction the bias implies, and no node by more than the bias itself. This documents how much a
    /// single bad anchor costs, and catches a change that starts trusting one anchor over the rest.
    /// </summary>
    [Test]
    public void OneBiasedAnchor_MovesRxOffsetByItsShareOfTheBias()
    {
        const double bias = 3;
        var os = Synth();
        foreach (var m in os.Measures.Where(m => m.Tx.Id == "a1")) m.RefRssi += bias; // reports 3 dB hotter than it transmits

        var results = Make().Optimize(os, new Dictionary<string, NodeSettings>());

        var errors = NodeIds.ToDictionary(id => id, id => results.Nodes[id].RxOffsetRssi!.Value - Bias[id]);
        var mean = errors.Values.Average();
        TestContext.WriteLine($"one of {AnchorIds.Length} anchors {bias} dB hot: mean rxOffset error {mean:0.00} dB, range {errors.Values.Min():0.00}..{errors.Values.Max():0.00}");

        // Held 3 dB too high, the anchor predicts its links 3 dB louder than they are; raising rxOffset
        // (rssi is raw + rxOffset, so that raises the measured side) is how the fit meets it part way.
        Assert.That(mean, Is.EqualTo(bias / AnchorIds.Length).Within(0.5), "about the biased anchor's share of the bias");
        foreach (var (id, e) in errors)
            Assert.That(Math.Abs(e), Is.LessThan(bias), $"{id}: a single biased anchor must not move rxOffset by more than its bias");
    }

    /// <summary>
    /// The prior's re-centring on its own: with anchors present, where the incumbent's txRefs sit as a
    /// group must not matter, only how they sit relative to each other. The same data fitted from an
    /// incumbent on the true gauge and from one drifted 6 dB along it must give the same calibration.
    /// (Without the re-centring the drifted start pulled rxOffset 2.5 dB toward itself.) With no anchors the
    /// full prior is what places the gauge, so there the start must still matter.
    /// </summary>
    [Test]
    public void TxRefPrior_WithAnchors_IgnoresTheIncumbentsCommonOffset()
    {
        static NodeSettings OnGauge(string id)
        {
            var ns = new NodeSettings(id);
            if (!Bias.ContainsKey(id)) return ns;
            ns.Calibration.TxRefRssi = (int)NodeTxRef;
            ns.Calibration.RxOffsetRssi = (int)Bias[id];
            ns.Calibration.Absorption = Absorption;
            return ns;
        }

        var anchored = Synth();
        var fromTrue = Make().Optimize(anchored, NodeIds.ToDictionary(id => id, OnGauge));
        var fromDrifted = Make().Optimize(anchored, NodeIds.ToDictionary(id => id, DriftedSettings));
        foreach (var id in NodeIds)
        {
            Assert.That(fromDrifted.Nodes[id].RxOffsetRssi, Is.EqualTo(fromTrue.Nodes[id].RxOffsetRssi).Within(0.1), $"{id} rxOffset");
            Assert.That(fromDrifted.Nodes[id].TxRefRssi, Is.EqualTo(fromTrue.Nodes[id].TxRefRssi).Within(0.1), $"{id} txRef");
        }

        var nodesOnly = Synth(anchors: false);
        var freeFromTrue = Make().Optimize(nodesOnly, NodeIds.ToDictionary(id => id, OnGauge));
        var freeFromDrifted = Make().Optimize(nodesOnly, NodeIds.ToDictionary(id => id, DriftedSettings));
        Assert.That(NodeIds.Average(id => freeFromTrue.Nodes[id].RxOffsetRssi!.Value - freeFromDrifted.Nodes[id].RxOffsetRssi!.Value),
            Is.EqualTo(-Drift).Within(0.5), "sanity: without anchors the prior still places the gauge where the incumbent is");
    }

    /// <summary>The optimizers a live cycle runs.</summary>
    private IReadOnlyList<IOptimizer> Live()
    {
        var mqtt = new Mock<IMqttCoordinator>();
        var nss = new NodeSettingsStore(mqtt.Object, NullLogger<NodeSettingsStore>.Instance);
        return new OptimizationRunner(_state, nss, NullLogger<OptimizationRunner>.Instance, _configLoader, Mock.Of<ILeaseService>(), NullLoggerFactory.Instance).CurrentOptimizers;
    }

    private OptimizationResults Fallback(OptimizationSnapshot os, Dictionary<string, NodeSettings> settings) => Live().Single(o => o.IsFallback).Optimize(os, settings);

    /// <summary>The true calibration with one receiver's rxOffset <paramref name="off"/> dB wrong.</summary>
    private static Func<string, NodeSettings> OneReceiverOff(string receiver, double off) => id =>
    {
        var ns = new NodeSettings(id);
        if (!Bias.TryGetValue(id, out var bias)) return ns;
        ns.Calibration.TxRefRssi = (int)NodeTxRef;
        ns.Calibration.RxOffsetRssi = (int)(bias + (id == receiver ? off : 0));
        ns.Calibration.Absorption = Absorption;
        return ns;
    };

    private static void AssertRepairsOnly(string receiver, OptimizationResults results)
    {
        Assert.That(results.Nodes.Keys, Is.EquivalentTo(new[] { receiver }), "every other receiver, and every txRef, stays as it was");
        Assert.That(results.Nodes[receiver].RxOffsetRssi, Is.EqualTo(Bias[receiver]).Within(1.5), $"{receiver} rxOffset");
        Assert.That(results.Nodes[receiver].TxRefRssi, Is.Null);
    }

    private OptimizationCycleResult CycleWithAnchorRefError(double refError, Func<string, NodeSettings> settings, string? anchor = null)
    {
        OptimizationSnapshot Wrong()
        {
            var os = Synth();
            foreach (var m in os.Measures.Where(m => m.Tx.IsAnchor && (anchor == null || m.Tx.Id == anchor))) m.RefRssi += refError;
            return os;
        }
        var training = Wrong();
        return OptimizationCycle.Evaluate(training, new List<OptimizationSnapshot> { training, Wrong(), Wrong() },
            new ConfigOptimization { Enabled = true, MinSamples = 5 }, Live(), settings, dryRun: true, DateTime.UtcNow);
    }

    /// <summary>
    /// Wrong anchors must not block the repair of one bad receiver. The anchored fit moves the whole home to suit
    /// them, the device-frame gate refuses that, and the repair used to be thrown out with it, every cycle.
    /// </summary>
    [TestCase("n01", 6)]
    [TestCase("n03", 6)]
    [TestCase("n06", 6)]
    public void Cycle_WrongAnchors_StillRepairsOneBadReceiver(string receiver, double off)
    {
        var cycle = CycleWithAnchorRefError(-6, OneReceiverOff(receiver, off));

        Assert.That(cycle.Report.Proposals[0].Decision, Is.Not.EqualTo(OptimizerGateDecision.Selected), "sanity: the anchored fit is refused");
        Assert.That(cycle.SelectedResults, Is.Not.Null, "the receiver should be repaired anyway");
        AssertRepairsOnly(receiver, cycle.SelectedResults!);
    }

    /// <summary>With only anchors transmitting, nothing but the anchors can place the level.</summary>
    [Test]
    public void Fallback_OnlyAnchorsTransmit_ProposesNothing()
    {
        Assert.That(Fallback(Synth(nodeToNode: false), NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 6))).Nodes, Is.Empty);
    }

    /// <summary>One wrong anchor among correct ones is enough to have the anchored fit refused.</summary>
    [Test]
    public void Cycle_OneWrongAnchor_StillRepairsOneBadReceiver()
    {
        var cycle = CycleWithAnchorRefError(-12, OneReceiverOff("n01", 6), anchor: "a1");

        Assert.That(cycle.Report.Proposals[0].Decision, Is.EqualTo(OptimizerGateDecision.DeviceFrame), "sanity: the anchored fit is refused");
        AssertRepairsOnly("n01", cycle.SelectedResults!);
    }

    /// <summary>An error common to every node's txRef must stay out of receivers that are right, also where it would carry them past their limits.</summary>
    [TestCase(-6)]
    [TestCase(4)]
    [TestCase(20)]
    public void Fallback_EveryNodeTxRefWrong_ProposesNothing(int error)
    {
        var settings = NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 0));
        foreach (var ns in settings.Values) ns.Calibration.TxRefRssi = (int)NodeTxRef + error;

        Assert.That(Fallback(Synth(), settings).Nodes, Is.Empty);
    }

    /// <summary>The middle receiver is taken as right, not the average: two bad receivers of eight must not drag the rest.</summary>
    [Test]
    public void Fallback_TwoBadReceivers_LeavesTheRest()
    {
        var settings = NodeIds.ToDictionary(id => id, id => OneReceiverOff(id is "n07" or "n08" ? id : "", -15)(id));

        var results = Fallback(Synth(), settings);

        Assert.That(results.Nodes.Keys, Is.EquivalentTo(new[] { "n07", "n08" }));
        foreach (var id in results.Nodes.Keys) Assert.That(results.Nodes[id].RxOffsetRssi, Is.EqualTo(Bias[id]).Within(1.5), $"{id} rxOffset");
    }

    /// <summary>A receiver with no absorption set runs at the default, not at the middle of the limits, so only a true disagreement counts.</summary>
    [Test]
    public void Fallback_AbsorptionUnset_MeasuresFromTheDefault()
    {
        var os = Synth();
        foreach (var m in os.Measures) m.Rssi += 10 * (Absorption - OptimizationResults.DefaultAbsorption) * Math.Log10(m.Rx.Location.DistanceTo(m.Tx.Location));
        var settings = NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 6));
        foreach (var id in NodeIds.Where(id => id != "n02" && id != "n03")) settings[id].Calibration.Absorption = null;
        foreach (var id in new[] { "n02", "n03" }) settings[id].Calibration.Absorption = OptimizationResults.DefaultAbsorption;

        Assert.That(Fallback(os, settings).Nodes.Keys, Is.EquivalentTo(new[] { "n01" }));
    }

    /// <summary>A receiver that hears only its own anchor says nothing about which of the two is wrong, so it stays.</summary>
    [Test]
    public void Fallback_ReceiverHearingOnlyItsOwnAnchor_StaysPut()
    {
        var os = Synth();
        os.Measures.RemoveAll(m => m.Tx.Id == "n08" || (m.Rx.Id == "n08") != (m.Tx.Id == "a2"));
        foreach (var m in os.Measures.Where(m => m.Tx.Id == "a2")) m.RefRssi += 8;
        var settings = NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 6));
        settings["n08"].Calibration.Absorption = 2.2;

        AssertRepairsOnly("n01", Fallback(os, settings));
    }

    /// <summary>An offset the readings do not carry cannot be fitted, and must not stop the others being repaired.</summary>
    [Test]
    public void Fallback_ReceiverNotReportingItsOffset_StaysPut()
    {
        var os = Synth();
        foreach (var m in os.Measures.Where(m => m.Rx.Id == "n05")) m.RssiRxOffset = null;
        var settings = NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 6));
        foreach (var ns in settings.Values) ns.Calibration.TxRefRssi = (int)NodeTxRef + 4;

        AssertRepairsOnly("n01", Fallback(os, settings));
    }

    [Test]
    public void Fallback_NoAnchors_ProposesNothing()
        => Assert.That(Fallback(Synth(anchors: false), NodeIds.ToDictionary(id => id, OneReceiverOff("n01", 6))).Nodes, Is.Empty);

    /// <summary>Only the device-frame gate hands over to the fallback, so noise does not get a second try.</summary>
    [Test]
    public void Cycle_AnchoredFitNotBetter_DoesNotTryTheFallback()
    {
        var cycle = CycleWithAnchorRefError(0, OneReceiverOff("n01", 0));

        Assert.That(cycle.Report.Proposals, Has.Count.EqualTo(1));
        Assert.That(cycle.Report.Proposals[0].Decision, Is.EqualTo(OptimizerGateDecision.NotBetter));
    }

    /// <summary>With nothing wrong but the anchors, neither proposal may move a setting.</summary>
    [Test]
    public void Cycle_WrongAnchors_NothingElseWrong_AppliesNothing()
    {
        var cycle = CycleWithAnchorRefError(-6, OneReceiverOff("n01", 0));

        Assert.That(cycle.Selected, Is.Null);
    }

    /// <summary>Anchors that are right still place the level: the fallback is not tried once the anchored fit passes.</summary>
    [Test]
    public void Cycle_AnchoredFitAccepted_SkipsTheFallback()
    {
        var cycle = CycleWithAnchorRefError(0, OneReceiverOff("n01", 6));

        Assert.That(cycle.Report.Proposals.Select(p => p.Decision), Is.EqualTo(new[] { OptimizerGateDecision.Selected }));
    }

    /// <summary>Without anchors the two fits would be the same, so the fallback proposes nothing and is not reported.</summary>
    [Test]
    public void Cycle_NoAnchors_HasNoFallbackProposal()
    {
        var training = Synth(anchors: false);
        var cycle = OptimizationCycle.Evaluate(training, new List<OptimizationSnapshot> { training, Synth(anchors: false) },
            new ConfigOptimization { Enabled = true, MinSamples = 5 }, Live(), OneReceiverOff("n01", 0), dryRun: true, DateTime.UtcNow);

        Assert.That(cycle.Report.Proposals, Has.Count.EqualTo(1));
        Assert.That(cycle.Selected, Is.Null);
    }
}
