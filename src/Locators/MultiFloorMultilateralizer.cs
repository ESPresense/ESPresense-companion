using ESPresense.Utils;
using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Weighting;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Optimization;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

public class MultiFloorMultilateralizer : ILocate
{
    private readonly Device _device;
    private readonly State _state;
    private readonly IWeighting _weighting;

    /// <summary>Replaces the configured weighting; tests use it to act between taking the readings and solving.</summary>
    internal IWeighting Weighting { init => _weighting = value; }
    private readonly ILogger _logger;

    /// <param name="logger">Null discards; <see cref="ESPresense.Models.ScenarioFactory"/> passes one from the host.</param>
    public MultiFloorMultilateralizer(Device device, State state, ILogger<MultiFloorMultilateralizer>? logger = null)
    {
        _device = device;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFloorMultilateralizer>.Instance;
        _state = state;

        // Load weighting from MultiFloor config, defaulting to Gaussian if not specified
        _weighting = WeightingFactory.Create(state.Config?.Locators?.MultiFloor?.Weighting);
    }

    public bool Locate(Scenario scenario)
    {
        var confidence = scenario.Confidence;
        double[]? solvedWeights = null;
        var solver = new NelderMeadSimplex(1e-7, 10000);

        double Error(IList<double> x, DeviceToNode dn) => (new Point3D(x[0], x[1], x[2]).DistanceTo(dn.Node!.Location)*x[3]) - dn.Distance;
        var nodes = scenario.TakeReadings(_device).OrderBy(a => a.Distance).ToArray();
        var weights = nodes.Select((dn, i) => _weighting.Get(i, nodes.Length) * RangePrecision(dn)).ToArray();
        var weightSum = weights.Sum();
        if (weightSum <= 0) weightSum = 1;

        var obj = ObjectiveFunction.Value(x =>
        {
            scenario.ThrowIfSuperseded();
            return Math.Pow(5*(1 - x[3]), 2) + nodes
                .Select((dn, i) => new { err = Error(x, dn), weight = weights[i] })
                .Sum(a => a.weight * Math.Pow(a.err, 2)) / weightSum;
        });
        var pos = nodes.Select(a => a.Node!.Location).ToList();

        // One node gives a distance but no position; NearestNode owns that case and enforces max_distance
        if (pos.Count <= 1)
        {
            scenario.Scale = 1;
            confidence = 0;
        }
        else
        {
            var guess = (confidence ?? 0) < 5 ? Point3D.MidPoint(pos[0], pos[1]) : scenario.Location;

            try
            {
                var init = Vector<double>.Build.Dense(new double[]
                {
                    guess.X,
                    guess.Y,
                    guess.Z,
                    scenario.Scale ?? 1.0
                });
                var result = solver.FindMinimum(obj, init);
                // A close node constrains a sphere, with positions both above and below it. The
                // first simplex can settle on the wrong side even with exact ranges; let the other
                // nodes compare that fit with its vertical reflection before choosing the position.
                var reflected = result.MinimizingPoint.Clone();
                reflected[2] = 2 * pos[0].Z - reflected[2];
                if (nodes.Length >= 4 && result.FunctionInfoAtMinimum.Value > 1e-7 &&
                    Math.Abs(reflected[2] - result.MinimizingPoint[2]) > 0.1)
                {
                    try
                    {
                        // MathNet objectives hold mutable evaluation state; a retry must not change
                        // the first result's recorded point or score while we compare the two.
                        var alternative = solver.FindMinimum(obj.Fork(), reflected);
                        if (alternative.FunctionInfoAtMinimum.Value < result.FunctionInfoAtMinimum.Value)
                            result = alternative;
                    }
                    catch (MaximumIterationsException)
                    {
                        // Keep the completed first fit if the alternative does not converge.
                    }
                }
                scenario.UpdateLocation(new Point3D(result.MinimizingPoint[0], result.MinimizingPoint[1], result.MinimizingPoint[2]));
                scenario.Scale = result.MinimizingPoint[3];
                solvedWeights = weights;
                scenario.Fixes = pos.Count;
                scenario.Minimum = nodes.Min(a => (double?) a.Distance);
                scenario.LastHit = nodes.Max(a => a.LastHit);
                scenario.Error = result.FunctionInfoAtMinimum.Value;

                if (nodes.Length >= 2)
                {
                    var measuredDistances = nodes.Select(dn => dn.Distance).ToList();
                    var calculatedDistances = nodes.Select(dn => scenario.Location.DistanceTo(dn.Node!.Location)).ToList();
                    scenario.PearsonCorrelation = MathUtils.CalculatePearsonCorrelation(measuredDistances, calculatedDistances);
                }
                else
                {
                    scenario.PearsonCorrelation = null; // Not enough data points
                }

                // Calculate number of possible nodes (all nodes since MultiFloor is floor-agnostic)
                // Note: This includes offline nodes since we don't have NodeTelemetryStore access
                int nodesPossibleTotal = _state.Nodes.Values.Count();

                // Use the centralized confidence calculation
                confidence = MathUtils.CalculateConfidence(
                    scenario.Error,
                    scenario.PearsonCorrelation,
                    nodes.Length,
                    nodesPossibleTotal
                );
            }
            catch (Exception ex) when (ex is not ReadingsSupersededException)
            {
                confidence = 1;
                scenario.Scale = 1;
                scenario.UpdateLocation(guess);
                _logger.LogError("Error finding location for {Device}: {Message}", _device, ex.Message);
            }
        }

        scenario.Confidence = confidence;
        scenario.Trace = pos.Count <= 1
            ? LocatorTrace.NoFix(null, nodes)
            : LocatorTrace.Finished(null, nodes, solvedWeights, scenario.Fit, scenario.Scale ?? 1);

        if (confidence <= 0) return false;
        if (Math.Abs(scenario.Location.DistanceTo(scenario.LastLocation)) < 0.1) return false;

        // The solve is unbounded in z, so it can land below the lowest floor or between floors;
        // fall back to the floor nearest in z so the device still gets a floor (and room) for the map and HA.
        var floors = SpatialUtils.FindFloorsAt(scenario.Location.Z, _state.Floors.Values);
        var room = floors.SelectMany(a => a.Rooms.Values).FirstOrDefault(a => a.Polygon?.EnclosesPoint(scenario.Location.ToPoint2D()) ?? false);
        if (scenario.Room != room) scenario.Room = room;
        scenario.Floor = room?.Floor ?? floors.FirstOrDefault();
        _logger.LogDebug("New location {Device} {Room}@{Location}", _device, _device.Room?.Name ?? "Unknown", scenario.Location);
        return true;
    }

    private static double RangePrecision(DeviceToNode reading)
    {
        // RSSI-derived range error grows with range. Rank alone gives a one-metre reading nearly
        // the same influence as a much longer one, letting several distant nodes overwhelm it.
        // Use relative-range precision, with reported variance reducing unstable readings further.
        var variance = reading.DistVar is { } v && double.IsFinite(v) && v > 0 ? v : 0;

        // A one-square-metre floor caps precision for sub-metre, zero-variance or missing-variance
        // readings: a steady signal can still have calibration error, so it must not pin the fit.
        return 1 / Math.Max(1, reading.Distance * reading.Distance + variance);
    }
}
