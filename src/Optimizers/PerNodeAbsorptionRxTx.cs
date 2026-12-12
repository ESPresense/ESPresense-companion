using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Optimization;
using ESPresense.Extensions;

namespace ESPresense.Optimizers;

/// <summary>
/// Joint fit of rxOffset + absorption per receiver and txRef per transmitter, by least squares on the
/// RSSI residual <c>measured(rxOffset) - (txRef + receiverGain - 10*absorption*log10(d))</c>.
/// Directional receivers additionally fit azimuth/elevation, saved at 15-degree precision.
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
/// </summary>
public class PerNodeAbsorptionRxTx : IOptimizer
{
    private readonly State _state;
    private readonly ILogger<PerNodeAbsorptionRxTx> _logger;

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

    public PerNodeAbsorptionRxTx(State state, ILogger<PerNodeAbsorptionRxTx> logger)
    {
        _state = state;
        _logger = logger;
    }

    public string Name => "Per Node Absorption Rx Tx Adj";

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

        if (measures.Count < 3)
        {
            _logger.LogWarning("Not enough valid measurements for optimization. Found {Count} measurements, need at least 3. Add more BLE beacons or ESPresense nodes.", measures.Count);
            return or;
        }

        var rxIds = measures.Select(t => t.m.Rx.Id).Distinct().ToList();
        // Only nodes have a txRef to fit; an anchored device's is held at its rssi@1m.
        var txIds = measures.Where(t => t.m.HeldTxRef == null).Select(t => t.m.Tx.Id).Distinct().ToList();

        // Layout: [rxOffset, absorption] per receiver, then txRef per transmitter.
        var rxIndex = rxIds.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => 2 * t.i);
        var txIndex = txIds.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => 2 * rxIds.Count + t.i);
        int baseParams = 2 * rxIds.Count + txIds.Count;
        var profiles = measures.Select(t => t.m.Rx).GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.First().Antenna);
        var angleIndex = rxIds.Where(id => profiles[id] != null).Select((id, i) => (id, i)).ToDictionary(t => t.id, t => baseParams + 2 * t.i);
        int totalParams = baseParams + 2 * angleIndex.Count;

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
        bool anchored = measures.Any(t => t.m.HeldTxRef != null);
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
            double txRef = m.HeldTxRef ?? x[txIndex[m.Tx.Id]];
            double gain = angleIndex.TryGetValue(m.Rx.Id, out var a)
                ? AntennaGain.Db(profiles[m.Rx.Id], x[a], x[a + 1], m.Rx.Location, m.Tx.Location) : 0;
            return m.GetAdjustedRssi(rxOffset) - (txRef + gain - 10 * absorption * logD);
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
            foreach (var id in txIds)
                loss += TxRefPrior / txIds.Count * Math.Pow(x[txIndex[id]] - txPriorRef[id] - centre, 2);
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
                if (m.HeldTxRef == null) grad[txIndex[m.Tx.Id]] -= g;
            }
            foreach (var id in rxIds)
                grad[rxIndex[id] + 1] += 2 * AbsorptionPrior / rxIds.Count * (x[rxIndex[id] + 1] - midAbsorption);
            // The centre's own derivative drops out: the departures from it sum to zero.
            var centre = TxPriorCentre(x);
            foreach (var id in txIds)
                grad[txIndex[id]] += 2 * TxRefPrior / txIds.Count * (x[txIndex[id]] - txPriorRef[id] - centre);
            for (int a = baseParams; a < totalParams; a++)
            {
                const double h = 1e-3;
                var plus = x.Clone(); var minus = x.Clone();
                plus[a] += h; minus[a] -= h;
                grad[a] = (Objective(plus) - Objective(minus)) / (2 * h);
            }
            return grad;
        }

        var lower = Vector<double>.Build.Dense(totalParams);
        var upper = Vector<double>.Build.Dense(totalParams);
        var initial = Vector<double>.Build.Dense(totalParams);
        foreach (var id in rxIds)
        {
            int r = rxIndex[id];
            existingSettings.TryGetValue(id, out var ns);
            lower[r] = optimization.RxOffsetRssiMin; upper[r] = optimization.RxOffsetRssiMax;
            lower[r + 1] = optimization.AbsorptionMin; upper[r + 1] = optimization.AbsorptionMax;
            initial[r] = Math.Clamp(ns?.Calibration?.RxOffsetRssi ?? 0, lower[r], upper[r]);
            initial[r + 1] = Math.Clamp(ns?.Calibration?.Absorption ?? midAbsorption, lower[r + 1], upper[r + 1]);
        }
        foreach (var id in txIds)
        {
            int t = txIndex[id];
            lower[t] = optimization.TxRefRssiMin; upper[t] = optimization.TxRefRssiMax;
            initial[t] = Math.Clamp(txPriorRef[id], lower[t], upper[t]);
        }

        foreach (var (id, a) in angleIndex)
        {
            existingSettings.TryGetValue(id, out var ns);
            lower[a] = -360; upper[a] = 720;
            lower[a + 1] = -90; upper[a + 1] = 90;
            initial[a] = AntennaGain.Azimuth(ns?.Calibration.Azimuth) ?? 0;
            initial[a + 1] = AntennaGain.Elevation(ns?.Calibration.Elevation) ?? 0;
        }

        try
        {
            var solver = new BfgsBMinimizer(1e-8, 1e-8, 1e-8, 10000);
            var result = solver.FindMinimum(ObjectiveFunction.Gradient(Objective, Gradient), lower, upper, initial);
            var x = result.MinimizingPoint.Clone();
            foreach (var (id, a) in angleIndex)
            {
                var best = x.Clone();
                var bestLoss = Objective(best);
                for (int az = 0; az < 360; az += 45)
                    for (int el = -90; el <= 90; el += 45)
                    {
                        var seed = x.Clone(); seed[a] = az; seed[a + 1] = el;
                        var loss = Objective(seed);
                        if (loss < bestLoss) { best = seed; bestLoss = loss; }
                    }
                x = solver.FindMinimum(ObjectiveFunction.Gradient(Objective, Gradient), lower, upper, best).MinimizingPoint.Clone();
            }
            for (int i = 0; i < totalParams; i++) x[i] = Math.Clamp(x[i], lower[i], upper[i]);

            foreach (var a in angleIndex.Values)
            {
                x[a] = AntennaGain.Azimuth(x[a])!.Value;
                x[a + 1] = AntennaGain.Elevation(x[a + 1])!.Value;
            }

            // Each node's own dB residuals at the fitted values, rather than the global objective, which
            // is the same for every node and includes the priors.
            var rms = new NodeResidualRms();
            for (int i = 0; i < measures.Count; i++)
                rms.Add(measures[i].m, Residual(x, i), weights[i]);

            foreach (var id in rxIds)
            {
                var n = or.Nodes.GetOrAdd(id);
                if (angleIndex.TryGetValue(id, out var a))
                {
                    n.Azimuth = AntennaGain.Azimuth(x[a]);
                    n.Elevation = AntennaGain.Elevation(x[a + 1]);
                }
                n.RxOffsetRssi = x[rxIndex[id]];
                n.Absorption = x[rxIndex[id] + 1];
                n.Error = rms.Get(id);
            }
            foreach (var id in txIds)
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
