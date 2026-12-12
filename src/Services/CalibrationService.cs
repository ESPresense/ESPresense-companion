using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Utils;

namespace ESPresense.Services;

/// <summary>
/// Builds the calibration matrix. The one implementation behind GET /api/state/calibration and the MCP
/// <c>get_calibration</c> tool and <c>state://calibration</c> resource.
/// </summary>
public class CalibrationService(State state, NodeSettingsStore nsd)
{
    private const int MinPairsForBestMetrics = 5;

    /// <summary>
    /// Builds the full matrix: every current node-to-node pair, then every anchored device as a transmitter
    /// to the located nodes that currently hear it. R and RMSE score included pairs with positive distances;
    /// excluded links remain in the matrix for diagnosis. Best values are recorded once there are enough pairs.
    /// </summary>
    public Calibration Calculate()
    {
        var c = new Calibration();
        c.OptimizerState = state.OptimizerState;
        var excluded = state.CalibrationExcluded();
        foreach (var node in state.Nodes.Values.Where(n => excluded.Contains(n.Id))) c.Excluded.Add(node.Name ?? node.Id);
        foreach (var device in state.Devices.Values.Where(d => excluded.Contains(d.Id))) c.Excluded.Add(device.Name ?? device.Id);

        var mapDistances = new List<double>();
        var actualDistances = new List<double>();

        // One settings lookup per node per call, not one per pair.
        var settings = new Dictionary<string, NodeSettings>();
        NodeSettings Settings(string id) => settings.TryGetValue(id, out var ns) ? ns : settings[id] = nsd.Get(id);

        foreach (var node in state.Nodes.Values)
        {
            var ns = Settings(node.Id).Calibration;
            var profile = state.Config?.Nodes.FirstOrDefault(n => n.GetId() == node.Id)?.Antenna;
            c.Nodes[node.Id] = new(node.Name, profile, ns.Azimuth, ns.Elevation, ns.Absorption, ns.RxOffsetRssi, ns.TxRefRssi);
        }

        // Process traditional Node-to-Node relationships. Only stationary tx/rx, as for the anchored-device
        // loop below and the optimizer's measures: a node that moves (stationary: false) has no fixed
        // distance to its peer, so its pair would be noise in R/RMSE.
        foreach (var (txId, tx) in state.Nodes.Where(kv => kv.Value.Stationary && kv.Value.RxNodes.Values.Any(n => n.Current)).OrderBy(a => a.Value.Name))
        {
            var txNs = Settings(txId);
            var txM = c.Matrix.GetOrAdd(tx.Name ?? txId);
            foreach (var (rxId, rx) in tx.RxNodes.Where(a => a.Value.Current && a.Value.Rx?.Stationary == true).OrderBy(a => a.Value.Rx?.Name))
            {
                var rxNs = Settings(rxId);
                Put(txM, rx.Rx?.Name ?? rxId, new CalibrationCell(
                    txNs.Calibration.TxRefRssi, rxNs.Calibration.RxOffsetRssi, rxNs.Calibration.Absorption,
                    rx.MapDistance, rx.Distance, rx.Rssi, rx.DistVar));

                if (!excluded.Contains(txId) && !excluded.Contains(rxId) && rx.MapDistance > 0 && rx.Distance > 0)
                {
                    mapDistances.Add(rx.MapDistance);
                    actualDistances.Add(rx.Distance);
                }
            }
        }

        // Process Anchored Devices as Transmitters
        foreach (var device in state.Devices.Values.Where(d => d.IsAnchored && d.Anchor != null && d.Nodes.Values.Any(dn => dn.Current)))
        {
            var anchorName = device.Name ?? device.Id;
            c.Anchored.Add(anchorName);
            var txM = c.Matrix.GetOrAdd(anchorName);

            // Only stationary receivers, as for node-to-node links and the optimizer's measures: a node that
            // moves (stationary: false) has no fixed distance to the anchor, so its pair would be noise in R/RMSE.
            foreach (var (rxId, deviceNode) in device.Nodes.Where(dn => dn.Value.Current && dn.Value.Node is { HasLocation: true, Stationary: true }))
            {
                var rxNode = deviceNode.Node!;
                var rxNs = Settings(rxNode.Id);
                var mapDistance = device.Anchor!.Location.DistanceTo(rxNode.Location);

                // Anchored devices don't have tx calibration settings, but receivers still have their settings
                Put(txM, rxNode.Name ?? rxNode.Id, new CalibrationCell(
                    null, rxNs.Calibration.RxOffsetRssi, rxNs.Calibration.Absorption,
                    mapDistance, deviceNode.Distance, deviceNode.Rssi, deviceNode.DistVar));

                if (!excluded.Contains(device.Id) && !excluded.Contains(rxId) && mapDistance > 0 && deviceNode.Distance > 0)
                {
                    mapDistances.Add(mapDistance);
                    actualDistances.Add(deviceNode.Distance);
                }
            }
        }

        c.R = MathUtils.CalculatePearsonCorrelation(mapDistances, actualDistances);
        c.RMSE = MathUtils.CalculateRMSE(mapDistances, actualDistances);
        // A handful of pairs can fit almost perfectly by chance, and a best-seen value sticks until reset.
        (c.BestRMSE, c.BestR) = mapDistances.Count >= MinPairsForBestMetrics
            ? state.RecordCalibrationMetrics(c.RMSE, c.R)
            : state.RecordCalibrationMetrics(null, null);
        return c;
    }

    /// <summary>Stores a cell; two receivers with the same name share one cell, as they always have.</summary>
    private static void Put(Dictionary<string, CalibrationCell> row, string rxName, CalibrationCell cell)
        => row[rxName] = cell.MergeOver(row.GetValueOrDefault(rxName));
}
