using ESPresense.Extensions;
using ESPresense.Models;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Locators;

/// <summary>The node a device is right beside, and the room that puts it in. Rules and rationale: specs/fusion.md.</summary>
public sealed record CloseNode(Node Node, Room Room)
{
    internal const double EnterLeadDb = 10;
    internal const double LeaveLeadDb = 7;
    internal const double MaxDropDb = 10; // below the strength at 1 m
    internal const double WallTolerance = 0.1;
    internal static readonly TimeSpan EnterAfter = TimeSpan.FromSeconds(5);

    /// <summary>Sets <see cref="Device.CloseNode"/> from the readings as of <paramref name="now"/>.</summary>
    public static void Update(Device device, IEnumerable<Floor> floors, DateTime now)
    {
        var (found, lead) = Find(device, floors);
        if (found != null && found.Node == device.CloseNode?.Node && lead >= LeaveLeadDb)
        {
            device.CloseNode = found;
            return;
        }

        device.CloseNode = null;
        if (found == null || !(lead >= EnterLeadDb))
        {
            device.LeadingNode = null;
            return;
        }

        if (device.LeadingNode is not { } leading || leading.Node != found.Node)
            device.LeadingNode = leading = (found.Node, now);
        if (now - leading.Since >= EnterAfter) device.CloseNode = found;
    }

    public static void Clear(Device device)
    {
        device.CloseNode = null;
        device.LeadingNode = null;
    }

    private static (CloseNode? Node, double Lead) Find(Device device, IEnumerable<Floor> floors)
    {
        var loudest = device.CurrentReadings().OrderByDescending(Received).Take(2).ToArray();
        if (loudest.Length < 2) return default;

        var (first, lead) = (loudest[0], Received(loudest[0]) - Received(loudest[1]));
        if (!(lead >= LeaveLeadDb) || !(Received(first) >= first.RefRssi - MaxDropDb)) return default;
        if (first.Node is not { HasLocation: true } node) return default;

        var at = node.Location.ToPoint2D();
        var rooms = floors
            .Where(f => f.Contained(node.Location.Z)) // not the nearest floor: a basement node is not on the first floor
            .SelectMany(f => f.Rooms.Values)
            .Where(r => Touches(r, at))
            .Take(2)
            .ToArray();
        return rooms.Length == 1 ? (new CloseNode(node, rooms[0]), lead) : default;
    }

    // Before the receiver offset, so calibration cannot decide which node is loudest.
    private static double Received(DeviceToNode reading) => reading.Rssi - (reading.RssiRxOffset ?? 0);

    private static bool Touches(Room room, Point2D at) =>
        room.Polygon is { } polygon &&
        (polygon.EnclosesPoint(at) || polygon.Edges.Any(e => e.ClosestPointTo(at).DistanceTo(at) <= WallTolerance));
}
