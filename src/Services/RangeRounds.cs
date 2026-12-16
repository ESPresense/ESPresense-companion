using System.Runtime.CompilerServices;
using ESPresense.Models;

namespace ESPresense.Services;

/// <summary>Per-device monotonic deadlines for live MultiFloor updates. See specs/fusion.md.</summary>
internal sealed class RangeRounds
{
    private sealed record Coverage(long Released, HashSet<string> Receivers);
    private sealed record Round(long Deadline, HashSet<string>? Expected)
    {
        public HashSet<string> Heard { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Ready(long now) => now >= Deadline || Expected is { Count: > 0 } && Heard.IsSupersetOf(Expected);
    }

    private readonly ConditionalWeakTable<Device, Coverage> _previous = new();
    private readonly Dictionary<Device, Round> _pending = new();

    public void Receive(DeviceToNode reading, long now)
    {
        var device = reading.Device;
        lock (_pending)
        {
            if (!_pending.TryGetValue(device, out var round))
            {
                _previous.TryGetValue(device, out var prior);
                if (prior != null && now - prior.Released >= device.Timeout.TotalMilliseconds) prior = null;
                long deadline = Math.Min((prior?.Released ?? now) + 5000, now + (long)device.Timeout.TotalMilliseconds / 2);
                round = new Round(deadline, prior?.Receivers);
                _pending[device] = round;
            }
            if (reading.Node.HasLocation && reading.Distance is >= 0 and < double.PositiveInfinity)
                round.Heard.Add(reading.Node.Id);
        }
    }

    public bool ShouldWait(Device device, long now)
    {
        lock (_pending)
        {
            if (!_pending.TryGetValue(device, out var round)) return false;
            if (device.Track && !device.IsAnchored && !round.Ready(now)) return true;
            _pending.Remove(device);
            _previous.Remove(device);
            if (device.Track && !device.IsAnchored)
                _previous.Add(device, new Coverage(now, round.Heard));
            return false;
        }
    }

    public void WakeDue(State state, DirtyDeviceSet work, long now)
    {
        lock (_pending)
        {
            foreach (var (device, round) in _pending)
            {
                if (!round.Ready(now)) continue;
                if (state.Devices.TryGetValue(device.Id, out var current) && current == device)
                    work.Mark(device.Id);
                else
                    _pending.Remove(device);
            }
        }
    }
}
