using TextExtensions;
using YamlDotNet.Serialization;
using ESPresense.Extensions;

namespace ESPresense.Models
{
    public partial class Config
    {
        [YamlMember(Alias = "mqtt")]
        public ConfigMqtt Mqtt { get; set; } = new();

        [YamlMember(Alias = "gps")]
        public ConfigGps Gps { get; set; } = new();

        [YamlMember(Alias = "map")]
        public ConfigMap Map { get; set; } = new();

        [YamlMember(Alias = "timeout")]
        public int Timeout { get; set; } = 30;

        [YamlMember(Alias = "away_timeout")]
        public int AwayTimeout { get; set; } = 120;

        // Retention policy for inactive devices (duration string, e.g., "30d", "720h")
        [YamlMember(Alias = "device_retention")]
        public string DeviceRetention { get; set; } = "30d";

        [YamlIgnore]
        public TimeSpan DeviceRetentionTimeSpan => DeviceRetention.TryParseDurationString(out var ts, DurationUnit.Days) ? ts : TimeSpan.FromDays(30);

        [YamlMember(Alias = "optimization")]
        public ConfigOptimization Optimization { get; set; } = new();

        [YamlMember(Alias = "locators")]
        public ConfigLocators Locators { get; set; } = new();

        [YamlMember(Alias = "filtering")]
        public ConfigFiltering Filtering { get; set; } = new();

        [YamlMember(Alias = "history")]
        public ConfigHistory History { get; set; } = new();

        [YamlMember(Alias = "floors")]
        public ConfigFloor[] Floors { get; set; } = Array.Empty<ConfigFloor>();

        [YamlMember(Alias = "nodes")]
        public ConfigNode[] Nodes { get; set; } = Array.Empty<ConfigNode>();

        [YamlMember(Alias = "devices")]
        public ConfigDevice[] Devices { get; set; } = Array.Empty<ConfigDevice>();

        [YamlMember(Alias = "exclude_devices")]
        public ConfigDevice[] ExcludeDevices { get; set; } = Array.Empty<ConfigDevice>();
    }

    public partial class ConfigLocators
    {
        [YamlMember(Alias = "nadaraya_watson")]
        public NadarayaWatsonConfig NadarayaWatson { get; set; } = new();

        [YamlMember(Alias = "nelder_mead")]
        public NelderMeadConfig NelderMead { get; set; } = new();

        [YamlMember(Alias = "bfgs")]
        public BfgsConfig Bfgs { get; set; } = new();

        [YamlMember(Alias = "mle")]
        public MleConfig Mle { get; set; } = new();

        [YamlMember(Alias = "multi_floor")]
        public MultiFloorConfig MultiFloor { get; set; } = new();

        [YamlMember(Alias = "nearest_node")]
        public NearestNodeConfig NearestNode { get; set; } = new();
    }

    public partial class NadarayaWatsonConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "floors")]
        public string[]? Floors { get; set; }

        [YamlMember(Alias = "bandwidth")]
        public double Bandwidth { get; set; } = 0.5;

        [YamlMember(Alias = "kernel")]
        public string Kernel { get; set; } = "gaussian";
    }

    public partial class NelderMeadConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "floors")]
        public string[]? Floors { get; set; }

        [YamlMember(Alias = "weighting")]
        public ConfigWeighting Weighting { get; set; } = new();
    }

    public partial class BfgsConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "floors")]
        public string[]? Floors { get; set; }

        [YamlMember(Alias = "weighting")]
        public ConfigWeighting Weighting { get; set; } = new();
    }

    public partial class MleConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "floors")]
        public string[]? Floors { get; set; }

        [YamlMember(Alias = "weighting")]
        public ConfigWeighting Weighting { get; set; } = new();
    }

    public partial class MultiFloorConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "weighting")]
        public ConfigWeighting Weighting { get; set; } = new();
    }

    public partial class NearestNodeConfig
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        // Don't fall back to a node whose distance to the device is above this (metres). Unset or <= 0: no limit.
        [YamlMember(Alias = "max_distance")]
        public double? MaxDistance { get; set; }
    }

    public partial class ConfigMap
    {
        [YamlMember(Alias = "flip_x")]
        public bool FlipX { get; set; } = false;

        [YamlMember(Alias = "flip_y")]
        public bool FlipY { get; set; } = true;

        [YamlMember(Alias = "wall_thickness")]
        public double WallThickness { get; set; } = 0.1;  // Default wall thickness in meters

        [YamlMember(Alias = "wall_color")]
        public string? WallColor { get; set; }  // Optional wall color, defaults to room color if not set

        [YamlMember(Alias = "wall_opacity")]
        public double? WallOpacity { get; set; }  // Optional wall opacity, defaults to 0.35 if not set

        [YamlMember(Alias = "wall_opacity_top")]
        public double? WallOpacityTop { get; set; }  // Optional wall opacity at the ceiling in the 3D view, defaults to 0 (walls fade out) if not set
    }

    public partial class ConfigOptimization
    {
        [YamlMember(Alias = "enabled")] public bool Enabled { get; set; } = false;
        [YamlMember(Alias = "optimizer")] public string Optimizer { get; set; } = "per_node_absorption"; // The only mode; the removed legacy and global_absorption modes fall back to it
        [YamlMember(Alias = "sample_interval_secs", DefaultValuesHandling = DefaultValuesHandling.OmitNull)] public int? SampleIntervalSecs { get; set; }
        [YamlMember(Alias = "training_window_mins", DefaultValuesHandling = DefaultValuesHandling.OmitNull)] public int? TrainingWindowMins { get; set; }
        [YamlMember(Alias = "optimization_interval_secs", DefaultValuesHandling = DefaultValuesHandling.OmitNull)] public int? OptimizationIntervalSecs { get; set; }
        [YamlMember(Alias = "validation_fraction")] public double ValidationFraction { get; set; } = 0.2;
        [YamlMember(Alias = "minimum_improvement")] public double MinimumImprovement { get; set; } = 0; // How far a proposal's overall score must beat the current calibration's

        // Legacy timing keys. Keep these as deserialization fallbacks for existing installations.
        [YamlMember(Alias = "interval_secs", DefaultValuesHandling = DefaultValuesHandling.OmitNull)] public int? IntervalSecs { get; set; }
        [YamlMember(Alias = "keep_snapshot_mins", DefaultValuesHandling = DefaultValuesHandling.OmitNull)] public int? KeepSnapshotMins { get; set; }
        [YamlMember(Alias = "min_samples")] public int MinSamples { get; set; } = 5; // Minimum holdout measurements a candidate must be evaluated on before it can be applied
        [YamlMember(Alias = "limits")] public Dictionary<string, double> Limits { get; set; } = new();
        [YamlMember(Alias = "weights")] public Dictionary<string, double> Weights { get; set; } = new();

        [YamlIgnore] public int EffectiveSampleIntervalSecs => Math.Max(1, SampleIntervalSecs ?? 30);
        [YamlIgnore] public int EffectiveTrainingWindowMins => Math.Max(1, TrainingWindowMins ?? KeepSnapshotMins ?? 30);
        [YamlIgnore] public int EffectiveOptimizationIntervalSecs => Math.Max(1, OptimizationIntervalSecs ?? IntervalSecs ?? 900);
        [YamlIgnore] public double EffectiveValidationFraction => Math.Clamp(ValidationFraction, 0.1, 0.5);

        [YamlIgnore] public double AbsorptionMin => Limits.TryGetValue("absorption_min", out var val) ? val : 2;
        [YamlIgnore] public double AbsorptionMax => Limits.TryGetValue("absorption_max", out var val) ? val : 4;
        [YamlIgnore] public double TxRefRssiMin => Limits.TryGetValue("tx_ref_rssi_min", out var val) ? val : -70;
        [YamlIgnore] public double TxRefRssiMax => Limits.TryGetValue("tx_ref_rssi_max", out var val) ? val : -50;
        [YamlIgnore] public double RxOffsetRssiMin => Limits.TryGetValue("rx_offset_rssi_min", out var val) ? val : -30;
        [YamlIgnore] public double RxOffsetRssiMax => Limits.TryGetValue("rx_offset_rssi_max", out var val) ? val : 5;

        /// <summary>
        /// Deprecated config fallback, the only place the old limit names are read: before the receiver offset was
        /// renamed (firmware v5), the limits were rx_adj_rssi_min/max in the subtracted convention. Each is negated
        /// into the other end of rx_offset_rssi_min/max (min and max swap) unless that key is set, and the old keys
        /// are dropped, so a later save of this section writes the new ones. Returns the old keys found, for a warning.
        /// </summary>
        public List<string> MigrateDeprecatedLimits()
        {
            var found = new List<string>();
            foreach (var (old, replacement) in new[] { ("rx_adj_rssi_min", "rx_offset_rssi_max"), ("rx_adj_rssi_max", "rx_offset_rssi_min") })
            {
                if (!Limits.Remove(old, out var v)) continue;
                found.Add(old);
                Limits.TryAdd(replacement, -v);
            }
            return found;
        }

        [YamlIgnore] public double CorrelationWeight => Weights.TryGetValue("correlation", out var val) ? val : 0.5;
        [YamlIgnore] public double RmseWeight => Weights.TryGetValue("rmse", out var val) ? val : 0.5;
    }

    public partial class ConfigHistory
    {
        [YamlMember(Alias = "enabled")] public bool Enabled { get; set; } = false;

        // SQLite file; relative paths are under <config dir>/.storage. Read once at startup.
        [YamlMember(Alias = "path")]
        public string Path { get; set; } = "history.db";

        [YamlMember(Alias = "expire_after")] public string ExpireAfter { get; set; } = "24h";

        [YamlIgnore]
        public TimeSpan ExpireAfterTimeSpan => ExpireAfter.TryParseDurationString(out var ts) ? ts : TimeSpan.FromHours(24);
    }

    public partial class ConfigWeighting
    {
        [YamlMember(Alias = "algorithm")]
        public string Algorithm { get; set; } = "gaussian";

        [YamlMember(Alias = "props")] public Dictionary<string, double> Props { get; set; } = new();
    }

    public partial class ConfigGps
    {
        [YamlMember(Alias = "latitude")]
        public double? Latitude { get; set; }
        [YamlMember(Alias = "longitude")]
        public double? Longitude { get; set; }
        [YamlMember(Alias = "elevation")]
        public double? Elevation { get; set; }
        [YamlMember(Alias = "rotation")]
        public double? Rotation { get; set; } // Degrees clockwise from North
        [YamlMember(Alias = "report")]
        public bool Report { get; set; } = false;
    }

    public partial class ConfigMqtt
    {
        public string? Host { get; set; }

        public int? Port { get; set; }

        public bool? Ssl { get; set; }

        [YamlMember(Alias = "insecure")]
        public bool Insecure { get; set; }

        [YamlMember(Alias = "ca_cert_path")]
        public string? CaCertPath { get; set; }

        public string? Username { get; set; }

        // Never serialize the broker password to API responses or MCP clients. Config only leaves through
        // System.Text.Json (Newtonsoft is confined to the files NewtonsoftConventionTests allows, none of
        // which serialize Config). YamlDotNet has its own attributes, so YAML round-tripping is unaffected.
        // Logging is not covered: Serilog's {@} destructuring ignores JSON attributes, so never {@}-log a Config.
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Password { get; set; }

        [YamlMember(Alias = "client_id")]
        public string ClientId { get; set; } = "espresense-companion";

        [YamlMember(Alias = "discovery_topic")]
        public string DiscoveryTopic { get; set; } = "homeassistant";

        /// <summary>
        /// When true the companion subscribes and processes messages but never publishes; each publish
        /// is logged at Information level instead. Defaults to false. Replaces the deprecated heuristic
        /// of a <see cref="ClientId"/> containing "read", which still enables read-only mode but logs a warning.
        /// </summary>
        [YamlMember(Alias = "read_only")]
        public bool ReadOnly { get; set; }
    }

    public partial class ConfigDevice
    {
        [YamlMember(Alias = "name")]
        public string? Name { get; set; }

        [YamlMember(Alias = "id")]
        public string? Id { get; set; }

        public string GetId() => Id ?? Name?.ToSnakeCase()?.ToLower() ?? "none";
    }

    public partial class ConfigFloor
    {
        [YamlMember(Alias = "id")]
        public string? Id { get; set; }

        [YamlMember(Alias = "name")]
        public string? Name { get; set; }

        [YamlMember(Alias = "bounds")]
        public double[][]? Bounds { get; set; }

        [YamlMember(Alias = "rooms")]
        public ConfigRoom[]? Rooms { get; set; }

        public string GetId() => Id ?? Name?.ToSnakeCase()?.ToLower() ?? "none";
    }

    public partial class ConfigRoom
    {
        [YamlMember(Alias = "id")]
        public string? Id { get; set; }

        [YamlMember(Alias = "name")]
        public string? Name { get; set; }

        [YamlMember(Alias = "points")]
        public double[][]? Points { get; set; }

        [YamlMember(Alias = "color")]
        public string? Color { get; set; }

        public string GetId() => Id ?? Name?.ToSnakeCase()?.ToLower() ?? "none";
    }

    public partial class ConfigNode
    {
        // Nulls and the two defaults are left out when the nodes section is written back, so a saved entry
        // reads like a hand-written one.
        [YamlMember(Alias = "name", DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public string? Name { get; set; }

        [YamlMember(Alias = "id", DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public string? Id { get; set; }

        [YamlMember(Alias = "point", DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public double[]? Point { get; set; }

        [YamlMember(Alias = "floors", DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public string[]? Floors { get; set; }

        [YamlMember(Alias = "stationary", DefaultValuesHandling = DefaultValuesHandling.OmitDefaults)]
        [System.ComponentModel.DefaultValue(true)]
        public bool Stationary { get; set; } = true;

        /// <summary>
        /// False keeps this node out of automatic calibration, as a transmitter and as a receiver. Its position,
        /// tracking and live readings are unaffected.
        /// </summary>
        [YamlMember(Alias = "calibrate", DefaultValuesHandling = DefaultValuesHandling.OmitDefaults)]
        [System.ComponentModel.DefaultValue(true)]
        public bool Calibrate { get; set; } = true;

        public string GetId() => Id ?? Name?.ToSnakeCase()?.ToLower() ?? "none";
    }

    public partial class ConfigFiltering
    {
        [YamlMember(Alias = "process_noise")]
        public double ProcessNoise { get; set; } = 0.01;

        [YamlMember(Alias = "measurement_noise")]
        public double MeasurementNoise { get; set; } = 0.1;

        [YamlMember(Alias = "max_velocity")]
        public double MaxVelocity { get; set; } = 1.5;

        [YamlMember(Alias = "smoothing_weight")]
        public double SmoothingWeight { get; set; } = 0.7;

        [YamlMember(Alias = "motion_sigma")]
        public double MotionSigma { get; set; } = 2.0;

        /// <summary>Seconds a different room must hold before the reported room switches; 0 switches at once</summary>
        [YamlMember(Alias = "room_hold")]
        public double RoomHold { get; set; } = 3.0;

        /// <summary>Metres outside the current room's wall a fix can be and still keep the room; 0 turns it off</summary>
        [YamlMember(Alias = "room_margin")]
        public double RoomMargin { get; set; } = 0.25;

        /// <summary>Seconds a different floor must hold before the reported floor switches; 0 switches at once</summary>
        [YamlMember(Alias = "floor_hold")]
        public double FloorHold { get; set; } = 5.0;
    }
}
