using ESPresense.Models;

namespace ESPresense.Locators;

/// <summary>Where a device is reported to be. A null <see cref="Room"/> means between rooms on <see cref="Floor"/>.</summary>
public sealed record ReportedPlace(Room? Room, Floor? Floor);

/// <summary>Keeps the reported place until the device has been out of it for a while. Rules and rationale: specs/fusion.md.</summary>
public static class RoomHold
{
    internal static readonly TimeSpan LeaveAfter = TimeSpan.FromSeconds(10);

    /// <summary>Sets <see cref="Device.Reported"/> from the best scenario and close node as of <paramref name="now"/>.</summary>
    public static void Update(Device device, Scenario best, DateTime now)
    {
        var place = device.CloseNode is { } close
            ? new ReportedPlace(close.Room, close.Room.Floor)
            : new ReportedPlace(best.Room, best.Floor);

        if (device.Reported is { } held && device.CloseNode == null && !Same(held, place))
        {
            device.OutsideSince ??= now;
            if (now - device.OutsideSince < LeaveAfter) return;
        }

        device.Reported = place;
        device.OutsideSince = null;
    }

    /// <summary>True once the wait is over, so the change can be reported without another reading.</summary>
    internal static bool IsDue(Device device, DateTime now) =>
        device.OutsideSince is { } since && now - since >= LeaveAfter;

    public static void Clear(Device device)
    {
        device.Reported = null;
        device.OutsideSince = null;
    }

    // By id: a config reload replaces the objects.
    private static bool Same(ReportedPlace a, ReportedPlace b) =>
        a.Floor?.Id == b.Floor?.Id && a.Room?.Id == b.Room?.Id && a.Room?.Name == b.Room?.Name;
}
