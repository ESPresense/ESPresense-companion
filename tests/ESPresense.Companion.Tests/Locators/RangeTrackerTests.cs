using ESPresense.Locators;
using ESPresense.Models;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Companion.Tests.Locators;

[TestFixture]
public class RangeTrackerTests
{
    private readonly DateTime _start = DateTime.UnixEpoch;
    private readonly Point3D _down = new(2, 2, 1);
    private readonly Point3D _up = new(2, 2, 4);
    private readonly Config _config = new();
    private readonly Device _device = new("test", null, TimeSpan.FromSeconds(30));
    private readonly Floor[] _floors = [new(), new()];
    private readonly Node[] _nodes = new Node[8];

    [OneTimeSetUp]
    public void Setup()
    {
        for (int i = 0; i < 2; i++)
            _floors[i].Update(_config, new ConfigFloor
            {
                Id = $"f{i}", Name = $"floor{i}", Bounds = [[0, 0, i * 3], [8, 8, i * 3 + 3]]
            });
        for (int i = 0; i < 8; i++)
        {
            _nodes[i] = new Node($"n{i}", NodeSourceType.Config);
            _nodes[i].Update(_config, new ConfigNode
            {
                Point = [i % 2 * 6, (i / 2 % 2) * 6, (i / 4) * 3 + 0.5]
            }, _floors);
        }
    }

    private DeviceToNode[] Scan(Point3D p, int second, int count = 8) =>
        _nodes.Take(count).Select(n => new DeviceToNode(_device, n)
        {
            Distance = n.Location.DistanceTo(p), LastHit = _start.AddSeconds(second)
        }).ToArray();

    private RangeTracker Start() => new(_down, _floors, Scan(_down, 0), _config.Filtering);

    [Test]
    public void RetainedPassesProjectUncertaintyWithoutChangingNextUpdate()
    {
        var track = Start();
        var reference = Start();
        var initial = track.HorizontalCovariance;
        var confidence = track.Confidence;
        var scan = Scan(_down, 0);
        track.Update(scan, _start.AddSeconds(5));
        Assert.That(track.HorizontalCovariance.Xy, Is.EqualTo(initial.Xy));
        Assert.That(track.Update(scan, _start.AddSeconds(10)), Is.False);
        var projected = track.HorizontalCovariance;
        Assert.That(projected.Xx, Is.GreaterThan(initial.Xx));
        Assert.That(projected.Yy, Is.GreaterThan(initial.Yy));
        var xy = scan.Sum(r =>
        {
            var delta = _down - r.Node.Location;
            return delta.X * delta.Y / (delta.Length * delta.Length);
        }) / scan.Length;
        Assert.That(projected.Xy, Is.EqualTo(initial.Xy + xy * (1 - Math.Exp(-2.5))).Within(1e-10));
        Assert.That(track.Confidence, Is.LessThan(confidence));
        Assert.That(track.LastHit, Is.EqualTo(_start));
        Assert.That(track.Applied, Is.Empty);
        var fresh = Scan(new Point3D(3, 3, 1), 11, 1);
        track.Update(fresh, _start.AddSeconds(11));
        reference.Update(fresh, _start.AddSeconds(11));
        Assert.That(track.Position, Is.EqualTo(reference.Position));
        Assert.That(track.HorizontalCovariance, Is.EqualTo(reference.HorizontalCovariance));
    }

    [Test]
    public void MissingRangeFadesOnlyAlongItsDirectionAfterFiveSeconds()
    {
        var p = new Point3D(3, 0, 0.5);
        var track = new RangeTracker(p, [], Scan(p, 0, 1), _config.Filtering);
        var scan = Scan(p, 1, 1);
        track.Update(scan, _start.AddSeconds(1));
        var initial = track.HorizontalCovariance;
        double drift = Math.Pow(_config.Filtering.MaxVelocity, 2) + _config.Filtering.ProcessNoise;
        double noise = _config.Filtering.MeasurementNoise + Math.Pow(0.18 * 3, 2);
        double gain = (1 + drift) / (1 + drift + noise);
        foreach (int age in new[] { 4, 5, 6, 7, 10 })
        {
            Assert.That(track.Update(scan, _start.AddSeconds(1 + age)), Is.False);
            var lost = 1 - Math.Exp(-Math.Max(0, age - 5) / 2.0);
            var covariance = track.HorizontalCovariance;
            Assert.That(covariance.Xx, Is.EqualTo(initial.Xx + age * drift + lost * gain * gain * noise).Within(1e-9));
            Assert.That(covariance.Yy, Is.EqualTo(initial.Yy + age * drift).Within(1e-9));
            Assert.That(track.Position, Is.EqualTo(p));
            Assert.That(track.Applied, Is.Empty);
        }
    }

    [Test]
    public void Reload_UsesNewNoiseWithoutReapplyingOldRanges()
    {
        var track = Start();
        var reference = Start();
        var scan = Scan(new Point3D(3, 3, 1), 1, 1);
        track.Reload(_floors, new ConfigFiltering { MeasurementNoise = 100 });
        Assert.That(track.Update(Scan(_down, 0), _start), Is.False);
        reference.Update(scan, _start.AddSeconds(1));
        track.Update(scan, _start.AddSeconds(1));
        Assert.That(track.Position.DistanceTo(_down), Is.LessThan(reference.Position.DistanceTo(_down) / 10));
    }

    [Test]
    public void Reload_NewFloorCanWinWithoutWaitingForTimeout()
    {
        var track = new RangeTracker(_down, [_floors[0]], Scan(_down, 0), _config.Filtering);
        track.Reload(_floors, _config.Filtering);
        for (int i = 1; i <= 20; i++)
            track.Update(Scan(_up, i), _start.AddSeconds(i));
        Assert.That(track.Floor, Is.SameAs(_floors[1]));
        track.Reload([_floors[0]], _config.Filtering);
        Assert.That(track.Floor, Is.SameAs(_floors[0]));
        Assert.That(_floors[0].Contained(track.Position.Z), Is.True);
    }

    [Test]
    public void RepeatedAndOutOfOrderRangesHaveNoWeight()
    {
        var track = Start();
        var scan = Scan(_down, 1, 3);
        track.Update(scan, _start.AddSeconds(1));
        Assert.That(track.Update(scan, _start.AddSeconds(2)), Is.False);
        var variance = track.Variance;
        Assert.That(track.Update(Scan(_up, 0), _start.AddSeconds(2)), Is.False);
        Assert.That(track.Variance, Is.EqualTo(variance));
        Assert.That(track.Position, Is.EqualTo(_down));
    }

    [Test]
    public void UncertainAndOldMeasurementsPullLess()
    {
        double Pull(double variance, int latency)
        {
            var track = Start();
            var scan = Scan(new Point3D(3, 3, 1), 1, 1);
            scan[0].DistVar = variance;
            track.Update(scan, _start.AddSeconds(1 + latency));
            return track.Position.DistanceTo(_down);
        }
        Assert.That(Pull(20, 0), Is.LessThan(Pull(0, 0) / 3));
        Assert.That(Pull(0, 10), Is.LessThan(Pull(0, 0) / 3));
    }

    [Test]
    public void NoisyDropoutAndRecoveryStayLocal()
    {
        var track = Start();
        var random = new Random(42);
        double peak = 0;
        for (int i = 1; i <= 120; i++)
        {
            var scan = Scan(_down, i, i % 2 == 0 ? 4 : 3);
            foreach (var r in scan) r.Distance += (random.NextDouble() - 0.5) * 0.6;
            if (i == 41) scan[0].Distance += 30;
            track.Update(scan, _start.AddSeconds(i));
            Assert.That(track.Floor, Is.SameAs(_floors[0]));
            peak = Math.Max(peak, track.Position.DistanceTo(_down));
        }
        TestContext.Out.WriteLine($"Peak displacement: {peak:F3} m");
        Assert.That(peak, Is.LessThan(1));
    }

    [Test]
    public void OnlyCorroboratedRecentCloseRangesBoundSidewaysVariance()
    {
        var near = new Point3D(0.3, 0, 0.5);
        double Sideways(Point3D start, int interval, int age)
        {
            var track = new RangeTracker(start, _floors, Scan(start, 0), _config.Filtering);
            track.Update(Scan(near, interval, 1), _start.AddSeconds(interval + age));
            return track.HorizontalCovariance.Yy;
        }
        Assert.That(Sideways(near, 5, 0), Is.InRange(0.19, 0.20));
        Assert.That(Sideways(new Point3D(3, 0, 0.5), 5, 0), Is.GreaterThan(1));
        Assert.That(Sideways(near, 7, 0), Is.GreaterThan(1));
        Assert.That(Sideways(near, 5, 7), Is.GreaterThan(1));
    }

    [Test]
    public void ClosePairReleasesGraduallyWhenOnlyAPeerReports()
    {
        double Sideways(double age)
        {
            var near = new Point3D(0.3, 0, 0.5);
            var track = new RangeTracker(near, _floors, Scan(near, 0, 1), _config.Filtering);
            track.Update(Scan(near, 5, 1), _start.AddSeconds(5));
            var peer = Scan(near, 10)[1];
            var now = _start.AddSeconds(5 + age);
            peer.LastHit = now;
            track.Update([peer], now);
            return track.HorizontalCovariance.Yy;
        }
        Assert.That(Sideways(5.5), Is.GreaterThan(Sideways(5)).And.LessThan(Sideways(6)));
    }

    [Test]
    public void ClosePairConstrainsPeerOnlyPassUntilExpiryWithoutBeingReapplied()
    {
        var near = new Point3D(0.3, 0, 0.5);
        var track = new RangeTracker(near, _floors, Scan(near, 0, 1), _config.Filtering);
        track.Update(Scan(near, 5, 1), _start.AddSeconds(5));
        var bound = track.HorizontalCovariance.Yy;
        var peer = Scan(near, 7)[1];
        peer.Distance = 0.2;
        track.Update([peer], _start.AddSeconds(7));
        Assert.That(track.Applied.Single().Link, Is.SameAs(peer));
        Assert.That(track.HorizontalCovariance.Yy, Is.LessThanOrEqualTo(bound + 1e-9));
        track.Update([Scan(near, 12)[1]], _start.AddSeconds(12));
        Assert.That(track.HorizontalCovariance.Yy, Is.GreaterThan(1));
    }

    [Test]
    public void StableCloseRangeLimitsDriftWithoutBlockingDeparture()
    {
        var dock = new Point3D(0.3, 0, 0.5);
        var track = new RangeTracker(dock, _floors, Scan(dock, 0), _config.Filtering);
        double peak = 0;
        for (int i = 1; i <= 20; i++)
        {
            var scan = Scan(dock, i * 5);
            for (int j = 1; j < scan.Length; j++)
            {
                scan[j].Distance += i % 2 == 0 ? 3 : -3;
                scan[j].DistVar = 9;
            }
            track.Update(scan, _start.AddSeconds(i * 5));
            Assert.That(track.Applied, Has.Length.EqualTo(8));
            peak = Math.Max(peak, track.Position.DistanceTo(dock));
        }
        TestContext.Out.WriteLine($"Peak dock excursion: {peak:F3} m");
        Assert.That(peak, Is.LessThan(0.8));
        for (int i = 1; i <= 10; i++)
            track.Update(Scan(new Point3D(0.3 + i * 0.3, 0, 0.5), 100 + i), _start.AddSeconds(100 + i));
        Assert.That(track.Position.X, Is.GreaterThan(2.6));
    }

    [Test]
    public void ThreeReceiversFollowMotion()
    {
        var track = Start();
        for (int i = 1; i <= 15; i++)
            track.Update(Scan(new Point3D(2 + 0.2 * i, 2, 1), i, 3), _start.AddSeconds(i));
        double error = track.Position.DistanceTo(new Point3D(5, 2, 1));
        TestContext.Out.WriteLine($"Moving endpoint error: {error:F3} m");
        Assert.That(error, Is.LessThan(0.8));
    }

    [Test]
    public void ReloadedReceiversNeedRecentReportsToSupportAFloorChange()
    {
        var track = Start();
        DeviceToNode Upstairs(int id, int second)
        {
            var node = new Node($"up{id}", NodeSourceType.Config);
            node.Update(_config, new ConfigNode { Point = [2, 2, 4] }, _floors);
            return new DeviceToNode(_device, node) { Distance = 0.1, LastHit = _start.AddSeconds(second) };
        }

        for (int t = 1; t <= 15; t++)
            track.Update([Upstairs(1, t)], _start.AddSeconds(t));
        track.Reload(_floors, _config.Filtering);
        track.Update([Upstairs(2, 5), Upstairs(3, 5), Upstairs(1, 16)], _start.AddSeconds(16));
        Assert.That(track.Floor, Is.SameAs(_floors[0]));

        track.Update([Upstairs(2, 17), Upstairs(3, 17)], _start.AddSeconds(17));
        Assert.That(track.Floor, Is.SameAs(_floors[1]));
    }

    [Test]
    public void OneReceiverCannotSwitchFloorsEvenAfterRepeatedReports()
    {
        var track = Start();
        for (int i = 1; i <= 90; i++)
        {
            track.Update([Scan(_up, i)[4]], _start.AddSeconds(i));
            Assert.That(track.Floor, Is.SameAs(_floors[0]));
        }
    }

    [Test]
    public void ATrackInitializedUpstairsCanDescend()
    {
        var track = new RangeTracker(_up, _floors, Scan(_up, 0), _config.Filtering);
        for (int i = 1; i <= 25; i++)
        {
            var p = new Point3D(2, 2, Math.Max(1, 4 - 0.4 * i));
            track.Update(Scan(p, i), _start.AddSeconds(i));
        }
        Assert.That(track.Floor, Is.SameAs(_floors[0]));
        Assert.That(track.Position.DistanceTo(_down), Is.LessThan(0.6));
    }

    [Test]
    public void UnobservedDirectionsRetainUncertainty()
    {
        var track = Start();
        for (int i = 1; i <= 20; i++)
            track.Update(Scan(_down, i, 1), _start.AddSeconds(i));
        var (xx, xy, yy) = track.HorizontalCovariance;
        Assert.That(xx + yy - 2 * xy, Is.GreaterThan(5 * (xx + yy + 2 * xy)));
    }

    [Test]
    public void PersistentReceiverErrorsStillAllowAscentAndDescent()
    {
        var random = new Random(248);
        int misses = 0, falseSwitches = 0;
        for (int trial = 0; trial < 80; trial++)
        {
            var nodes = Enumerable.Range(0, 8).Select(i =>
            {
                var node = new Node($"n{i}", NodeSourceType.Config);
                node.Update(_config, new ConfigNode
                {
                    Point = [random.NextDouble() * 10, random.NextDouble() * 10, 3 * (i / 4) + 1]
                }, _floors);
                return node;
            }).ToArray();
            double x = 2 + random.NextDouble() * 6, y = 2 + random.NextDouble() * 6;
            int start = trial % 2;
            var from = new Point3D(x, y, 1 + 3 * start);
            var to = new Point3D(x, y, 4 - 3 * start);
            var bias = nodes.Select(_ => 0.8 + 0.4 * random.NextDouble()).ToArray();
            DeviceToNode[] Observe(Point3D position, int t) => nodes.Select((node, i) =>
                new DeviceToNode(_device, node)
                {
                    Distance = node.Location.DistanceTo(position) * bias[i] + 0.05 * random.NextDouble(),
                    LastHit = _start.AddSeconds(t)
                }).ToArray();

            var track = new RangeTracker(from, _floors, Observe(from, 0), _config.Filtering);
            for (int t = 5; t <= 150; t += 5)
            {
                track.Update(Observe(t <= 30 ? from : to, t), _start.AddSeconds(t));
                if (t <= 30 && track.Floor != _floors[start]) falseSwitches++;
            }
            if (track.Floor != _floors[1 - start]) misses++;
        }
        TestContext.WriteLine($"False floor samples: {falseSwitches}, missed changes: {misses}/80");
        Assert.That(falseSwitches, Is.Zero);
        Assert.That(misses, Is.LessThanOrEqualTo(8));
    }

    [Test]
    public void OneBadScanCannotSwitchFloorsButSustainedAscentCan()
    {
        var track = Start();
        int first = 0;
        for (int i = 1; i <= 35; i++)
        {
            track.Update(Scan(i == 5 || i >= 16 ? _up : _down, i), _start.AddSeconds(i));
            if (i < 16) Assert.That(track.Floor, Is.SameAs(_floors[0]));
            if (track.Floor == _floors[1] && first == 0) first = i;
        }
        TestContext.Out.WriteLine($"Floor switch delay: {first - 16} s");
        Assert.That(first, Is.InRange(18, 28));
        Assert.That(track.Floor, Is.SameAs(_floors[1]));
        Assert.That(track.Position.DistanceTo(_up), Is.LessThan(0.6));
    }
}
