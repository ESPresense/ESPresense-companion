namespace ESPresense.Models;

public class DeviceToNode(Device device, Node node)
{
    public Device Device { get; } = device;
    public Node Node { get; } = node;

    public double Distance { get; set; }
    public double? DistVar { get; set; }

    public double Rssi { get; set; }
    /// <summary>The node's rxOffset when it sent this reading; the firmware publishes rssi = raw + rxOffset.</summary>
    public double? RssiRxOffset { get; set; }
    /// <summary>Signal before the receiver offset, so calibration cannot decide which node is loudest.</summary>
    public double Received => Rssi - (RssiRxOffset ?? 0);
    public double? RssiVar { get; set; }
    public double RefRssi { get; set; }

    public DateTime? LastHit { get; set; }
    public int Hits { get; set; }

    public double LastDistance { get; set; }

    public bool Current => DateTime.UtcNow - LastHit < Device!.Timeout;

    // ReadMessage and Snapshot hold this so a copy never mixes fields from two messages.
    private readonly object _gate = new();

    /// <summary>
    /// A detached copy of this reading. MQTT updates the live object from another thread, and a solver
    /// that re-reads it every iteration chases a moving target: it can stop converging and fits a blend
    /// of old and new readings. A newer reading re-queues the device, so solving on a copy loses nothing.
    /// </summary>
    public DeviceToNode Snapshot()
    {
        lock (_gate)
            return new(Device, Node)
            {
                Distance = Distance,
                DistVar = DistVar,
                Rssi = Rssi,
                RssiRxOffset = RssiRxOffset,
                RssiVar = RssiVar,
                RefRssi = RefRssi,
                LastHit = LastHit,
                Hits = Hits,
                LastDistance = LastDistance,
            };
    }

    public bool ReadMessage(DeviceMessage payload)
    {
        bool moved;
        lock (_gate)
        {
            Rssi = payload.Rssi;
            RssiRxOffset = payload.RssiRxOffset;
            RssiVar = payload.RssiVar;
            RefRssi = payload.RefRssi;
            moved = Math.Abs(LastDistance - payload.Distance) > 0.25;
            if (moved) LastDistance = payload.Distance;
            Distance = payload.Distance;
            DistVar = payload.DistVar;
            LastHit = DateTime.UtcNow;
            Hits++;
        }
        Node.LastReading = DateTime.UtcNow;
        NewName(payload.Name);
        Device?.ReadingArrived(); // last, so a snapshot taken after reading the version can't miss these fields
        return moved;
    }

    private void NewName(string? name)
    {
        if (Device == null) return;
        if (string.IsNullOrEmpty(name)) return;
        Device.AdvertisedName = name;
        if (Device.Name == name) return;
        Device.Name = name;
        Device.Check = true;
    }
}