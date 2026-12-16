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
    private IWeighting _weighting;
    private Config? _config;

    /// <summary>Replaces the configured weighting; tests use it to act between taking the readings and solving.</summary>
    internal IWeighting Weighting { init => _weighting = value; }
    private readonly ILogger _logger;

    /// <param name="logger">Null discards; <see cref="ESPresense.Models.ScenarioFactory"/> passes one from the host.</param>
    public MultiFloorMultilateralizer(Device device, State state, ILogger<MultiFloorMultilateralizer>? logger = null)
    {
        _device = device;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFloorMultilateralizer>.Instance;
        _state = state;

        _config = state.Config;
        _weighting = WeightingFactory.Create(_config?.Locators?.MultiFloor?.Weighting);
    }

    private RangeTracker? _track;

    public bool Locate(Scenario scenario) => Locate(scenario, scenario.TakeReadings(_device), DateTime.UtcNow);

    internal bool Locate(Scenario scenario, DeviceToNode[] readings, DateTime now)
    {
        var config = _state.Config;
        IEnumerable<Floor> ActiveFloors() => _state.Floors.Values.Where(f => f.Config == config);
        if (config != _config)
        {
            _config = config;
            _weighting = WeightingFactory.Create(config?.Locators?.MultiFloor?.Weighting);
            _track?.Reload(ActiveFloors(), config?.Filtering ?? new ConfigFiltering());
        }
        var nodes = readings.Where(r => r.LastHit <= now && r.Node.HasLocation &&
            r.Distance is >= 0 and < double.PositiveInfinity && double.IsFinite(r.Node.Location.DistanceTo(default)))
            .OrderBy(r => r.Distance).ThenBy(r => r.Node.Id, StringComparer.Ordinal).ToArray();
        var weights = nodes.Select((r, i) => _weighting.Get(i, nodes.Length)
            * RangeTracker.Remaining((now - r.LastHit!.Value).TotalSeconds)).ToArray();
        var last = nodes.Max(r => r.LastHit);
        if (last == null || (_track != null && last - _track.LastHit >= _device.Timeout))
        {
            _track = null;
            if (last == null) scenario.ClearPosition();
        }

        bool initializing = _track == null;
        if (_track == null && nodes.Length >= MinimumReadings)
        {
            try
            {
                var seed = Initialize(scenario, nodes, weights);
                _track = new RangeTracker(seed, ActiveFloors(), nodes, config?.Filtering ?? new ConfigFiltering(), now);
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
        scenario.Scale = 1;
        scenario.Confidence = _track?.Confidence ?? 0;
        if (_track == null)
        {
            scenario.Trace = LocatorTrace.NoFix(null, nodes);
            return false;
        }

        var point = _track.Position;
        bool moved = !scenario.HasPosition || scenario.Location.DistanceTo(point) >= 0.1;
        scenario.SetFilteredPosition(point);
        scenario.Room = SpatialUtils.FindRoomContaining(point, _track.Floor)
            ?? ActiveFloors().Where(f => f != _track.Floor && f.Contained(point.Z))
                .OrderBy(f => f.Id, StringComparer.Ordinal)
                .Select(f => SpatialUtils.FindRoomContaining(point, f))
                .FirstOrDefault(room => room != null);
        scenario.Floor = scenario.Room?.Floor ?? _track.Floor;
        var trace = initializing
            ? LocatorTrace.Finished(scenario.Floor, nodes, weights, point, 1)
            : _track.Applied.Length > 0
                ? new LocatorTrace(LocatorOutcome.Solved, scenario.Floor, _track.Applied, point, 1)
                : new LocatorTrace(LocatorOutcome.Retained, scenario.Floor, []);
        scenario.Error = trace.Used.Average(r => (double?)Math.Pow(point.DistanceTo(r.Location) - r.Measured, 2));
        scenario.Trace = trace with
        {
            HorizontalCovariance = _track.HorizontalCovariance,
            AlreadyApplied = initializing ? [] : nodes.Except(trace.Used.Select(u => u.Link)).ToArray()
        };
        return moved;
    }

    private static Point3D Initialize(Scenario scenario, DeviceToNode[] nodes, double[] weights)
    {
        var guess = Point3D.MidPoint(nodes[0].Node.Location, nodes[1].Node.Location);
        var initial = Vector<double>.Build.DenseOfArray(new[] { guess.X, guess.Y, guess.Z });
        var objective = ObjectiveFunction.Value(x =>
        {
            scenario.ThrowIfSuperseded();
            var point = new Point3D(x[0], x[1], x[2]);
            return nodes.Select((r, i) =>
                weights[i] * Math.Pow(point.DistanceTo(r.Node.Location) - r.Distance, 2)).Sum();
        });
        var result = new NelderMeadSimplex(1e-7, 10000).FindMinimum(objective, initial).MinimizingPoint;
        if (result.Any(v => !double.IsFinite(v))) throw new ArithmeticException("Invalid initial position");
        return new Point3D(result[0], result[1], result[2]);
    }
}
