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
    internal const int MinimumReadings = 4;

    private readonly Device _device;
    private readonly State _state;
    private readonly IWeighting _weighting;

    /// <summary>Replaces the configured weighting; tests use it to act between taking the readings and solving.</summary>
    internal IWeighting Weighting { init => _weighting = value; }
    private readonly ILogger _logger;
    private readonly FloorSelector _floors = new();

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
        var selected = _floors.Selected;
        var solver = new NelderMeadSimplex(1e-7, 10000);

        double Error(IList<double> x, DeviceToNode dn) => (new Point3D(x[0], x[1], x[2]).DistanceTo(dn.Node!.Location)*x[3]) - dn.Distance;
        var nodes = scenario.TakeReadings(_device).OrderBy(a => a.Distance).ToArray();
        var weights = nodes.Select((dn, i) => _weighting.Get(i, nodes.Length)).ToArray();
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

        // Preserve presence and last-known placement without producing a new position.
        if (pos.Count < MinimumReadings)
        {
            scenario.Minimum = nodes.Min(a => (double?)a.Distance);
            scenario.LastHit = nodes.Max(a => a.LastHit);
            scenario.Fixes = pos.Count;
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
                var since = DateTime.UtcNow - FloorSelector.NodeSilence;
                selected = _floors.Update(nodes, _state.Floors.Values, _state.Nodes.Values.Where(n => n.HasLocation && n.LastReading >= since));
                var altitude = Altitudes(selected);
                var z = altitude is var (low, high) ? Math.Clamp(result.MinimizingPoint[2], low, high) : result.MinimizingPoint[2];
                scenario.UpdateLocation(new Point3D(result.MinimizingPoint[0], result.MinimizingPoint[1], z), altitude);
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
        scenario.Trace = pos.Count < MinimumReadings
            ? LocatorTrace.NoFix(null, nodes)
            : LocatorTrace.Finished(null, nodes, solvedWeights, scenario.Fit, scenario.Scale ?? 1);

        if (confidence <= 0) return false;

        // Floors sharing this altitude, such as a split level, cannot be told apart by range; let the room decide.
        var location = scenario.Location;
        var floors = _state.Floors.Values.Where(f => f == selected || f.Contained(location.Z)).OrderByDescending(f => f == selected);
        var room = floors.Select(f => SpatialUtils.FindRoomContaining(location, f)).FirstOrDefault(r => r != null);
        var floor = room?.Floor ?? selected;

        if (floor == scenario.Floor && scenario.Location.DistanceTo(scenario.LastLocation) < 0.1) return false;

        scenario.Room = room;
        scenario.Floor = floor;
        _logger.LogDebug("New location {Device} {Room}@{Location}", _device, _device.Room?.Name ?? "Unknown", scenario.Location);
        return true;
    }

    /// <summary>Altitudes just inside a floor, so a shared boundary doesn't count as both floors.</summary>
    private static (double Low, double High)? Altitudes(Floor? floor)
    {
        if (floor?.Bounds is not { Length: >= 2 } bounds) return null;
        var inset = Math.Min(0.05, (bounds[1].Z - bounds[0].Z) / 2);
        return (bounds[0].Z + inset, bounds[1].Z - inset);
    }
}
