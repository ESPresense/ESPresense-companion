using ESPresense.Locators;
using ESPresense.Models;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Companion.Tests.Locators;

/// <summary>Floor selection from specs/fusion.md, on generated houses with known truth.</summary>
[TestFixture]
public class FloorSelectorTests
{
    private static readonly Config Config = new();
    private static readonly DateTime Start = DateTime.UnixEpoch;
    private static readonly Device Device = new("d", null, TimeSpan.FromSeconds(30));

    private static Floor MakeFloor(string id, double bottom, double top, double width = 12, double depth = 10, params ConfigRoom[] rooms)
    {
        var floor = new Floor();
        floor.Update(Config, new ConfigFloor { Id = id, Name = id, Bounds = [[0, 0, bottom], [width, depth, top]], Rooms = rooms });
        return floor;
    }

    private static ConfigRoom Room(string name, double x0, double y0, double x1, double y1) =>
        new() { Name = name, Points = [[x0, y0], [x1, y0], [x1, y1], [x0, y1]] };

    private static Node MakeNode(string id, Point3D at, Floor[] floors)
    {
        var node = new Node(id, NodeSourceType.Config);
        node.Update(Config, new ConfigNode { Id = id, Point = [at.X, at.Y, at.Z] }, floors);
        return node;
    }

    private static DeviceToNode Reading(Node node, double distance, double seconds) =>
        new(Device, node) { Distance = Math.Max(0.1, distance), Rssi = -65 - 30 * Math.Log10(Math.Max(0.1, distance)), LastHit = Start.AddSeconds(seconds) };

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    /// <summary>
    /// Random houses: the device stays at one spot for five minutes, then moves to a spot on another floor.
    /// Each link has its own lasting wall loss, the tag's power is wrong, and receivers report at random.
    /// </summary>
    [TestCase(new[] { 4, 4 }, 0.12)]
    [TestCase(new[] { 6, 2 }, 0.20)]
    [TestCase(new[] { 2, 6 }, 0.20)]
    [TestCase(new[] { 7, 1 }, 0.25)]
    [TestCase(new[] { 2, 2 }, 0.25)]
    [TestCase(new[] { 3, 3, 3 }, 0.15)]
    public void GeneratedHouses_RightFloor_FewFlips_AndFollowsRealChanges(int[] receivers, double maxWrong)
    {
        const int houses = 40, passes = 150;
        int wrong = 0, total = 0, changes = 0, missed = 0;
        for (var h = 0; h < houses; h++)
        {
            var r = new Random(h);
            double width = 8 + 10 * r.NextDouble(), depth = 7 + 8 * r.NextDouble(), power = 5 * Gauss(r);
            var floors = receivers.Select((_, i) => MakeFloor($"f{i}", 3 * i, 3 * i + 3, width, depth)).ToArray();
            var nodes = receivers.SelectMany((count, f) => Enumerable.Range(0, count).Select(i =>
                (Floor: f, Node: MakeNode($"n{f}{i}", new Point3D(r.NextDouble() * width, r.NextDouble() * depth, 3 * f + 0.2 + 1.8 * r.NextDouble()), floors)))).ToArray();
            var from = r.Next(floors.Length);
            var to = (from + 1 + r.Next(floors.Length - 1)) % floors.Length;
            var selector = new FloorSelector();
            var heard = new DeviceToNode?[nodes.Length];
            Floor? previous = null;
            foreach (var (on, leg) in new[] { (from, 0), (to, 1) })
            {
                var at = new Point3D(r.NextDouble() * width, r.NextDouble() * depth, 3 * on + 0.1 + 1.7 * r.NextDouble());
                var walls = nodes.Select(_ => Math.Abs(5 * Gauss(r))).ToArray();
                for (var pass = 0; pass < passes; pass++)
                {
                    var now = 2.0 * (leg * passes + pass);
                    for (var i = 0; i < nodes.Length; i++)
                    {
                        if (now > 0 && r.NextDouble() > 0.4) continue;
                        var distance = nodes[i].Node.Location.DistanceTo(at);
                        var loss = 30 * Math.Log10(Math.Max(0.2, distance)) + 6 * Math.Abs(nodes[i].Floor - on) + walls[i] + power + 2 * Gauss(r);
                        heard[i] = Reading(nodes[i].Node, Math.Pow(10, loss / 30), now);
                    }
                    var selected = selector.Update(heard.OfType<DeviceToNode>().ToArray(), floors, nodes.Select(n => n.Node));
                    if (previous != null && selected != previous) changes++;
                    previous = selected;
                    total++;
                    if (selected != floors[on]) wrong++;
                }
            }
            if (previous != floors[to]) missed++;
        }

        TestContext.Out.WriteLine($"wrong {100.0 * wrong / total:F1}%, {changes} changes for {houses} real ones, {missed} missed");
        Assert.That((double)wrong / total, Is.LessThan(maxWrong));
        Assert.That(changes, Is.LessThan(houses * 3));
        Assert.That(missed, Is.LessThanOrEqualTo(houses / 5));
    }

    private static (Floor[] Floors, Node[] Nodes) TwoFloors(params ConfigRoom[] upstairsRooms)
    {
        var floors = new[] { MakeFloor("ground", 0, 3), MakeFloor("upstairs", 3, 6, rooms: upstairsRooms) };
        Point3D[] at = [new(1, 1, 1), new(11, 1, 0.5), new(11, 9, 1), new(1, 9, 0.5), new(2, 2, 4), new(10, 2, 3.5), new(6, 9, 4)];
        return (floors, at.Select((p, i) => MakeNode($"n{i}", p, floors)).ToArray());
    }

    private static DeviceToNode[] Heard(Node[] nodes, Point3D at, double seconds, double scale = 1) => nodes
        .Select(n => Reading(n, scale * n.Location.DistanceTo(at) * ((n.Location.Z > 3) != (at.Z > 3) ? 1.5 : 1), seconds)).ToArray();

    [Test]
    public void WrongTagPower_DoesNotChangeTheFloor([Values(0.4, 1, 2.5)] double scale, [Values(1, 4)] double height)
    {
        var (floors, nodes) = TwoFloors();

        var selected = new FloorSelector().Update(Heard(nodes, new Point3D(4, 5, height), 0, scale), floors, nodes);

        Assert.That(selected, Is.SameAs(height < 3 ? floors[0] : floors[1]));
    }

    [Test]
    public void BriefBadReadings_KeepTheFloor_ButStairsAreFollowed()
    {
        var (floors, nodes) = TwoFloors();
        var selector = new FloorSelector();
        Point3D down = new(4, 5, 1), up = new(4, 5, 4);
        double t = 0;
        for (; t < 60; t += 2) selector.Update(Heard(nodes, down, t), floors, nodes);

        Assert.That(selector.Update(Heard(nodes, up, t), floors, nodes), Is.SameAs(floors[0]), "one bad round");
        for (t += 2; t < 90; t += 2) Assert.That(selector.Update(Heard(nodes, down, t), floors, nodes), Is.SameAs(floors[0]));

        var climbed = t;
        while (selector.Update(Heard(nodes, up, t), floors, nodes) != floors[1] && t < climbed + 120) t += 2;
        Assert.That(t - climbed, Is.InRange(1, 30));
    }

    [Test]
    public void RepeatingTheSameReadings_AddsNoEvidence()
    {
        var (floors, nodes) = TwoFloors();
        var selector = new FloorSelector();
        for (var t = 0; t < 60; t += 2) selector.Update(Heard(nodes, new Point3D(4, 5, 1), t), floors, nodes);

        var bad = Heard(nodes, new Point3D(4, 5, 4), 60);
        for (var i = 0; i < 100; i++) Assert.That(selector.Update(bad, floors, nodes), Is.SameAs(floors[0]));
    }

    [Test]
    public void UndrawnSpot_CountsAgainstAFloor_WithoutRulingItOut()
    {
        // Upstairs covers only x < 5; the rest is open to the foyer below.
        var (floors, nodes) = TwoFloors(Room("Bedroom", 0, 0, 5, 10));
        // Every link equally ambiguous: no loss through the open foyer, device midway up.
        DeviceToNode[] Ambiguous(Point3D at) => nodes.Select(n => Reading(n, n.Location.DistanceTo(at), 0)).ToArray();

        var overFoyer = FloorSelector.Misfits(Ambiguous(new Point3D(9, 6, 2.6)), floors);
        Assert.That(overFoyer[0], Is.LessThan(overFoyer[1]));

        Assert.That(new FloorSelector().Update(Heard(nodes, new Point3D(8, 5, 4), 0), floors, nodes), Is.SameAs(floors[1]),
            "clear evidence still wins in an undrawn part of the floor");
    }

    /// <summary>
    /// A two-storey great room fills the house below y = 5, with bedrooms over the rest. Nothing separates the
    /// two walkway receivers from the sofa, while bodies and walls weaken the other links by a lasting random amount.
    /// This stays hard from a single round: requiring the full floor loss gets 60% of the downstairs spots wrong.
    /// </summary>
    [TestCase(false, 0.4)]
    [TestCase(true, 0.05)]
    public void GreatRoom_WalkwayReceiversInPlainView(bool upstairs, double maxWrong)
    {
        const int trials = 200;
        var wrong = 0;
        for (var trial = 0; trial < trials; trial++)
        {
            var r = new Random(trial);
            var floors = new[] { MakeFloor("ground", 0, 3), MakeFloor("upstairs", 3, 6, rooms: Room("Bedrooms", 0, 5, 12, 10)) };
            Point3D[] at = [new(0.5, 0.5, 0.4), new(11, 1, 1), new(6, 9, 1), new(3, 4.9, 3.4), new(8, 4.9, 3.4), new(1, 9, 4), new(11, 9, 3.6)];
            var nodes = at.Select((p, i) => MakeNode($"n{i}", p, floors)).ToArray();
            var device = upstairs
                ? new Point3D(1 + 10 * r.NextDouble(), 6 + 3 * r.NextDouble(), 4)
                : new Point3D(2 + 6 * r.NextDouble(), 2 + 2.5 * r.NextDouble(), 1);
            var power = Math.Exp(0.4 * Gauss(r));
            var readings = nodes.Select((n, i) =>
            {
                var inView = i is 3 or 4 && !upstairs;
                var slab = n.Location.Z > 3 != upstairs && !inView ? 1.6 : 1;
                var shadow = inView ? 1 : Math.Exp(Math.Abs(0.4 * Gauss(r)));
                return Reading(n, power * slab * shadow * n.Location.DistanceTo(device), 0);
            }).ToArray();
            if (new FloorSelector().Update(readings, floors, nodes) != floors[upstairs ? 1 : 0]) wrong++;
        }

        TestContext.Out.WriteLine($"wrong {wrong} of {trials}");
        Assert.That((double)wrong / trials, Is.LessThan(maxWrong));
    }

    /// <summary>A basement with one node at its far end, drawn without rooms, must not claim a device upstairs of it.</summary>
    private static (Floor[] Floors, Node[] Nodes) WithBasement()
    {
        var floors = new[] { MakeFloor("basement", -2.6, 0, 17, 18), MakeFloor("ground", 0, 3, 17, 18), MakeFloor("upstairs", 3, 6, 17, 18) };
        Point3D[] at = [new(16, 12, -0.5), new(0.5, 0.5, 0.4), new(8, 1, 0.4), new(9, 7, 1), new(1, 5, 1.5), new(16, 11, 0.4), new(3, 10, 3.4), new(5, 8, 3.4), new(7, 13, 3.6)];
        return (floors, at.Select((p, i) => MakeNode($"n{i}", p, floors)).ToArray());
    }

    [Test]
    public void AFloorWhoseNodesDoNotHearTheDevice_IsNotChosen()
    {
        var (floors, nodes) = WithBasement();
        // Long, slab-like ranges that fit the basement best; the basement node does not hear the device.
        DeviceToNode[] readings = nodes.Skip(1).Select(n => Reading(n, 1.6 * n.Location.DistanceTo(new Point3D(1, 1.5, -1)), 0)).ToArray();

        Assert.That(new FloorSelector().Update(readings, floors, nodes.Skip(1)), Is.SameAs(floors[0]), "ranges alone, when the basement node is silent");
        Assert.That(new FloorSelector().Update(readings, floors, nodes), Is.Not.SameAs(floors[0]), "a working basement node should have heard it");
    }

    [Test]
    public void BesideTheOnlyNodeOnAFloor_ThatFloorIsChosen_WhateverTheReceiverOffset([Values(-20, 0, 20)] double offset)
    {
        var (floors, nodes) = WithBasement();
        var at = new Point3D(14, 11, -1.5);
        var readings = nodes.Select(n => Reading(n, n.Location.DistanceTo(at) * (n.Location.Z > 0 ? 1.6 : 1), 0)).ToArray();
        readings[0].Rssi += offset;
        readings[0].RssiRxOffset = offset;

        Assert.That(new FloorSelector().Update(readings, floors, nodes), Is.SameAs(floors[0]));
    }

    [Test]
    public void ConfigReload_DropsAFloorThatNoLongerExists()
    {
        var (floors, nodes) = TwoFloors();
        var selector = new FloorSelector();
        var readings = Heard(nodes, new Point3D(4, 5, 4), 0);
        Assert.That(selector.Update(readings, floors, nodes), Is.SameAs(floors[1]));

        Assert.That(selector.Update(readings, floors[..1], nodes), Is.SameAs(floors[0]));
        Assert.That(selector.Update(readings, [], nodes), Is.Null);
    }
}
