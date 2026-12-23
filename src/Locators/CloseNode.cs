using ESPresense.Extensions;
using ESPresense.Models;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>The node a device is right beside, and the room that puts it in.</summary>
public sealed record CloseNode(Node Node, Room Room)
{
    internal const double MinLeadDb = 10;
    internal const double MaxDistance = 2.5;
    internal const double WallTolerance = 0.1;

    /// <summary>Null unless one node clearly settles the room. Rules and rationale: specs/fusion.md.</summary>
    public static CloseNode? Find(Device device, IEnumerable<Floor> floors)
    {
        var loudest = device.CurrentReadings().OrderByDescending(r => r.Rssi).Take(2).ToArray();
        if (loudest.Length < 2) return null;

        var (first, second) = (loudest[0], loudest[1]);
        if (!(first.Rssi - second.Rssi >= MinLeadDb) || !(first.Distance <= MaxDistance)) return null;
        if (first.Node is not { HasLocation: true } node) return null;

        var at = node.Location.ToPoint2D();
        var rooms = floors
            .Where(f => f.Contained(node.Location.Z)) // not the nearest floor: a basement node is not on the first floor
            .SelectMany(f => f.Rooms.Values)
            .Where(r => Touches(r, at))
            .Take(2)
            .ToArray();
        return rooms.Length == 1 ? new CloseNode(node, rooms[0]) : null;
    }

    private static bool Touches(Room room, Point2D at) =>
        room.Polygon is { } polygon &&
        (polygon.EnclosesPoint(at) || polygon.Edges.Any(e => e.ClosestPointTo(at).DistanceTo(at) <= WallTolerance));
}
