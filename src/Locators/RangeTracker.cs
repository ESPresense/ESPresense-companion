using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>One range EKF per floor. See specs/fusion.md.</summary>
internal sealed class RangeTracker
{
    private readonly Dictionary<string, (DateTime Time, double Distance)> _consumed = new(StringComparer.OrdinalIgnoreCase);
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

    public Point3D Position => _selected.Position;
    public Floor? Floor => _selected.Floor;
    public (double Xx, double Xy, double Yy) HorizontalCovariance =>
        (_selected.Covariance[0, 0] + Drift(Age), _selected.Covariance[0, 1], _selected.Covariance[1, 1] + Drift(Age));

    public double Variance => HorizontalCovariance.Xx + HorizontalCovariance.Yy + _selected.VerticalVariance(Age, Drift(Age));
    public int Confidence => Math.Clamp((int)Math.Round(100 / (1 + Math.Sqrt(Variance))), 2, 99);
    public DateTime LastHit => _time;

    public LocatorTraceNode[] Applied { get; private set; } = [];

    public RangeTracker(Point3D seed, IEnumerable<Floor> floors, DeviceToNode[] initial, ConfigFiltering settings, DateTime? now = null)
    {
        _settings = settings;
        _selected = Reconcile(floors, seed);
        foreach (var range in initial)
            _consumed[range.Node.Id] = (range.LastHit!.Value, range.Distance);
        _time = _consumed.Values.Max(r => r.Time);
        _reportTime = now ?? _time;
    }

    public void Reload(IEnumerable<Floor> floors, ConfigFiltering settings)
    {
        _settings = settings;
        _selected = Reconcile(floors, Position);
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

    public bool Update(DeviceToNode[] readings, DateTime now, double[]? weights = null)
    {
        _reportTime = now;
        var fresh = readings.Select((reading, index) => (reading, index))
            .Where(x => x.reading.LastHit > _consumed.GetValueOrDefault(x.reading.Node.Id).Time)
            .OrderBy(x => x.reading.LastHit).ThenBy(x => x.reading.Node.Id, StringComparer.Ordinal).ToArray();
        Applied = fresh.Select(x => new LocatorTraceNode(x.reading, x.reading.Node.Location,
            x.reading.Distance, weights?[x.index])).ToArray();
        if (fresh.Length == 0) return false;

        var close = fresh.Select(x => x.reading)
            .Where(r => r.Distance <= 1 && now - r.LastHit <= TimeSpan.FromSeconds(6)
                && _consumed.TryGetValue(r.Node.Id, out var prior) && prior.Distance <= 1
                && r.LastHit - prior.Time <= TimeSpan.FromSeconds(6)
                && Math.Abs(r.Distance - prior.Distance) <= Math.Sqrt(Math.Max(0.1, _settings.MeasurementNoise)))
            .MinBy(r => r.Distance);
        double maxWeight = weights?.Max() ?? 1;
        foreach (var (r, index) in fresh)
        {
            var time = r.LastHit!.Value;
            _consumed[r.Node.Id] = (time, r.Distance);
            double dt = Math.Max(0, (time - _time).TotalSeconds);
            if (time > _time) _time = time;
            var drift = close != null ? dt * Math.Max(0, _settings.ProcessNoise) : Drift(dt);
            double age = Math.Max(0, (now - time).TotalSeconds);
            double noise = Math.Max(0.1, _settings.MeasurementNoise) + Math.Pow(0.18 * r.Distance, 2)
                + Math.Pow(Speed * age, 2);
            if (r.DistVar is > 0 and < double.PositiveInfinity)
                noise += Math.Min(r.DistVar.Value, r.Distance * r.Distance + 0.1);
            if (weights != null && maxWeight > 0)
                noise /= Math.Clamp(weights[index] / maxWeight, 0.1, 1);
            foreach (var model in _models)
            {
                model.Observe(r.Node.Location, r.Distance, drift, noise, dt);
                if (r == close) model.LimitVariance(r.Distance * r.Distance + noise);
            }
            if (_models.Length > 1) CompareFloors(r.Node.Id);
        }
        return true;
    }

    private void CompareFloors(string receiver)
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
        if (best.Evidence > _selected.Evidence) _support[receiver] = _time;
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

        public double VerticalVariance(double dt, double drift)
        {
            if (_lower == null) return Covariance[2, 2] + drift * 0.12;
            if (_lower == _upper) return 0;
            return Covariance[2, 2] * Math.Exp(-2 * dt / 10) + drift * 0.12;
        }

        public void LimitVariance(double bound)
        {
            if (Covariance.Trace() <= bound) return;
            var eigen = Covariance.Evd(Symmetricity.Symmetric);
            for (int i = 0; i < 3; i++)
            {
                var excess = eigen.EigenValues[i].Real - bound;
                if (excess <= 0) continue;
                var axis = eigen.EigenVectors.Column(i);
                Covariance -= excess * axis.OuterProduct(axis);
            }
        }

        public void Observe(Point3D node, double range, double drift, double noise, double dt)
        {
            Covariance[2, 2] = VerticalVariance(dt, drift);
            Covariance[0, 0] += drift;
            Covariance[1, 1] += drift;
            if (_lower is double lower && _upper is double upper)
            {
                double height = lower + Math.Min(1, (upper - lower) / 2);
                double decay = Math.Exp(-dt / 10);
                Position = new Point3D(Position.X, Position.Y, height + decay * (Position.Z - height));
                for (int i = 0; i < 2; i++)
                {
                    Covariance[i, 2] *= decay;
                    Covariance[2, i] *= decay;
                }
            }
            var delta = Position - node;
            double distance = delta.Length;
            double residual = range - distance;
            var h = Vector<double>.Build.DenseOfArray(new[] { delta.X, delta.Y, delta.Z }) / Math.Max(distance, 1e-6);
            var projected = Covariance * h;
            double innovation = noise + h.DotProduct(projected);
            double squared = residual * residual / innovation;
            Evidence = -0.5 * (Math.Min(squared, 9) + Math.Log(innovation));
            Score = Score * Math.Exp(-dt / 6) + Evidence;

            // Inflate R for outliers so they also reduce covariance less.
            double denominator = innovation * Math.Max(1, squared / 9);
            var step = projected * (residual / denominator);
            Position = Constrain(Position + new Vector3D(step[0], step[1], step[2]));
            Covariance -= projected.OuterProduct(projected) / denominator;
        }
    }
}
