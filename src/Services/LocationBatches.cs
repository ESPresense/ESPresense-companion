using ESPresense.Models;

namespace ESPresense.Services;

/// <summary>Fixed ingress windows, ordered by their first arrival. The tracker owns one instance.</summary>
internal sealed class LocationBatches(TimeProvider clock)
{
    private sealed record Window(Device Device, long Start)
    {
        public long LastArrival { get; set; } = Start;
        public Dictionary<string, DeviceToNode> Receivers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _gate = new();
    private readonly Dictionary<Device, Window> _open = new();
    private readonly Queue<Window> _deadlines = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Device, Queue<Window>> _ready = new();
    internal static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(100);

    public void Add(Device device, DeviceToNode reading, Action<string> notify)
    {
        lock (_gate)
        {
            long now = clock.GetTimestamp();
            CloseDue(now, notify);
            if (!_open.TryGetValue(device, out var window))
            {
                _open[device] = window = new(device, now);
                _deadlines.Enqueue(window);
            }
            window.LastArrival = now;
            window.Receivers[reading.Node.Id] = reading;
        }
    }

    public void Flush(Action<string> notify)
    {
        lock (_gate) CloseDue(clock.GetTimestamp(), notify);
    }

    private void CloseDue(long now, Action<string> notify)
    {
        while (_deadlines.TryPeek(out var window) && clock.GetElapsedTime(window.Start, now) >= Duration)
        {
            _deadlines.Dequeue();
            var device = window.Device;
            _open.Remove(device);
            var queue = _ready.GetOrCreateValue(device);
            // During lease loss, retain at most the live tracking horizon per device.
            while (queue.TryPeek(out var old) && clock.GetElapsedTime(old.LastArrival, now) >= device.Timeout)
                queue.Dequeue();
            queue.Enqueue(window);
            notify(device.Id);
        }
    }

    public bool HasReady(Device device)
    {
        lock (_gate) return _ready.TryGetValue(device, out _);
    }

    public DeviceToNode[]? TakeCurrent(Device device)
    {
        lock (_gate)
        {
            if (!_ready.TryGetValue(device, out var queue)) return null;
            var window = queue.Dequeue();
            if (queue.Count == 0) _ready.Remove(device);
            return window.Receivers.Values.Where(r => r.Current).ToArray();
        }
    }
}
