namespace ESPresense.Models;

/// <summary>
/// MQTT wire names for nodes on firmware before v5, the one place the receiver offset's old name survives.
/// Those nodes call it rx_adj_rssi (settings topic) and rxAdj (device reports) and subtract it:
/// rssi = raw - rx_adj_rssi, so its value is the negation of the receiver offset (rssi = raw + rx_offset_rssi).
/// Everything else holds the offset in v5's added convention; convert with <see cref="ToOffset(int?)"/> and
/// <see cref="FromOffset"/> at the wire only.
/// </summary>
public static class FirmwareV4
{
    /// <summary>The pre-v5 settings topic for the receiver offset, subtracted.</summary>
    public const string ReceiverOffsetTopic = "rx_adj_rssi";

    /// <summary>The pre-v5 device report field for the receiver offset, subtracted.</summary>
    public const string ReceiverOffsetReportField = "rxAdj";

    public static int? ToOffset(int? v4Value) => v4Value is { } v ? -v : null;
    public static double? ToOffset(double? v4Value) => v4Value is { } v ? -v : null;
    public static int? FromOffset(int? offset) => offset is { } o ? -o : null;
}
