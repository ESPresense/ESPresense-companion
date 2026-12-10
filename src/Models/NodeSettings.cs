﻿using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ESPresense.Models;

public class NodeSettings(string? id = null, string? name = null)
{
    [JsonPropertyName("id")]
    [StringLength(64)]
    public string? Id
    {
        get => id;
        set => id = value;
    }

    [JsonPropertyName("name")]
    [StringLength(64)]
    public string? Name
    {
        get => name;
        set => name = value;
    }

    [JsonPropertyName("updating")]
    public UpdatingSettings Updating { get; set; } = new UpdatingSettings();

    [JsonPropertyName("scanning")]
    public ScanningSettings Scanning { get; set; } = new ScanningSettings();

    [JsonPropertyName("counting")]
    public CountingSettings Counting { get; set; } = new CountingSettings();

    [JsonPropertyName("filtering")]
    public FilteringSettings Filtering { get; set; } = new FilteringSettings();

    [JsonPropertyName("calibration")]
    public CalibrationSettings Calibration { get; set; } = new CalibrationSettings();

    public NodeSettings Clone()
    {
        return new NodeSettings(id, name)
        {
            Updating = Updating.Clone(),
            Scanning = Scanning.Clone(),
            Counting = Counting.Clone(),
            Filtering = Filtering.Clone(),
            Calibration = Calibration.Clone()
        };
    }
}

public class UpdatingSettings
{
    public bool? AutoUpdate { get; set; }
    public bool? Prerelease { get; set; }
    public UpdatingSettings Clone() => (UpdatingSettings)MemberwiseClone();
}

public class ScanningSettings
{
    public int? ForgetAfterMs { get; set; }
    public ScanningSettings Clone() => (ScanningSettings)MemberwiseClone();
}

public class CountingSettings
{
    public string? IdPrefixes { get; set; }
    public double? MinDistance { get; set; }
    public double? MaxDistance { get; set; }
    public int? MinMs { get; set; }
    public CountingSettings Clone() => (CountingSettings)MemberwiseClone();
}

public class FilteringSettings
{
    public string? IncludeIds { get; set; }
    public string? ExcludeIds { get; set; }
    public double? MaxDistance { get; set; }
    public double? SkipDistance { get; set; }
    public int? SkipMs { get; set; }
    public FilteringSettings Clone() => (FilteringSettings)MemberwiseClone();
}

public class CalibrationSettings
{
    public int? RxRefRssi { get; set; }
    /// <summary>
    /// Receiver adjustment in the subtracted convention: rssi = raw - RxAdjRssi. Kept under this name for the
    /// API, saved state and pre-v5 nodes; what firmware v5 and the UI call the Receiver offset is its negation.
    /// </summary>
    [System.ComponentModel.Description("Subtracted from every raw reading (rssi = raw - rxAdjRssi). Firmware v5's Receiver offset (rx_offset_rssi), which is added, is its negation: a Receiver offset of +3 is rxAdjRssi -3.")]
    public int? RxAdjRssi { get; set; }
    /// <summary>
    /// The node reported rx_offset_rssi (v5 firmware, added: rssi = raw + offset). RxAdjRssi then holds
    /// -rx_offset_rssi, and writes and resets go to rx_offset_rssi.
    /// </summary>
    public bool UsesRxOffset { get; set; }
    public double? Absorption { get; set; }
    public int? TxRefRssi { get; set; }
    public CalibrationSettings Clone() => (CalibrationSettings)MemberwiseClone();
}