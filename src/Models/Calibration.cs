namespace ESPresense.Models;

public class Calibration
{
    public Dictionary<string, NodeCalibrationSummary> Nodes { get; } = new();
    public double? RMSE { get; set; }
    public double? R { get; set; }
    public double? BestRMSE { get; set; }
    public double? BestR { get; set; }
    public Dictionary<string, Dictionary<string, CalibrationCell>> Matrix { get; } = new();
    public OptimizerState OptimizerState { get; set; } = new();
    public HashSet<string> Anchored { get; } = new();
    /// <summary>Display names excluded from automatic calibration; raw links remain visible for diagnosis.</summary>
    public HashSet<string> Excluded { get; } = new();
}

public sealed record NodeCalibrationSummary(string? Name, string? Antenna, double? Azimuth, double? Elevation, double? Absorption, int? RxOffsetRssi, int? TxRefRssi);
