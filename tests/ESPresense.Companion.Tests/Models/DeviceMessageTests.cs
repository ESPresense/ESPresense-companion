using ESPresense.Models;
using System.Text.Json;
using ESPresense.Utils;

namespace ESPresense.Companion.Tests.Models;

[TestFixture]
public class DeviceMessageTests
{
    [Test]
    public void V5Report_DerivesRxOffsetFromRawRssi()
    {
        // v5: rssi = raw + rx_offset_rssi, so the offset is rssi - raw.
        var m = JsonSerializer.Deserialize<DeviceMessage>("""{"rssi":-64.0,"rawRssi":-65.0,"distance":1.2}""", JsonDefaults.MqttRead)!;
        Assert.That(m.RawRssi, Is.EqualTo(-65.0));
        Assert.That(m.RssiRxOffset, Is.EqualTo(1.0));
    }

    [Test]
    public void OlderReport_ItsSubtractedValueIsNegatedIntoTheOffset()
    {
        // Pre-v5 firmware reports rxAdj, subtracted (rssi = raw - rxAdj): an offset of -5.
        var m = JsonSerializer.Deserialize<DeviceMessage>("""{"rssi":-71.0,"rxAdj":5,"distance":3}""", JsonDefaults.MqttRead)!;
        Assert.That(m.RawRssi, Is.Null);
        Assert.That(m.RssiRxOffset, Is.EqualTo(-5.0));
    }

    [Test]
    public void ReportWithoutEither_HasNoRxOffset()
    {
        var m = JsonSerializer.Deserialize<DeviceMessage>("""{"rssi":-71.0,"distance":3}""", JsonDefaults.MqttRead)!;
        Assert.That(m.RssiRxOffset, Is.Null);
    }

    [Test]
    public void V5Report_CandidateOffsetAppliesToTheRawReading()
    {
        // The optimizers' rssi - rxOffset + candidate must give raw + candidate for a v5 report too.
        var m = JsonSerializer.Deserialize<DeviceMessage>("""{"rssi":-64.0,"rawRssi":-65.0}""", JsonDefaults.MqttRead)!;
        var measure = new Measure { Rssi = m.Rssi, RssiRxOffset = m.RssiRxOffset };
        Assert.That(measure.GetAdjustedRssi(2), Is.EqualTo(-63.0));
    }
}
