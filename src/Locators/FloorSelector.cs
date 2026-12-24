using ESPresense.Extensions;
using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>Chooses the floor that best explains a device's ranges, with hysteresis. See specs/fusion.md.</summary>
internal sealed class FloorSelector
{
    private const double SlabLoss = 0.5;      // most log range added per floor plane crossed, about 1.65x
    private const double ScalePrior = 0.02;   // weak: tag power is often wrong, but not by an unlimited amount
    private const double OffMapPenalty = 0.3; // soft, because maps are often unfinished
    private const double SmoothingSeconds = 10;
    private const double SwitchLead = 0.25;
    private const double ScoreFloor = 0.02;   // keeps a near-perfect fit from producing unbounded evidence
    private const double MinRange = 0.1;
    private const double QuietMargin = 10;     // dB a floor's loudest node may be behind the loudest of all
    private const double QuietPenalty = 0.4;   // log score for each dB beyond that
    private const double Unheard = -95;       // dBm, about the weakest signal a node reports
    internal static readonly TimeSpan NodeSilence = TimeSpan.FromMinutes(5);

    private readonly Dictionary<Floor, double> _scores = new();
    private DateTime _time;

    public Floor? Selected { get; private set; }

    /// <summary>Height a device is assumed to be carried or placed at on a floor.</summary>
    private static double TypicalHeight(Floor f) => f.Bounds![0].Z + Math.Min(1, (f.Bounds[1].Z - f.Bounds[0].Z) / 2);

    /// <param name="working">Every located node that is reporting, whether or not it hears this device.</param>
    public Floor? Update(DeviceToNode[] readings, IEnumerable<Floor> allFloors, IEnumerable<Node> working)
    {
        var floors = allFloors.Where(f => f.Bounds is { Length: >= 2 }).OrderBy(f => f.Bounds![0].Z).ThenBy(f => f.Id, StringComparer.Ordinal).ToArray();
        foreach (var gone in _scores.Keys.Except(floors).ToArray()) _scores.Remove(gone);
        if (Selected != null && !floors.Contains(Selected)) Selected = null;
        if (floors.Length == 0) return null;

        var time = readings.Max(r => r.LastHit) ?? _time;
        var blend = 1 - Math.Exp(-Math.Max(0, (time - _time).TotalSeconds) / SmoothingSeconds);
        _time = time;

        var loudest = new Dictionary<Floor, double>();
        void Hears(Node node, double received)
        {
            foreach (var floor in SpatialUtils.FindFloorsAt(node.Location.Z, floors))
                loudest[floor] = Math.Max(received, loudest.GetValueOrDefault(floor, Unheard));
        }
        foreach (var node in working) Hears(node, Unheard);
        foreach (var reading in readings) Hears(reading.Node!, reading.Received);
        var top = loudest.Values.Max();

        foreach (var (floor, misfit) in floors.Zip(Misfits(readings, floors)))
        {
            var score = Math.Log(misfit + ScoreFloor) + QuietPenalty * Math.Max(0, top - loudest.GetValueOrDefault(floor, top) - QuietMargin);
            _scores[floor] = _scores.TryGetValue(floor, out var old) ? old + blend * (score - old) : score;
        }

        var best = floors.MinBy(f => _scores[f]);
        if (Selected == null || _scores[Selected] - _scores[best!] > SwitchLead) Selected = best;
        return Selected;
    }

    /// <summary>How badly each floor explains the ranges; lower is better.</summary>
    internal static double[] Misfits(DeviceToNode[] readings, Floor[] floors)
    {
        var at = readings.Select(r => r.Node!.Location).ToArray();
        var range = readings.Select(r => Math.Log(Math.Max(MinRange, r.Distance))).ToArray();
        var weight = range.Select(l => Math.Exp(-2 * l)).ToArray();
        var total = weight.Sum();
        var planes = floors.Select(f => f.Bounds![0].Z).Distinct().ToArray();
        var groups = Enumerable.Range(0, at.Length)
            .GroupBy(i => SpatialUtils.FindFloorsAt(at[i].Z, floors).First())
            .Select(g => g.ToArray()).ToArray();
        // Compare the same number of receivers on each floor, or the floor with more always looks nearer.
        var nearest = Math.Min(2, groups.Min(g => g.Length));
        double[] Nearness(double[] logRange) => groups.Select(g => g.Select(i => logRange[i]).Order().Take(nearest).Average()).ToArray();
        var heard = Nearness(range);

        var xs = Grid(at.Select(p => p.X).Concat(floors.SelectMany(f => f.Bounds!.Select(b => b.X))));
        var ys = Grid(at.Select(p => p.Y).Concat(floors.SelectMany(f => f.Bounds!.Select(b => b.Y))));

        return floors.Select(floor =>
        {
            var z = TypicalHeight(floor);
            var maxLoss = at.Select(p => SlabLoss * planes.Count(b => b > Math.Min(p.Z, z) && b <= Math.Max(p.Z, z))).ToArray();
            var rooms = floor.Rooms.Values.Select(r => r.Polygon).OfType<Polygon2D>().ToArray();
            double bestSpread = double.PositiveInfinity;
            double[] expected = new double[at.Length], bestExpected = expected;
            foreach (var x in xs)
            foreach (var y in ys)
            {
                // Typical scale if every link lost half the maximum; each link's loss is then judged against it.
                double sum = 0, squares = 0, typical = 0;
                for (var i = 0; i < at.Length; i++)
                {
                    double dx = x - at[i].X, dy = y - at[i].Y, dz = z - at[i].Z;
                    expected[i] = 0.5 * Math.Log(dx * dx + dy * dy + dz * dz + 0.05);
                    typical += weight[i] * (range[i] - expected[i] - maxLoss[i] / 2) / total;
                }
                for (var i = 0; i < at.Length; i++)
                {
                    // A great room or stairwell has no floor in the way, so the loss may be anything up to the maximum.
                    expected[i] += Math.Clamp(range[i] - expected[i] - typical, 0, maxLoss[i]);
                    var error = range[i] - expected[i];
                    sum += weight[i] * error;
                    squares += weight[i] * error * error;
                }
                // Subtracting the mean error is what leaves the tag's overall scale (nearly) free.
                var scale = sum / total;
                var spread = squares / total - scale * scale + ScalePrior * scale * scale;
                if (spread < bestSpread && !OnMap(floor, rooms, new Point2D(x, y))) spread += OffMapPenalty;
                if (spread >= bestSpread) continue;
                bestSpread = spread;
                bestExpected = (double[])expected.Clone();
            }
            var gaps = Nearness(bestExpected).Zip(heard, (e, h) => h - e).ToArray();
            var mean = gaps.Average();
            return Math.Max(0, bestSpread) + gaps.Sum(g => (g - mean) * (g - mean));
        }).ToArray();
    }

    private static bool OnMap(Floor floor, Polygon2D[] rooms, Point2D p)
    {
        if (rooms.Length > 0) return rooms.Any(r => r.EnclosesPoint(p));
        var b = floor.Bounds!;
        return p.X >= b[0].X && p.X <= b[1].X && p.Y >= b[0].Y && p.Y <= b[1].Y;
    }

    private static double[] Grid(IEnumerable<double> extent)
    {
        var values = extent.ToArray();
        double min = values.Min(), max = values.Max();
        // ponytail: about 1.5 m cells, at most 24 per axis; a coarse grid is enough to rank floors.
        var steps = Math.Clamp((int)Math.Ceiling((max - min) / 1.5), 1, 24);
        return Enumerable.Range(0, steps + 1).Select(i => min + (max - min) * i / steps).ToArray();
    }
}
