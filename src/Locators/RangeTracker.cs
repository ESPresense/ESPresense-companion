using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>One range EKF per floor. See specs/fusion.md.</summary>
internal sealed class RangeTracker
{
    private readonly Dictionary<string, (DateTime Time, double Distance)> _consumed = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Comparison(DateTime Time, double Change, bool Early, double Distance, double? Limit);
    private readonly Dictionary<string, Comparison> _changes = new(StringComparer.OrdinalIgnoreCase);
    private Estimate[] _models = [];
    private ConfigFiltering _settings;
    private readonly Dictionary<string, DateTime> _support = new(StringComparer.OrdinalIgnoreCase);
    private Estimate _selected;
    private Estimate? _challenger;
    private DateTime _challengeSince;
    private DateTime _time;
    private DateTime _reportTime;

    private double Speed => Math.Max(0.1, _settings.MaxVelocity);
    private double Drift(double seconds) => seconds * (Speed * Speed + Math.Max(0, _settings.ProcessNoise));
    private double Age => Math.Max(0, (_reportTime - _time).TotalSeconds);

    private static double Overdue(double age) => Math.Max(0, age - 5);
    internal static double Remaining(double age) => Math.Exp(-Overdue(age) / 2);

    private Matrix<double> _reported = null!;
    public Point3D Position => _selected.Position;
    public Floor? Floor => _selected.Floor;
    public (double Xx, double Xy, double Yy) HorizontalCovariance =>
        (_reported[0, 0], _reported[0, 1], _reported[1, 1]);

    public double Variance => _reported.Trace();
    public int Confidence => Math.Clamp((int)Math.Round(100 / (1 + Math.Sqrt(Variance))), 2, 99);
    public DateTime LastHit => _time;

    public LocatorTraceNode[] Applied { get; private set; } = [];

    public RangeTracker(Point3D seed, IEnumerable<Floor> floors, DeviceToNode[] initial, ConfigFiltering settings, DateTime? now = null)
    {
        _settings = settings;
        _selected = Reconcile(floors, seed);
        _time = initial.Max(r => r.LastHit!.Value);
        _reportTime = now ?? _time;
        double Freshness(DeviceToNode r) => Remaining((_reportTime - r.LastHit!.Value).TotalSeconds);
        if (_models.Length > 1 && initial.Sum(r => Freshness(r) *
                Math.Pow(r.Distance - r.Node.Location.DistanceTo(seed), 2) / RangeNoise(r.Distance)) > initial.Sum(Freshness))
        {
            double Weight(DeviceToNode r) => Freshness(r) / Math.Max(NoiseFloor, r.Distance * r.Distance);
            var height = initial.Sum(r => Weight(r) * r.Node.Location.Z) / initial.Sum(Weight);
            _selected = _models.MinBy(m => Math.Abs(m.TypicalHeight - height))!;
        }
        foreach (var range in initial)
            _consumed[range.Node.Id] = (range.LastHit!.Value, range.Distance);
        foreach (var model in _models) model.SeedRanges(initial);
        Project();
    }

    private void Project()
    {
        _reported = _selected.Covariance.Clone();
        _selected.Relax(_reported, _time, _reportTime);
        _reported[0, 0] += Drift(Age);
        _reported[1, 1] += Drift(Age);
        _reported[2, 2] = _selected.VerticalVariance(_reported[2, 2], Age, Drift(Age));
    }

    public void Reload(IEnumerable<Floor> floors, ConfigFiltering settings)
    {
        _settings = settings;
        _selected = Reconcile(floors, Position);
        Project();
    }

    private Estimate Reconcile(IEnumerable<Floor> floors, Point3D seed)
    {
        var bounded = floors.Where(f => f.Bounds is { Length: >= 2 } b && b[1].Z >= b[0].Z)
            .OrderBy(f => f.Id, StringComparer.Ordinal).ToArray();
        var next = bounded.Cast<Floor?>().DefaultIfEmpty().Select(f =>
            _models.FirstOrDefault(m => m.Matches(f)) ?? new Estimate(f, seed)).ToArray();
        if (!_models.SequenceEqual(next))
        {
            _challenger = null;
            _support.Clear();
            foreach (var model in next) model.Score = 0;
        }
        _models = next;
        var first = SpatialUtils.FindFloorsAt(seed.Z, bounded).FirstOrDefault();
        return next.FirstOrDefault(m => m == _selected) ?? next.First(m => m.Floor == first);
    }

    private double NoiseFloor => Math.Max(0.1, _settings.MeasurementNoise);
    private double RangeNoise(double distance) => NoiseFloor + Math.Pow(0.18 * distance, 2);

    private static double Motion(Comparison[] recent)
    {
        if (recent.Length < 3) return 1;
        double minimum = recent.Count(c => c.Early) >= 2 ? 0.1 : 0;
        var change = recent.Select(c => c.Change).OrderDescending().ElementAt(1);
        return Math.Clamp(change - 1, minimum, 1);
    }

    public bool Update(DeviceToNode[] readings, DateTime now, double[]? weights = null)
    {
        _reportTime = now;
        double maxWeight = weights?.Max() ?? 1;
        double Noise(DeviceToNode r, int index)
        {
            double age = Math.Max(0, (now - r.LastHit!.Value).TotalSeconds);
            double noise = RangeNoise(r.Distance) + Math.Pow(Speed * age, 2);
            if (r.DistVar is > 0 and < double.PositiveInfinity)
                noise += Math.Min(r.DistVar.Value, r.Distance * r.Distance + 0.1);
            if (weights != null && maxWeight > 0)
                noise /= Math.Clamp(weights[index] / maxWeight, 0.1, 1);
            return noise;
        }

        var fresh = readings.Select((reading, index) => (reading, index))
            .Where(x => x.reading.LastHit > _consumed.GetValueOrDefault(x.reading.Node.Id).Time)
            .OrderBy(x => x.reading.LastHit).ThenBy(x => x.reading.Node.Id, StringComparer.Ordinal)
            .Select(x => (x.reading, x.index, noise: Noise(x.reading, x.index))).ToArray();
        Applied = fresh.Select(x => new LocatorTraceNode(x.reading, x.reading.Node.Location,
            x.reading.Distance, weights?[x.index])).ToArray();
        if (fresh.Length == 0)
        {
            Project();
            return false;
        }

        foreach (var (r, _, noise) in fresh)
        {
            if (!_consumed.TryGetValue(r.Node.Id, out var before) || r.LastHit - before.Time > TimeSpan.FromSeconds(11)) continue;
            double variance = RangeNoise(r.Distance) + (r.DistVar is > 0 and < double.PositiveInfinity ? r.DistVar.Value : 0);
            var time = r.LastHit!.Value;
            var delta = Math.Abs(r.Distance - before.Distance);
            bool close = (time - before.Time).TotalSeconds <= 6 && r.Distance <= 1 && before.Distance <= 1 && delta <= Math.Sqrt(NoiseFloor);
            _changes[r.Node.Id] = new Comparison(time, delta / Math.Sqrt(variance), (time - before.Time).TotalSeconds < 4,
                r.Distance, close ? r.Distance * r.Distance + noise : null);
        }

        var recent = _changes.Values.Where(c => (now - c.Time).TotalSeconds <= 6).ToArray();
        var constraint = recent.Where(c => c.Limit.HasValue).MinBy(c => c.Distance);
        double strength = constraint == null ? 0 : Math.Clamp(6 - (now - constraint.Time).TotalSeconds, 0, 1);
        var comparisons = recent.Length >= 3 ? recent
            : _changes.Values.Where(c => (now - c.Time).TotalSeconds <= 11).ToArray();
        var motion = (1 - strength) * Motion(comparisons);
        foreach (var (r, _, noise) in fresh)
        {
            var time = r.LastHit!.Value;
            var evidenceWeight = _consumed.TryGetValue(r.Node.Id, out var previous)
                ? 1 - Math.Exp(-(time - previous.Time).TotalSeconds / 3) : 1;
            _consumed[r.Node.Id] = (time, r.Distance);
            var start = _time;
            double dt = Math.Max(0, (time - _time).TotalSeconds);
            if (time > _time) _time = time;
            var drift = dt * (Math.Max(0, _settings.ProcessNoise) + motion * Speed * Speed);
            foreach (var model in _models)
            {
                model.Relax(model.Covariance, start, _time);
                model.Observe(r, drift, noise, dt, evidenceWeight);
                if (constraint?.Limit is double limit && time >= constraint.Time) model.LimitVariance(limit, strength);
            }
            if (_models.Length > 1) CompareFloors(r.Node.Id, time);
        }
        Project();
        return true;
    }

    private void CompareFloors(string receiver, DateTime observed)
    {
        double peak = _models.Max(m => m.Score);
        foreach (var m in _models) m.Score = Math.Max(-8, m.Score - peak);
        var best = _models.MaxBy(m => m.Score)!;
        if (best == _selected || best.Score - _selected.Score < 2)
        {
            _challenger = null;
            return;
        }
        if (best != _challenger)
        {
            _challenger = best;
            _challengeSince = _time;
            _support.Clear();
        }
        if (best.Evidence > _selected.Evidence) _support[receiver] = observed;
        if (_support.Values.Count(t => (_time - t).TotalSeconds <= 6) < 3 || (_time - _challengeSince).TotalSeconds < 2) return;
        _selected = best;
        _challenger = null;
    }

    private sealed class Estimate
    {
        public Floor? Floor { get; }
        public Point3D Position { get; private set; }
        public Matrix<double> Covariance { get; private set; } = Matrix<double>.Build.DenseDiagonal(3, 3, 1);
        public double Score { get; set; }
        public double Evidence { get; private set; }

        private readonly double? _lower;
        private readonly double? _upper;

        public double TypicalHeight => _lower is double lower && _upper is double upper
            ? lower + Math.Min(1, (upper - lower) / 2) : Position.Z;

        public bool Matches(Floor? floor) => Floor == floor &&
            _lower == floor?.Bounds?[0].Z && _upper == floor?.Bounds?[1].Z;

        public Estimate(Floor? floor, Point3D seed)
        {
            Floor = floor;
            _lower = floor?.Bounds?[0].Z;
            _upper = floor?.Bounds?[1].Z;
            if (_lower.HasValue && _lower == _upper) Covariance[2, 2] = 0;
            Position = Constrain(seed);
        }

        private Point3D Constrain(Point3D p)
        {
            if (_lower is not double lower || _upper is not double upper) return p;
            double margin = Math.Min(0.05, (upper - lower) / 4);
            return new Point3D(p.X, p.Y, Math.Clamp(p.Z, lower + margin, upper - margin));
        }

        private sealed record Contribution(DateTime Time, Vector<double> Axis);
        private readonly Dictionary<string, Contribution> _ranges = new(StringComparer.OrdinalIgnoreCase);

        public void SeedRanges(DeviceToNode[] initial)
        {
            foreach (var r in initial)
            {
                var delta = Position - r.Node.Location;
                var axis = Vector<double>.Build.DenseOfArray([delta.X, delta.Y, delta.Z])
                    / (Math.Max(delta.Length, 1e-6) * Math.Sqrt(initial.Length));
                if (_lower.HasValue && _lower == _upper) axis[2] = 0;
                _ranges[r.Node.Id] = new(r.LastHit!.Value, axis);
            }
        }

        public void Relax(Matrix<double> target, DateTime from, DateTime to)
        {
            if (to <= from) return;
            foreach (var (time, axis) in _ranges.Values)
            {
                var lost = Remaining((from - time).TotalSeconds) - Remaining((to - time).TotalSeconds);
                if (lost <= 0) continue;
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j < 3; j++)
                        target[i, j] += lost * axis[i] * axis[j];
            }
        }

        public double VerticalVariance(double variance, double dt, double drift)
        {
            if (_lower == null) return variance + drift * 0.12;
            if (_lower == _upper) return 0;
            return variance * Math.Exp(-2 * dt / 10) + drift * 0.12;
        }

        public void LimitVariance(double bound, double strength)
        {
            if (Covariance.Trace() <= bound) return;
            var eigen = Covariance.Evd(Symmetricity.Symmetric);
            for (int i = 0; i < 3; i++)
            {
                var excess = eigen.EigenValues[i].Real - bound;
                if (excess <= 0) continue;
                var axis = eigen.EigenVectors.Column(i);
                Covariance -= strength * excess * axis.OuterProduct(axis);
            }
        }

        public void Observe(DeviceToNode reading, double drift, double noise, double dt, double evidenceWeight)
        {
            Covariance[2, 2] = VerticalVariance(Covariance[2, 2], dt, drift);
            Covariance[0, 0] += drift;
            Covariance[1, 1] += drift;
            if (_lower.HasValue)
            {
                double height = TypicalHeight;
                double decay = Math.Exp(-dt / 10);
                foreach (var entry in _ranges.Values) entry.Axis[2] *= decay;
                Position = new Point3D(Position.X, Position.Y, height + decay * (Position.Z - height));
                for (int i = 0; i < 2; i++)
                {
                    Covariance[i, 2] *= decay;
                    Covariance[2, i] *= decay;
                }
            }
            var delta = Position - reading.Node.Location;
            double distance = delta.Length;
            double residual = reading.Distance - distance;
            var h = Vector<double>.Build.DenseOfArray(new[] { delta.X, delta.Y, delta.Z }) / Math.Max(distance, 1e-6);
            var projected = Covariance * h;
            double innovation = noise + h.DotProduct(projected);
            double squared = residual * residual / innovation;
            Evidence = -0.5 * (Math.Min(squared, 9) + Math.Log(innovation));
            Score = Score * Math.Exp(-dt / 12) + evidenceWeight * Evidence;

            // Inflate R for outliers so they also reduce covariance less.
            double denominator = innovation * Math.Max(1, squared / 9);
            var step = projected * (residual / denominator);
            Position = Constrain(Position + new Vector3D(step[0], step[1], step[2]));
            Covariance -= projected.OuterProduct(projected) / denominator;
            foreach (var entry in _ranges.Values)
            {
                var adjustment = h.DotProduct(entry.Axis) / denominator;
                for (int i = 0; i < 3; i++) entry.Axis[i] -= projected[i] * adjustment;
            }
            _ranges[reading.Node.Id] = new(reading.LastHit!.Value, projected * (Math.Sqrt(noise) / denominator));
        }
    }
}
