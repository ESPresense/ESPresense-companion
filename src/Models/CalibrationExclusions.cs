namespace ESPresense.Models;

/// <summary>
/// The ids kept out of automatic calibration: nodes with <c>calibrate: false</c> in config.yaml and devices whose
/// settings say so. It is independent of a node's position, stationarity and tracking.
/// </summary>
internal static class CalibrationExclusions
{
    internal static readonly IReadOnlySet<string> None = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal static HashSet<string> From(IEnumerable<ConfigNode>? nodes) => new(
        (nodes ?? Enumerable.Empty<ConfigNode>()).Where(n => !n.Calibrate).Select(n => n.GetId()),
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
