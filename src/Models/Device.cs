using System.Collections.Concurrent;
using System.Text;
using STJ = System.Text.Json.Serialization;
using ESPresense.Converters;
using ESPresense.Extensions;
using ESPresense.Locators;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Models;

public class Device
{
    private DateTime? _lastSeen;

    // Kalman filter for location smoothing (settings are shared globally)
    private readonly KalmanLocation _kalmanLocation = new();

    /// <summary>
    /// Access to the device's Kalman filter for prediction
    /// </summary>
    [STJ.JsonIgnore] public KalmanLocation KalmanFilter => _kalmanLocation;

    /// <param name="discoveryLogger">Logs the device's HA discovery publishes; null discards.</param>
    public Device(string id, string? discoveryId, TimeSpan timeout, ILogger<AutoDiscovery>? discoveryLogger = null)
    {
        Id = id;
        Timeout = timeout;
        HassAutoDiscovery.Add(new AutoDiscovery("device_tracker", this, discoveryId, "bluetooth", discoveryLogger));
    }

    public override string ToString()
    {
        StringBuilder sb = new();
        sb.Append($"{nameof(Id)}: {Id}");
        if (!string.IsNullOrEmpty(Name)) sb.Append($", {nameof(Name)}: {Name}");
        if (!Track) sb.Append($", {nameof(Track)}: {Track}");
        return sb.ToString();
    }

    private ConcurrentDictionary<string, SensorReading>? _sensors;
    internal ConcurrentDictionary<string, SensorReading> Sensors => _sensors ??= new(StringComparer.Ordinal);

    [STJ.JsonPropertyName("sensors"), STJ.JsonIgnore(Condition = STJ.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SensorReading>? SensorValues => _sensors is { IsEmpty: false } ? _sensors : null;

    // A configured display name can differ from the name used by tracking rules.
    internal string? AdvertisedName { get; set; }
    internal bool IsGoveeH5105 { get; set; }
    public string Id { get; init; }
    public string? Name { get; set; }

    [STJ.JsonIgnore] public DeviceAnchor? Anchor { get; private set; }

    [STJ.JsonPropertyName("isAnchored")]
    public bool IsAnchored => Anchor != null;

    [STJ.JsonConverter(typeof(DeviceToNodeConverter))]
    public ConcurrentDictionary<string, DeviceToNode> Nodes { get; } = new(comparer: StringComparer.OrdinalIgnoreCase);

    private long _readingVersion;

    /// <summary>Bumped after every reading lands, so a solve can tell its snapshot has been superseded.</summary>
    [STJ.JsonIgnore] public long ReadingVersion => Interlocked.Read(ref _readingVersion);

    internal void ReadingArrived() => Interlocked.Increment(ref _readingVersion);

    /// <summary>The current readings, copied so a locator works on one fixed set; see <see cref="DeviceToNode.Snapshot"/>.</summary>
    public DeviceToNode[] CurrentReadings() => Nodes.Values.Select(n => n.Snapshot()).Where(n => n.Current).ToArray();

    [STJ.JsonConverter(typeof(RoomConverter))]
    public Room? Room => Anchor is { } anchor ? anchor.Room : Reported is { } place ? place.Room : BestScenario?.Room;

    [STJ.JsonConverter(typeof(FloorConverter))]
    public Floor? Floor => Anchor is { } anchor ? anchor.Floor : Reported is { } place ? place.Floor : BestScenario?.Floor;

    public int? Confidence => IsAnchored ? 100 : BestScenario?.Confidence;

    public double? Scale => IsAnchored ? null : BestScenario?.Scale;

    public int? Fixes => Nodes.Values.Count(dn => dn.Current);

    public DateTime? LastSeen
    {
        get
        {
            var lastSeen = (IsAnchored ? null : BestScenario?.LastHit) ?? Nodes.Values.Max(a => a.LastHit);
            if (_lastSeen == null || lastSeen > _lastSeen) _lastSeen = lastSeen;
            return _lastSeen;
        }
        set
        {
            _lastSeen = value;
        }
    }

    [STJ.JsonIgnore] public bool Check { get; set; }
    [STJ.JsonIgnore] public bool Track { get; set; }

    [STJ.JsonIgnore] public Scenario? BestScenario { get; set; }
    /// <summary>Set while the device is right beside a node; its room replaces the best scenario's.</summary>
    [STJ.JsonIgnore] public CloseNode? CloseNode { get; internal set; }
    /// <summary>The reported room and floor, held while the device flickers out of them; null when away or anchored.</summary>
    [STJ.JsonIgnore] public ReportedPlace? Reported { get; internal set; }
    /// <summary>Since when the device has been out of <see cref="Reported"/> without coming back.</summary>
    internal DateTime? OutsideSince { get; set; }
    /// <summary>The node that is clearly loudest, and since when.</summary>
    internal (Node Node, DateTime Since)? LeadingNode { get; set; }
    [STJ.JsonIgnore] public IList<Scenario> Scenarios { get; } = new List<Scenario>();

    /// <summary>The filtered position before applying the anchor override.</summary>
    [STJ.JsonIgnore] public Point3D? CalculatedLocation => BestScenario == null ? null : _kalmanLocation.Location;

    [STJ.JsonConverter(typeof(Point3DConverter))]
    public Point3D? Location => Anchor?.Location ?? CalculatedLocation;

    [STJ.JsonIgnore] public DateTime? LastCalculated { get; set; }

    [STJ.JsonIgnore] public IList<AutoDiscovery> HassAutoDiscovery { get; set; } = new List<AutoDiscovery>();
    [STJ.JsonConverter(typeof(TimeSpanMillisConverter))]
    public TimeSpan Timeout { get; set; }

    [STJ.JsonIgnore]
    public int? ConfiguredRefRssi { get; set; }

    /// <summary>False when this device's settings keep it out of automatic calibration; it stays anchored.</summary>
    [STJ.JsonIgnore]
    public bool Calibrate { get; set; } = true;

    [STJ.JsonPropertyName("rssi@1m")]
    public double? RefRssi
    {
        get
        {
            // Only return configured values for calibration status
            // Use HasValue to distinguish between null (unconfigured) and 0 (valid 0 dBm)
            return ConfiguredRefRssi.HasValue ? ConfiguredRefRssi.Value : null;
        }
    }

    [STJ.JsonPropertyName("measuredRssi@1m")]
    public double? MeasuredRefRssi
    {
        get
        {
            var currentNodes = Nodes.Values.Where(dn => dn.Current).ToList();
            if (currentNodes.Count == 0) return null;
            
            var refRssiValues = currentNodes.Where(dn => dn.RefRssi != 0).Select(dn => dn.RefRssi).ToList();
            return refRssiValues.Count > 0 ? refRssiValues.Average() : null;
        }
    }

    /// <summary>
    /// Updates the device's location using Kalman filtering for smooth transitions
    /// </summary>
    /// <param name="newLocation">The new location from the best scenario</param>
    /// <param name="confidence">The confidence level of the new location</param>
    public void UpdateLocation(Point3D newLocation)
    {
        _kalmanLocation.Update(newLocation);
    }

    public void SetAnchor(DeviceAnchor? anchor)
    {
        // The anchor is the reference for measuring error. Never feed it into the filter.
        Anchor = anchor;
        if (anchor == null) Check = true;
    }

    public virtual IEnumerable<KeyValuePair<string, string>> GetDetails()
    {
        yield return new KeyValuePair<string, string>("Best Scenario", $"{BestScenario?.Label}");

        var scenarios = Scenarios.OrderByDescending(s => s.Probability).ToArray();
        foreach (var s in scenarios)
        {
            yield return new KeyValuePair<string, string>($"{s.Label} Probability", $"{s.Probability:F4}");
            yield return new KeyValuePair<string, string>($"{s.Label} Room", $"{s.Room?.Name ?? s.Room?.Id}");
            yield return new KeyValuePair<string, string>($"{s.Label} Confidence", $"{s.Confidence}");
            yield return new KeyValuePair<string, string>($"{s.Label} Pearson Correlation", $"{s.PearsonCorrelation:F4}");
            yield return new KeyValuePair<string, string>($"{s.Label} Fixes", $"{s.Fixes}");
            yield return new KeyValuePair<string, string>($"{s.Label} Error", $"{s.Error}");
            yield return new KeyValuePair<string, string>($"{s.Label} Iterations", $"{s.Iterations}");
            yield return new KeyValuePair<string, string>($"{s.Label} Scale", $"{s.Scale}");
            yield return new KeyValuePair<string, string>($"{s.Label} ReasonForExit", $"{s.ReasonForExit}");
        }

        var deviceNodes = Nodes.Values.Where(dn => dn.Node != null).OrderBy(dn => dn.Distance).ToList();
        foreach (var dn in deviceNodes)
        {
            yield return new KeyValuePair<string, string>($"{dn.Node?.Name} Rssi/@1m", $"{dn.Rssi}/{dn.RefRssi}");
            yield return new KeyValuePair<string, string>($"{dn.Node?.Name} Distance", $"{dn.Distance}");
            yield return new KeyValuePair<string, string>($"{dn.Node?.Name} Hits", $"{dn.Hits}");
            yield return new KeyValuePair<string, string>($"{dn.Node?.Name} Last Hit", $"{dn.LastHit?.ToLocalTime():s}");
        }

        if (Anchor != null)
        {
            yield return new KeyValuePair<string, string>("Anchored", "true");
            yield return new KeyValuePair<string, string>("Anchor X", $"{Anchor.Location.X:##.000}");
            yield return new KeyValuePair<string, string>("Anchor Y", $"{Anchor.Location.Y:##.000}");
            yield return new KeyValuePair<string, string>("Anchor Z", $"{Anchor.Location.Z:##.000}");
            if (Anchor.Floor != null)
                yield return new KeyValuePair<string, string>("Anchor Floor", Anchor.Floor.Name ?? Anchor.Floor.Id ?? string.Empty);
            if (Anchor.Room != null)
                yield return new KeyValuePair<string, string>("Anchor Room", Anchor.Room.Name ?? Anchor.Room.Id ?? string.Empty);
        }

        foreach (var s in scenarios)
        {
            yield return new KeyValuePair<string, string>($"{s.Label} X", $"{s.Location.X:##.000}");
            yield return new KeyValuePair<string, string>($"{s.Label} Y", $"{s.Location.Y:##.000}");
            yield return new KeyValuePair<string, string>($"{s.Label} Z", $"{s.Location.Z:##.000}");
        }
    }
}

public sealed record SensorReading(double Value, DateTimeOffset LastReceived, string Receiver, bool Available);
