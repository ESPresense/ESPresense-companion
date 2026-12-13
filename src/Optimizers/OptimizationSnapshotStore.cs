using ESPresense.Models;

namespace ESPresense.Optimizers;

/// <summary>
/// The rolling history of node-to-node and anchor measurements the optimizers train and validate on.
/// Owned by <see cref="OptimizationRunner"/>, which alone writes it; <see cref="ESPresense.Services.OptimizerDebugService"/>
/// also reads it, through <see cref="ToArray"/>, to report on the history.
/// </summary>
public sealed class OptimizationSnapshotStore
{
    private readonly object _lock = new();
    private readonly List<OptimizationSnapshot> _snapshots = new();
    private HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records the current measurements from <paramref name="state"/> and drops snapshots older than the
    /// configured training window (30 minutes by default).
    /// </summary>
    /// <returns>The new snapshot.</returns>
    public OptimizationSnapshot Take(State state)
    {
        var os = state.ReadMeasures();
        var expiryMinutes = state.Config?.Optimization?.EffectiveTrainingWindowMins ?? 30;
        var expiryThreshold = DateTime.UtcNow.AddMinutes(-expiryMinutes);
        lock (_lock)
        {
            _snapshots.RemoveAll(s => s.Timestamp < expiryThreshold);
            os = CalibrationExclusions.Filter(os, _excluded);
            if (_excluded.Count == 0 || os.Measures.Count > 0) _snapshots.Add(os);
        }
        return os;
    }

    /// <summary>Adds snapshots as-is, without expiring anything.</summary>
    public void AddRange(IEnumerable<OptimizationSnapshot> snapshots)
    {
        lock (_lock) _snapshots.AddRange(snapshots.Select(s => CalibrationExclusions.Filter(s, _excluded))
            .Where(s => _excluded.Count == 0 || s.Measures.Count > 0));
    }

    /// <summary>
    /// Evicts excluded links from existing history immediately. Re-enabling an id starts with fresh
    /// evidence; it does not resurrect old samples. Copies keep snapshots held by a running cycle stable.
    /// </summary>
    public void Exclude(IReadOnlySet<string> excluded)
    {
        lock (_lock)
        {
            _excluded = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < _snapshots.Count; i++)
                _snapshots[i] = CalibrationExclusions.Filter(_snapshots[i], _excluded);
            // Empty timestamps must not make a re-enabled source appear to have a mature history.
            _snapshots.RemoveAll(s => s.Measures.Count == 0);
        }
    }

    public OptimizationSnapshot[] ToArray()
    {
        lock (_lock) return _snapshots.ToArray();
    }

    public int Count
    {
        get { lock (_lock) return _snapshots.Count; }
    }

    public int MeasurementCount
    {
        get { lock (_lock) return _snapshots.Sum(s => s.Measures.Count); }
    }
}
