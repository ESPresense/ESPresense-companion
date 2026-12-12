namespace ESPresense.Models;

public class ProposedValues
{
    /// <summary>Companion-side antenna orientation in degrees; never sent to firmware.</summary>
    public double? Azimuth { get; set; }
    public double? Elevation { get; set; }
    public double? RxOffsetRssi { get; set; }
    public double? TxRefRssi { get; set; }
    public double? Absorption { get; set; }
    public double? Error { get; set; }
}