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
    /// <summary>Companion-side antenna orientation in degrees; never sent to firmware.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? Azimuth { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? Elevation { get; set; }
    public int? RxRefRssi { get; set; }
    /// <summary>Receiver offset, added to every raw reading: rssi = raw + RxOffsetRssi (firmware v5's rx_offset_rssi).</summary>
    [System.ComponentModel.Description("Receiver offset in dB, added to every raw reading this node receives (rssi = raw + rxOffsetRssi). Default 0.")]
    public int? RxOffsetRssi { get; set; }
    /// <summary>
    /// The node reported rx_offset_rssi (v5 firmware). When false the node is on older firmware, which only
    /// knows the subtracted <see cref="FirmwareV4.ReceiverOffsetTopic"/>; writes and resets are routed by this.
    /// </summary>
    public bool UsesRxOffset { get; set; }
    public double? Absorption { get; set; }
    public int? TxRefRssi { get; set; }
    public CalibrationSettings Clone() => (CalibrationSettings)MemberwiseClone();
}