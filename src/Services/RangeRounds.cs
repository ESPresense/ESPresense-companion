using ESPresense.Models;

namespace ESPresense.Services;

/// <summary>Per-device monotonic deadlines for live MultiFloor updates. See specs/fusion.md.</summary>
internal sealed class RangeRounds
{
    private sealed record Round(long Deadline, Node? WaitingFor);
    private readonly Dictionary<Device, Round> _pending = new();

    public void Receive(Device device, Node sender, long now, DateTime received)
    {
        lock (_pending)
        {
            if (!_pending.TryGetValue(device, out var round))
            {
                var nearest = device.Nodes.Values.Select(n => n.Snapshot())
                    .Where(r => r.Distance is >= 0 and <= 1 && r.LastHit <= received
                        && received - r.LastHit <= TimeSpan.FromSeconds(6) && received - r.LastHit < device.Timeout)
                    .MinBy(r => r.Distance);
                round = new Round(now + Math.Min(5000, (long)device.Timeout.TotalMilliseconds / 2), nearest?.Node);
            }
            if (round.WaitingFor == null || round.WaitingFor == sender)
                round = new Round(Math.Min(round.Deadline, now + 1000), null);
            _pending[device] = round;
        }
    }

    public bool ShouldWait(Device device, long now)
    {
        lock (_pending)
        {
            if (!_pending.TryGetValue(device, out var round)) return false;
            if (device.Track && !device.IsAnchored && now < round.Deadline) return true;
            _pending.Remove(device);
            return false;
        }
    }

    public void WakeDue(State state, DirtyDeviceSet work, long now)
    {
        lock (_pending)
        {
            foreach (var (device, round) in _pending)
            {
                if (round.Deadline > now) continue;
                if (state.Devices.TryGetValue(device.Id, out var current) && current == device)
                    work.Mark(device.Id);
                else
                    _pending.Remove(device);
            }
        }
    }
}
