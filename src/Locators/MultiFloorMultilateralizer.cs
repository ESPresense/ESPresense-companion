using ESPresense.Utils;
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

    /// <param name="logger">Null discards; <see cref="ESPresense.Models.ScenarioFactory"/> passes one from the host.</param>
    public MultiFloorMultilateralizer(Device device, State state, ILogger<MultiFloorMultilateralizer>? logger = null)
    {
        _device = device;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFloorMultilateralizer>.Instance;
        _state = state;

        // Load weighting from MultiFloor config, defaulting to Gaussian if not specified
        _weighting = WeightingFactory.Create(state.Config?.Locators?.MultiFloor?.Weighting);
    }

    private RangeTracker? _track;

    public bool Locate(Scenario scenario)
    {
        var readings = scenario.TakeReadings(_device);
        var now = DateTime.UtcNow;
        var nodes = readings.Where(r => r.LastHit <= now && r.Node.HasLocation &&
            r.Distance is >= 0 and < double.PositiveInfinity && double.IsFinite(r.Node.Location.DistanceTo(default)))
            .OrderBy(r => r.Distance).ThenBy(r => r.Node.Id, StringComparer.Ordinal).ToArray();
        var weights = nodes.Select((_, i) => _weighting.Get(i, nodes.Length)).ToArray();
        var last = nodes.Max(r => r.LastHit);
        if (last == null || (_track != null && last - _track.LastHit >= _device.Timeout))
        {
            _track = null;
            if (last == null) scenario.ClearPosition();
        }

        double scale = 1;
        if (_track == null && nodes.Length >= MinimumReadings)
        {
            try
            {
                var seed = Initialize(scenario, nodes, weights, out scale);
                _track = new RangeTracker(seed, _state.Floors.Values, nodes, _state.Config?.Filtering ?? new ConfigFiltering());
            }
            catch (Exception ex) when (ex is not ReadingsSupersededException)
            {
                _logger.LogError(ex, "Error initializing range track for {Device}", _device);
            }
        }
        else if (_track != null)
        {
            scenario.ThrowIfSuperseded();
            _track.Update(nodes, now, weights);
        }

        scenario.Minimum = nodes.Min(r => (double?)r.Distance);
        scenario.LastHit = last;
        scenario.Fixes = nodes.Length;
        scenario.Scale = scale;
        scenario.Confidence = _track?.Confidence ?? 0;
        if (_track == null)
        {
            scenario.Trace = LocatorTrace.NoFix(null, nodes);
            return false;
        }

        var point = _track.Position;
        bool moved = !scenario.HasPosition || scenario.Location.DistanceTo(point) >= 0.1;
        scenario.SetFilteredPosition(point);
        scenario.Floor = _track.Floor;
        scenario.Room = SpatialUtils.FindRoomContaining(point, scenario.Floor);
        scenario.Error = nodes.Average(r => Math.Pow(point.DistanceTo(r.Node.Location) * scale - r.Distance, 2));
        scenario.Trace = LocatorTrace.Finished(scenario.Floor, nodes, weights, point, scale) with
        {
            HorizontalCovariance = _track.HorizontalCovariance
        };
        return moved;
    }

    private static Point3D Initialize(Scenario scenario, DeviceToNode[] nodes, double[] weights, out double scale)
    {
        var guess = Point3D.MidPoint(nodes[0].Node.Location, nodes[1].Node.Location);
        var initial = Vector<double>.Build.DenseOfArray(new[] { guess.X, guess.Y, guess.Z, 1.0 });
        var objective = ObjectiveFunction.Value(x =>
        {
            scenario.ThrowIfSuperseded();
            var point = new Point3D(x[0], x[1], x[2]);
            return Math.Pow(5 * (1 - x[3]), 2) + nodes.Select((r, i) =>
                weights[i] * Math.Pow(point.DistanceTo(r.Node.Location) * x[3] - r.Distance, 2)).Sum();
        });
        var result = new NelderMeadSimplex(1e-7, 10000).FindMinimum(objective, initial).MinimizingPoint;
        if (result.Any(v => !double.IsFinite(v))) throw new ArithmeticException("Nonfinite initial position");
        scale = result[3];
        return new Point3D(result[0], result[1], result[2]);
    }
}
