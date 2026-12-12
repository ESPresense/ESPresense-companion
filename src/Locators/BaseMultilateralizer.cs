using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>
/// Base class for multilateralizer implementations providing common functionality
/// </summary>
public abstract class BaseMultilateralizer : ILocate
{
    protected readonly Device Device;
    protected readonly Floor Floor;
    protected readonly State State;
    protected readonly ILogger Logger;

    /// <param name="logger">Null discards; <see cref="ESPresense.Models.ScenarioFactory"/> passes one from the host.</param>
    protected BaseMultilateralizer(Device device, Floor floor, State state, ILogger? logger = null)
    {
        Device = device;
        Floor = floor;
        State = state;
        Logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    private DeviceToNode[]? _antennaReadings;

    /// <summary>Iterates antenna correction on detached readings, committing only the final position to the filter.</summary>
    public bool Locate(Scenario scenario)
    {
        var readings = scenario.TakeReadings(Device);
        var rawDistances = readings.Select(n => n.Distance).ToArray();
        var calibrations = readings.Select(n => State.NodeSettings?.Get(n.Node.Id).Calibration).ToArray();
        var directional = readings.Where((n, i) => (n.Node.Floors?.Contains(Floor) ?? false) && n.Node.AntennaProfile != null && calibrations[i]?.Azimuth != null && calibrations[i]?.Elevation != null).Any();
        _antennaReadings = readings;
        if (directional) scenario.BeginRefinement();
        var applied = false;
        try
        {
            var moved = LocateCore(scenario);
            if (!directional) return moved;
            for (int iteration = 0; iteration < 2 && scenario.Confidence is > 0; iteration++)
            {
                var position = scenario.Location;
                for (int i = 0; i < readings.Length; i++)
                {
                    var dn = readings[i];
                    var c = calibrations[i];
                    var gain = AntennaGain.Db(dn.Node.AntennaProfile, c?.Azimuth, c?.Elevation, dn.Node.Location, position);
                    var absorption = c?.Absorption ?? OptimizationResults.DefaultAbsorption;
                    if (absorption > 0 && double.IsFinite(absorption))
                        dn.Distance = rawDistances[i] * Math.Pow(10, gain / (10 * absorption));
                }
                moved |= LocateCore(scenario);
            }
            scenario.EndRefinement(apply: true);
            applied = true;
            if (scenario.Confidence is not > 0) return false;
            AssignRoom(scenario);
            return scenario.Location.DistanceTo(scenario.LastLocation) >= 0.1;
        }
        finally
        {
            for (int i = 0; i < readings.Length; i++) readings[i].Distance = rawDistances[i];
            _antennaReadings = null;
            if (directional && !applied) scenario.EndRefinement(apply: false);
        }
    }

    protected abstract bool LocateCore(Scenario scenario);

    /// <summary>
    /// Initializes scenario with valid nodes and performs initial validation
    /// </summary>
    /// <returns>True if there are enough nodes to proceed with localization</returns>
    protected bool InitializeScenario(Scenario scenario, out DeviceToNode[] nodes, out Point3D guess)
    {
        var confidence = scenario.Confidence ?? 0;

        nodes = (_antennaReadings ?? scenario.TakeReadings(Device))
            .Where(a => a.Node?.Floors?.Contains(Floor) ?? false)
            .OrderBy(a => a.Distance)
            .ToArray();

        var pos = nodes.Select(a => a.Node!.Location).ToArray();

        scenario.Minimum = nodes.Min(a => (double?)a.Distance);
        scenario.LastHit = nodes.Max(a => a.LastHit);
        scenario.Fixes = pos.Length;

        if (pos.Length <= 1)
        {
            ResetScenario(scenario);
            scenario.Trace = LocatorTrace.NoFix(Floor, nodes);
            guess = Point3D.NaN;
            return false;
        }

        scenario.Floor = Floor;

        guess = confidence < 5
            ? Point3D.MidPoint(pos[0], pos[1])
            : scenario.Location;

        return true;
    }

    /// <summary>
    /// Resets scenario properties when localization cannot proceed
    /// </summary>
    protected void ResetScenario(Scenario scenario)
    {
        scenario.Room = null;
        scenario.Confidence = 0;
        scenario.Error = null;
        scenario.Floor = null;
    }

    /// <summary>
    /// Clamps a point to within floor bounds
    /// </summary>
    protected Point3D ClampToFloorBounds(Point3D point)
    {
        if (Floor.Bounds == null || Floor.Bounds.Length < 2)
            return point;

        return new Point3D(
            Math.Clamp(point.X, Floor.Bounds[0].X, Floor.Bounds[1].X),
            Math.Clamp(point.Y, Floor.Bounds[0].Y, Floor.Bounds[1].Y),
            Math.Clamp(point.Z, Floor.Bounds[0].Z, Floor.Bounds[1].Z)
        );
    }

    /// <summary>
    /// Calculates and sets Pearson correlation for the scenario
    /// </summary>
    protected void CalculateAndSetPearsonCorrelation(Scenario scenario, DeviceToNode[] nodes)
    {
        if (nodes.Length >= 2)
        {
            var measuredDistances = nodes.Select(dn => dn.Distance).ToList();
            var calculatedDistances = nodes.Select(dn => scenario.Location.DistanceTo(dn.Node!.Location)).ToList();
            scenario.PearsonCorrelation = MathUtils.CalculatePearsonCorrelation(measuredDistances, calculatedDistances);
        }
        else
        {
            scenario.PearsonCorrelation = null;
        }
    }

    /// <summary>
    /// Per-axis step used to seed the optimizer's simplex when the guess already sits on the target
    /// </summary>
    protected const double FallbackPerturbation = 0.1;

    /// <summary>
    /// Unit vector pointing from <paramref name="from"/> to <paramref name="to"/>, used to seed the
    /// optimizer's initial simplex. When the two points coincide the difference is the zero vector,
    /// whose normalization is degenerate (zero or NaN) and would collapse the simplex, so a fixed
    /// small perturbation is returned instead.
    /// </summary>
    protected static Vector<double> DirectionOrFallback(Vector<double> from, Vector<double> to)
    {
        var direction = to.Subtract(from);
        var norm = direction.L2Norm();
        if (!(norm > 1e-9) || double.IsInfinity(norm))
            return Vector<double>.Build.Dense(direction.Count, FallbackPerturbation);
        return direction.Divide(norm);
    }

    /// <summary>
    /// Assigns room to scenario based on location
    /// </summary>
    protected void AssignRoom(Scenario scenario)
    {
        scenario.Room = Floor.Rooms.Values.FirstOrDefault(a =>
            a.Polygon?.EnclosesPoint(scenario.Location.ToPoint2D()) ?? false);
    }

    /// <summary>
    /// Performs final validation and room assignment
    /// </summary>
    /// <param name="nodes">The nodes this pass used</param>
    /// <param name="solvedWeights">The fit's per-node weights, left null unless the fit completed</param>
    /// <param name="solvedScale">The factor the fit applied to geometric distance</param>
    /// <returns>True if scenario has moved and is valid</returns>
    protected bool FinalizeScenario(Scenario scenario, int confidence, DeviceToNode[] nodes, double[]? solvedWeights = null, double solvedScale = 1)
    {
        scenario.Confidence = confidence;
        scenario.Trace = LocatorTrace.Finished(Floor, nodes, solvedWeights, scenario.Fit, solvedScale);

        if (confidence <= 0) return false;
        if (Math.Abs(scenario.Location.DistanceTo(scenario.LastLocation)) < 0.1) return false;

        AssignRoom(scenario);
        return true;
    }

    /// <summary>
    /// Handles exceptions during localization
    /// </summary>
    protected int HandleLocatorException(Exception ex, Scenario scenario, Point3D fallbackGuess)
    {
        if (ex is ReadingsSupersededException) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex); // not a failure: Scenario.Locate drops this solve
        scenario.UpdateLocation(!double.IsNaN(fallbackGuess.X) ? fallbackGuess : new Point3D());
        Logger.LogError("Error finding location for {Device}: {Message}", Device, ex.Message);
        return 0;
    }
}
