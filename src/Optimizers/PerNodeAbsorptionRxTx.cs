using ESPresense.Models;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Optimization;
using MathNet.Numerics.Statistics;
using ESPresense.Extensions;

namespace ESPresense.Optimizers;

/// <summary>
/// Joint fit of rxOffset + absorption per receiver and txRef per transmitter, by least squares on the
/// RSSI residual <c>measured(rxOffset) - (txRef - 10*absorption*log10(d))</c>.
///
/// Two things keep it honest on real radio:
///
/// Fitting in dB, not metres. The log-distance model's noise is roughly constant in dB, so a dB
/// residual weights every measurement alike; a metre residual is dominated by the far nodes, and an
/// asymmetric one (the previous quartic penalty on under-estimates) bends the whole fit toward
/// over-estimating. Huber loss caps the pull of multipath outliers.
///
/// Holding txRef near a reference. With only node-to-node data, "every transmitter is k dB hot" and "every
/// receiver is k dB hot" produce identical RSSI, so the data alone cannot place the calibration;
/// but devices are ranged with their own rssi@1m, which the optimizer never touches, so the choice
/// matters to them: rxOffset must be right in absolute terms. The reference is what the
/// transmitter already advertises (its configured txRef, else the rssi@1m on the measurement), and
/// txRef only moves off it when the evidence outweighs the prior.
///
/// Anchored devices are not given a txRef at all: they are ranged with their own rssi@1m, so the fit
/// holds them there (<see cref="Measure.HeldTxRef"/>). That removes the gauge freedom outright, so
/// with anchors in the data the txRef prior gives up the common shift and only keeps the nodes'
/// txRefs from straying apart: rxOffset is placed by the anchors, not by where the incumbent sat.
///
/// With <c>keepLevel</c> it is the fallback of specs/optimizer.md: each anchor's level is fitted too, with no
/// reference, so anchors only say how receivers compare, and only receivers that disagree with the rest are proposed.
/// </summary>
public class PerNodeAbsorptionRxTx : IOptimizer
{
    private readonly State _state;
    private readonly ILogger<PerNodeAbsorptionRxTx> _logger;
    private readonly bool _keepLevel;

    /// <summary>
    /// Variance (dB²) of a link's own error, added to its reported RSSI variance in the fit's weights. About 4 dB
    /// per link remains on anchored devices whatever the node settings, so a reading's steadiness alone says little
    /// about how far it is from the model.
    /// </summary>
    internal const double LinkErrorVariance = 16;

    /// <summary>Residuals beyond this many dB count linearly rather than quadratically.</summary>
    private const double HuberDb = 6;

    /// <summary>Prior weight on absorption: a 0.5 deviation from the mid-limit costs as much as a 1 dB residual.</summary>
    private const double AbsorptionPrior = 4;

    /// <summary>Prior weight on txRef: a 2 dB departure from the advertised reference costs as much as a ~1.4 dB residual.</summary>
    private const double TxRefPrior = 0.5;

    /// <summary>How far (dB) a receiver must disagree with the rest before the level-kept fit changes it. Link error is about 4 dB.</summary>
    private const double MinDisagreementDb = 3;

    public PerNodeAbsorptionRxTx(State state, ILogger<PerNodeAbsorptionRxTx> logger, bool keepLevel = false)
    {
        _state = state;
        _logger = logger;
        _keepLevel = keepLevel;
    }

    public string Name => _keepLevel ? "Per Node Absorption Rx Tx Adj (level kept)" : "Per Node Absorption Rx Tx Adj";

    public bool IsFallback => _keepLevel;

    /// <summary>The level a transmitter is held at, or null when the fit has to find it.</summary>
    private double? HeldTxRef(Measure m) => _keepLevel ? null : m.HeldTxRef;

    public OptimizationResults Optimize(OptimizationSnapshot os, Dictionary<string, NodeSettings> existingSettings)
    {
        var or = new OptimizationResults();
        var optimization = _state.Config?.Optimization;
        if (optimization == null) return or;

        var measures = os.Measures
            .Where(m => m.Rx?.Location != null && m.Tx?.Location != null)
            .Where(m => !m.IsUnusableAnchor) // nothing to hold its txRef at, and it must not be fitted like a node
            .Select(m => (m, logD: Math.Log10(m.Rx.Location.DistanceTo(m.Tx.Location))))
            .Where(t => double.IsFinite(t.logD))
            .ToList();

        var anchorIds = measures.Where(t => t.m.HeldTxRef != null).Select(t => t.m.Tx.Id).ToHashSet();
        // Without anchors this would repeat the first fit; without node transmitters nothing would hold the level.
        if (_keepLevel && (anchorIds.Count == 0 || measures.All(t => anchorIds.Contains(t.m.Tx.Id)))) return or;

        if (measures.Count < 3)
        {
            _logger.LogWarning("Not enough valid measurements for optimization. Found {Count} measurements, need at least 3. Add more BLE beacons or ESPresense nodes.", measures.Count);
            return or;
        }

        var rxIds = measures.Select(t => t.m.Rx.Id).Distinct().ToList();
        // Only nodes have a txRef to fit; an anchored device's is held at its rssi@1m, unless the level is kept.
        var txIds = measures.Where(t => HeldTxRef(t.m) == null).Select(t => t.m.Tx.Id).Distinct().ToList();

        // Layout: [rxOffset, absorption] per receiver, then txRef per transmitter.
        var rxIndex = rxIds.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => 2 * t.i);
        var txIndex = txIds.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => 2 * rxIds.Count + t.i);
        int totalParams = 2 * rxIds.Count + txIds.Count;

        var midAbsorption = (optimization.AbsorptionMin + optimization.AbsorptionMax) / 2.0;

        // The reference each transmitter is held near: what it is already calibrated or advertised at.
        var txPriorRef = txIds.ToDictionary(id => id, id =>
        {
            existingSettings.TryGetValue(id, out var ns);
            var configured = ns?.Calibration?.TxRefRssi;
            if (configured.HasValue) return (double)configured.Value;
            var refs = measures.Where(t => t.m.Tx.Id == id).Select(t => t.m.RefRssi).Where(double.IsFinite).ToList();
            return refs.Count > 0 ? refs.Average() : -59;
        });

        // With anchors in the data the gauge is placed by them, so the prior must not also place it:
        // it then holds only how far each node's txRef strays relative to the others (its departure from
        // its reference, less the mean departure), and a common shift is left to the anchors. Without
        // anchors the full prior is all that places the gauge.
        bool anchored = measures.Any(t => HeldTxRef(t.m) != null);
        // An anchor whose level is being fitted has no reference to be held near.
        var priorTxIds = _keepLevel ? txIds.Where(id => !anchorIds.Contains(id)).ToList() : txIds;
        double TxPriorCentre(Vector<double> x) => anchored && txIds.Count > 0 ? txIds.Average(id => x[txIndex[id]] - txPriorRef[id]) : 0;

        // Inverse-variance weights, normalised to mean 1 so the priors keep their meaning. A link's error is its
        // reported RSSI variance (noise over time) plus the error of the link itself that no node setting can remove
        // (multipath, walls, antenna aspect), which the reported variance cannot see. Without that term a link that
        // reads steadily but wrong outweighs a typical one up to a hundredfold.
        var weights = measures.Select(t => 1.0 / ((t.m.RssiVar is > 0 and var v && double.IsFinite(v) ? v : LinkErrorVariance) + LinkErrorVariance)).ToArray();
        var weightSum = weights.Sum();
        for (int i = 0; i < weights.Length; i++) weights[i] = weights[i] / weightSum * weights.Length;

        double Residual(Vector<double> x, int i)
        {
            var (m, logD) = measures[i];
            double rxOffset = x[rxIndex[m.Rx.Id]];
            double absorption = x[rxIndex[m.Rx.Id] + 1];
            double txRef = HeldTxRef(m) ?? x[txIndex[m.Tx.Id]];
            return m.GetAdjustedRssi(rxOffset) - (txRef - 10 * absorption * logD);
        }

        static double Huber(double e) => Math.Abs(e) <= HuberDb ? 0.5 * e * e : HuberDb * (Math.Abs(e) - 0.5 * HuberDb);
        static double HuberPrime(double e) => Math.Abs(e) <= HuberDb ? e : HuberDb * Math.Sign(e);

        double Objective(Vector<double> x)
        {
            double loss = 0;
            for (int i = 0; i < measures.Count; i++)
                loss += weights[i] * Huber(Residual(x, i));
            loss /= measures.Count;

            foreach (var id in rxIds)
                loss += AbsorptionPrior / rxIds.Count * Math.Pow(x[rxIndex[id] + 1] - midAbsorption, 2);
            var centre = TxPriorCentre(x);
            foreach (var id in priorTxIds)
                loss += TxRefPrior / priorTxIds.Count * Math.Pow(x[txIndex[id]] - txPriorRef[id] - centre, 2);
            return loss;
        }

        Vector<double> Gradient(Vector<double> x)
        {
            var grad = Vector<double>.Build.Dense(totalParams);
            for (int i = 0; i < measures.Count; i++)
            {
                var (m, logD) = measures[i];
                double g = weights[i] * HuberPrime(Residual(x, i)) / measures.Count;
                int r = rxIndex[m.Rx.Id];
                // d(residual)/d(rxOffset) is +1 when the measurement carries the rxOffset it was taken with
                // (GetAdjustedRssi re-bases it), and 0 when it does not and rxOffset cannot be fitted.
                if (m.RssiRxOffset != null) grad[r] += g;
                grad[r + 1] += g * 10 * logD;
                if (HeldTxRef(m) == null) grad[txIndex[m.Tx.Id]] -= g;
            }
            foreach (var id in rxIds)
                grad[rxIndex[id] + 1] += 2 * AbsorptionPrior / rxIds.Count * (x[rxIndex[id] + 1] - midAbsorption);
            // The centre's own derivative drops out: the departures from it sum to zero.
            var centre = TxPriorCentre(x);
            foreach (var id in priorTxIds)
                grad[txIndex[id]] += 2 * TxRefPrior / priorTxIds.Count * (x[txIndex[id]] - txPriorRef[id] - centre);
            return grad;
        }

        var lower = Vector<double>.Build.Dense(totalParams);
        var upper = Vector<double>.Build.Dense(totalParams);
        var initial = Vector<double>.Build.Dense(totalParams);
        foreach (var id in rxIds)
        {
            int r = rxIndex[id];
            existingSettings.TryGetValue(id, out var ns);
            // With the level kept, the limits apply once the level is back; before that they would clip good receivers.
            (lower[r], upper[r]) = _keepLevel ? (-100, 100) : (optimization.RxOffsetRssiMin, optimization.RxOffsetRssiMax);
            lower[r + 1] = optimization.AbsorptionMin; upper[r + 1] = optimization.AbsorptionMax;
            initial[r] = Math.Clamp(ns?.Calibration?.RxOffsetRssi ?? 0, lower[r], upper[r]);
            initial[r + 1] = Math.Clamp(ns?.Calibration?.Absorption ?? midAbsorption, lower[r + 1], upper[r + 1]);
        }
        foreach (var id in txIds)
        {
            int t = txIndex[id];
            // The tx_ref limits describe nodes; an anchor can be far quieter.
            (lower[t], upper[t]) = anchorIds.Contains(id) ? (-127, 20) : (optimization.TxRefRssiMin, optimization.TxRefRssiMax);
            initial[t] = Math.Clamp(txPriorRef[id], lower[t], upper[t]);
        }

        // How far each receiver's level moves once its group's middle receiver is put back where it was. Receivers are in
        // one group when they share a transmitter, directly or through others. A lone receiver has nothing to be compared
        // with, and one whose readings lack their rxOffset cannot be re-based, so neither is returned.
        Dictionary<string, (double RxOffset, double Moved)> Disagreements(Vector<double> x)
        {
            var found = new Dictionary<string, (double, double)>();
            var links = measures.ToLookup(t => t.m.Rx.Id);
            var unseen = rxIds.ToHashSet();
            while (unseen.Count > 0)
            {
                var rxs = new HashSet<string>();
                var txs = new HashSet<string>();
                var queue = new Queue<string>([unseen.First()]);
                while (queue.TryDequeue(out var rx))
                {
                    if (!unseen.Remove(rx)) continue;
                    rxs.Add(rx);
                    foreach (var tx in links[rx].Select(t => t.m.Tx.Id).Where(txs.Add).ToList())
                        foreach (var t in measures.Where(t => t.m.Tx.Id == tx)) queue.Enqueue(t.m.Rx.Id);
                }

                rxs.RemoveWhere(id => links[id].Any(t => t.m.RssiRxOffset == null));
                if (rxs.Count < 2) continue;
                var moved = rxs.ToDictionary(id => id, id =>
                {
                    existingSettings.TryGetValue(id, out var ns);
                    return x[rxIndex[id]] - (ns?.Calibration?.RxOffsetRssi ?? OptimizationResults.DefaultRxOffsetRssi)
                        + 10 * (x[rxIndex[id] + 1] - (ns?.Calibration?.Absorption ?? OptimizationResults.DefaultAbsorption)) * links[id].Average(t => t.logD);
                });
                var shift = moved.Values.Median();
                foreach (var id in rxs) found[id] = (x[rxIndex[id]] - shift, moved[id] - shift);
            }
            return found;
        }

        try
        {
            var solver = new BfgsBMinimizer(1e-8, 1e-8, 1e-8, 10000);
            var result = solver.FindMinimum(ObjectiveFunction.Gradient(Objective, Gradient), lower, upper, initial);
            var x = result.MinimizingPoint.Clone();
            for (int i = 0; i < totalParams; i++) x[i] = Math.Clamp(x[i], lower[i], upper[i]);

            // Each node's own dB residuals at the fitted values, rather than the global objective, which
            // is the same for every node and includes the priors.
            var rms = new NodeResidualRms();
            for (int i = 0; i < measures.Count; i++)
                rms.Add(measures[i].m, Residual(x, i), weights[i]);

            if (_keepLevel)
            {
                foreach (var (id, (rxOffset, moved)) in Disagreements(x).Where(d => Math.Abs(d.Value.Moved) >= MinDisagreementDb))
                {
                    var n = or.Nodes.GetOrAdd(id);
                    n.RxOffsetRssi = Math.Clamp(rxOffset, optimization.RxOffsetRssiMin, optimization.RxOffsetRssiMax);
                    n.Absorption = x[rxIndex[id] + 1];
                    n.Error = rms.Get(id);
                }
                return or;
            }

            foreach (var id in rxIds)
            {
                var n = or.Nodes.GetOrAdd(id);
                n.RxOffsetRssi = x[rxIndex[id]];
                n.Absorption = x[rxIndex[id] + 1];
                n.Error = rms.Get(id);
            }
            foreach (var id in priorTxIds) // never an anchor: its level is not ours to set
            {
                var n = or.Nodes.GetOrAdd(id);
                n.TxRefRssi = x[txIndex[id]];
                n.Error = rms.Get(id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Error optimizing all nodes: {Message}", ex.Message);
        }

        return or;
    }
}
