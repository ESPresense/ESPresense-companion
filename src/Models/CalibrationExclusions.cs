namespace ESPresense.Models;

/// <summary>Calibration eligibility is independent of a node's position, stationarity and tracking.</summary>
internal static class CalibrationExclusions
{
    internal static HashSet<string> From(ConfigOptimization? optimization) => new(
        (optimization?.Exclude ?? Array.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)),
        StringComparer.OrdinalIgnoreCase);

    internal static bool Includes(Measure measure, IReadOnlySet<string> excluded) =>
        (measure.Tx?.Id is { } tx && excluded.Contains(tx)) || (measure.Rx?.Id is { } rx && excluded.Contains(rx));

    internal static OptimizationSnapshot Filter(OptimizationSnapshot snapshot, IReadOnlySet<string> excluded) =>
        excluded.Count == 0 ? snapshot : new OptimizationSnapshot
        {
            Timestamp = snapshot.Timestamp,
            Measures = snapshot.Measures.Where(m => !Includes(m, excluded)).ToList()
        };
}
