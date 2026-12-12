using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ESPresense.Models;

public class DeviceSettings
{
    [JsonPropertyName("id")]
    [StringLength(64)]
    public string? Id { get; set; }

    [JsonPropertyName("originalId")]
    [StringLength(64)]
    public string? OriginalId { get; set; }

    [JsonPropertyName("name")]
    [StringLength(128)]
    public string? Name { get; set; }

    [JsonPropertyName("rssi@1m")]
    [Range(-127, 128)]
    public int? RefRssi { get; set; }

    [JsonPropertyName("x")]
    public double? X { get; set; }

    [JsonPropertyName("y")]
    public double? Y { get; set; }

    [JsonPropertyName("z")]
    public double? Z { get; set; }

    /// <summary>
    /// False keeps an anchored device out of automatic calibration while it stays anchored. Null (unset) means it
    /// is used, so settings saved before this existed behave as they did.
    /// </summary>
    [JsonPropertyName("calibrate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Calibrate { get; set; }

    [JsonIgnore]
    public bool HasAnchor => X is { } x && Y is { } y && Z is { } z
        && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
}
