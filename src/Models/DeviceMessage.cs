using System.Text.Json.Serialization;

namespace ESPresense.Models
{
    public class DeviceMessage
    {

        [JsonPropertyName("temp")]
        public double? Temperature { get; set; }

        [JsonPropertyName("rh")]
        public double? Humidity { get; set; }

        [JsonPropertyName("batt")]
        public double? Battery { get; set; }

        [JsonPropertyName("distance")]
        public double Distance { get; set; }

        [JsonPropertyName("var")]
        public double? DistVar { get; set; }

        [JsonPropertyName("rssi")]
        public double Rssi { get; set; }

        /// <summary>
        /// The node's receiver offset when it took this reading (added: rssi = raw + offset). v5 reports rawRssi,
        /// so the offset is rssi - rawRssi; older firmware reports its subtracted value instead (<see cref="FirmwareV4"/>).
        /// Code that un-applies a node's offset (rssi - offset + candidate) works for both.
        /// </summary>
        [JsonIgnore]
        public double? RssiRxOffset
        {
            get => FirmwareV4.ToOffset(V4ReceiverOffset) ?? (RawRssi is { } raw ? Rssi - raw : null);
            set => V4ReceiverOffset = FirmwareV4.ToOffset(value);
        }

        [JsonPropertyName(FirmwareV4.ReceiverOffsetReportField)]
        public double? V4ReceiverOffset { get; set; }

        /// <summary>The node's smoothed RSSI before its receiver offset (v5 firmware).</summary>
        [JsonPropertyName("rawRssi")]
        public double? RawRssi { get; set; }

        [JsonPropertyName("rssiVar")]
        public double? RssiVar { get; set; }

        [JsonPropertyName("rssi@1m")]
        public double RefRssi { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }
}
