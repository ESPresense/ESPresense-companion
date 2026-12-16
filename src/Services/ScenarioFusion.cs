using ESPresense.Models;

namespace ESPresense.Services;

/// <summary>What one fusion pass chose for a device.</summary>
/// <param name="Best">The scenario to report, or null when no scenario is current.</param>
/// <param name="Moved">How many eligible scenarios' locators reported a new position this pass.</param>
/// <param name="Solved">Whether the position fed to the device filter came from a fit. The winning room scenario can differ.</param>
public sealed record FusionResult(Scenario? Best, int Moved, bool Solved);

/// <summary>Fuses eligible scenarios into one answer. Behavior and rationale: specs/fusion.md.</summary>
public static class ScenarioFusion
{
    public static FusionResult Update(Device device, ConfigFiltering filtering, DateTime now, DeviceToNode[]? released = null)
    {
        device.LastCalculated = now;
        var readings = released == null
            ? device.Scenarios.Any(s => s.IsMultiFloor) ? device.CurrentReadings() : null
            : released.Where(r => now - r.LastHit < device.Timeout).ToArray();
        var located = device.Scenarios.AsParallel()
            .Select(s => (Scenario: s, Moved: s.Locate(readings)))
            .ToArray();

        var current = device.Scenarios.Where(s => s.Current && s.HasPosition).ToList();
        var candidates = current.Where(s => !s.IsNearestNode && s.Confidence > 0).ToList();
        // Eligibility precedes probability smoothing.
        if (candidates.Count == 0)
            candidates = current.Where(s => s.IsNearestNode && s.Confidence > 0).ToList();
        if (candidates.Count == 0)
            candidates = current.Where(s => !s.IsNearestNode).ToList();
        var eligible = candidates.ToHashSet();
        var moved = located.Count(s => s.Moved && eligible.Contains(s.Scenario));

        var kalmanSource = candidates
            .OrderByDescending(s => s.Confidence)
            .FirstOrDefault();

        if (kalmanSource is { IsRangeTrack: false, Confidence: > 0 })
            device.UpdateLocation(kalmanSource.Location);

        var predictedLocation = kalmanSource is { IsRangeTrack: true }
            ? kalmanSource.Location
            : device.KalmanFilter.GetPrediction().PredictedLocation;

        foreach (var scenario in device.Scenarios)
        {
            if (!eligible.Contains(scenario))
            {
                scenario.WeightedConfidence = 0;
                scenario.Probability = 0;
                continue;
            }

            double delta = predictedLocation.DistanceTo(scenario.Location);
            double mcw = Math.Exp(-(delta * delta) / (2 * filtering.MotionSigma * filtering.MotionSigma));
            scenario.WeightedConfidence = (scenario.Confidence ?? 0) * mcw;
        }

        double totalWeightedConfidence = device.Scenarios.Sum(s => s.WeightedConfidence);
        if (totalWeightedConfidence > 0)
        {
            var priorWeight = filtering.SmoothingWeight;
            var newDataWeight = 1.0 - priorWeight;

            foreach (var scenario in device.Scenarios)
            {
                double newProb = scenario.WeightedConfidence / totalWeightedConfidence;
                scenario.Probability = priorWeight * scenario.Probability + newDataWeight * newProb;
            }

            double sumProb = device.Scenarios.Sum(s => s.Probability);
            if (sumProb > 0)
            {
                foreach (var scenario in device.Scenarios)
                    scenario.Probability /= sumProb;
            }
            else
            {
                // A newly eligible tier can have no prior, even with SmoothingWeight == 1.
                foreach (var scenario in candidates)
                    scenario.Probability = scenario.WeightedConfidence / totalWeightedConfidence;
            }
        }

        var best = candidates
            .OrderByDescending(s => s.Probability)
            .ThenByDescending(s => s.Confidence)
            .ThenBy(s => device.Scenarios.IndexOf(s))
            .FirstOrDefault();

        if (best is { IsRangeTrack: true } or { Confidence: 0 })
        {
            if (device.BestScenario != best || device.KalmanFilter.Location != best.Location)
                device.KalmanFilter.Reset(best.Location);
            kalmanSource = best;
        }
        else if (best != null && kalmanSource is { IsRangeTrack: true })
        {
            kalmanSource = candidates.Where(s => !s.IsRangeTrack).MaxBy(s => s.Confidence)!;
            device.UpdateLocation(kalmanSource.Location);
        }
        device.BestScenario = best;
        return new FusionResult(best, moved, kalmanSource is { Confidence: > 0, Trace.Outcome: LocatorOutcome.Solved });
    }
}
