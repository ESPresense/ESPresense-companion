using ESPresense.Utils;
using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Weighting;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Optimization;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

public class MLEMultilateralizer : BaseMultilateralizer
{
    private readonly IWeighting _weighting;

    /// <summary>Replaces the configured weighting; tests use it to act between taking the readings and solving.</summary>
    internal IWeighting Weighting { init => _weighting = value; }

    public MLEMultilateralizer(Device device, Floor floor, State state, ILogger? logger = null) : base(device, floor, state, logger)
    {
        // Load weighting from MLE config, defaulting to Gaussian if not specified
        _weighting = WeightingFactory.Create(state.Config?.Locators?.Mle?.Weighting);
    }

    protected override bool LocateCore(Scenario scenario)
    {
        double Error(IList<double> x, DeviceToNode dn)
        {
            double expectedDistance = Math.Sqrt(Math.Pow(dn.Node!.Location.X - x[0], 2) +
                                                Math.Pow(dn.Node!.Location.Y - x[1], 2) +
                                                Math.Pow(dn.Node!.Location.Z - x[2], 2));
            double error = dn.Distance - expectedDistance;
            double fallbackVariance = 1e-6; // This should be a small positive number
            double variance = dn.DistVar ?? fallbackVariance;
            variance = Math.Max(variance, fallbackVariance); // Ensure variance is never zero

            return error * error / (2 * variance);
        }

        if (!InitializeScenario(scenario, out var nodes, out var guess))
            return false;

        int confidence = scenario.Confidence ?? 0;
        double[]? solvedWeights = null;
        try
        {
            if (nodes.Length < 3 || Floor.Bounds == null || Floor.Bounds.Length < 2)
            {
                confidence = 1;
                scenario.UpdateLocation(guess);
            }
            else
            {
                var weights = nodes.Select((dn, i) => _weighting.Get(i, nodes.Length)).ToArray();
                var weightSum = weights.Sum();
                if (weightSum <= 0) weightSum = 1;

                var lowerBound = Vector<double>.Build.DenseOfArray(new[] { Floor.Bounds[0].X, Floor.Bounds[0].Y, Floor.Bounds[0].Z, 0.5 });
                var upperBound = Vector<double>.Build.DenseOfArray(new[] { Floor.Bounds[1].X, Floor.Bounds[1].Y, Floor.Bounds[1].Z, 1.5 });
                var obj = ObjectiveFunction.Value(
                    x =>
                    {
                        scenario.ThrowIfSuperseded();
                        var distanceFromBoundingBox = lowerBound.Subtract(x)
                            .PointwiseMaximum(x.Subtract(upperBound))
                            .PointwiseMaximum(0)
                            .L2Norm();
                        return (distanceFromBoundingBox > 0 ? Math.Pow(5, 1 + distanceFromBoundingBox) : 0) + Math.Pow(5 * (1 - x[3]), 2) + nodes
                            .Select((dn, i) => new { err = Error(x, dn), weight = weights[i] })
                            .Sum(a => a.weight * a.err) / weightSum;
                    });

                var clampedGuess = ClampToFloorBounds(guess);
                var initialGuess = Vector<double>.Build.DenseOfArray(new[]
                {
                    clampedGuess.X,
                    clampedGuess.Y,
                    clampedGuess.Z,
                    scenario.Scale ?? 1.0
                });
                var centroid = Point3D.Centroid(nodes.Select(n => n.Node!.Location).Take(3)).ToVector();
                var vectorToCentroid = DirectionOrFallback(initialGuess.SubVector(0, 3), centroid);
                var scaleDelta = 0.05 * initialGuess[3];
                var initialPerturbation = Vector<double>.Build.DenseOfEnumerable(vectorToCentroid.Append(scaleDelta));
                var solver = new NelderMeadSimplex(1e-7, 10000);
                var result = solver.FindMinimum(obj, initialGuess, initialPerturbation);
                var minimizingPoint = result.MinimizingPoint.PointwiseMinimum(upperBound).PointwiseMaximum(lowerBound);
                scenario.UpdateLocation(new Point3D(minimizingPoint[0], minimizingPoint[1], minimizingPoint[2]));
                scenario.Scale = minimizingPoint[3];
                solvedWeights = weights;
                scenario.Fixes = nodes.Length;
                scenario.Error = result.FunctionInfoAtMinimum.Value;
                scenario.Iterations = result switch
                {
                    MinimizationWithLineSearchResult mwl =>
                        mwl.IterationsWithNonTrivialLineSearch + mwl.TotalLineSearchIterations,
                    _ => result.Iterations
                };

                scenario.ReasonForExit = result.ReasonForExit;

                CalculateAndSetPearsonCorrelation(scenario, nodes);

                // Calculate number of possible nodes for this floor
                int nodesPossibleOnline = State.Nodes.Values
                    .Count(n => n.Floors?.Contains(Floor) ?? false);

                // Use the centralized confidence calculation
                confidence = MathUtils.CalculateConfidence(
                    scenario.Error,
                    scenario.PearsonCorrelation,
                    nodes.Length,
                    nodesPossibleOnline
                );
            }
        }
        catch (MaximumIterationsException)
        {
            scenario.ReasonForExit = ExitCondition.ExceedIterations;
            confidence = 1;
            scenario.UpdateLocation(guess);
        }
        catch (Exception ex)
        {
            confidence = HandleLocatorException(ex, scenario, guess);
        }

        return FinalizeScenario(scenario, confidence, nodes, solvedWeights); // MLE's error term ignores scale
    }
}