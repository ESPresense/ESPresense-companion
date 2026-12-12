using System.Text.Json;
using ESPresense.Models;

namespace ESPresense.Utils;

/// <summary>
/// The JSON the Companion itself publishes to MQTT, built in one place so the wire format can be pinned by tests.
/// </summary>
internal static class MqttPayloads
{
    /// <summary><c>{discovery_topic}/{component}/{id}/config</c></summary>
    public static string Discovery(AutoDiscovery.DiscoveryRecord record) => JsonSerializer.Serialize(record, JsonDefaults.Mqtt);

    /// <summary><c>espresense/companion/telemetry</c></summary>
    public static string Telemetry(Telemetry telemetry) => JsonSerializer.Serialize(telemetry, JsonDefaults.Mqtt);

    /// <summary>Independent raw fit versus the configured anchor, in metres. Only solved samples carry errors.</summary>
    public static string AnchorError(DeviceAnchor anchor, Scenario? best)
    {
        if (best?.Trace is not { Outcome: LocatorOutcome.Solved, Fit: { } fit } trace || best.Confidence is not > 0)
        {
            var status = best?.Trace?.Outcome == LocatorOutcome.Fallback ? "fallback" : "no_fix";
            return JsonSerializer.Serialize(new { status, locator = best?.LocatorName }, JsonDefaults.Mqtt);
        }

        var error = fit.DistanceTo(anchor.Location);
        if (!double.IsFinite(error))
            return JsonSerializer.Serialize(new { status = "no_fix", locator = best.LocatorName }, JsonDefaults.Mqtt);

        var delta = fit - anchor.Location;
        // A perfect result must include explicit zeros. Mqtt omits default doubles.
        return JsonSerializer.Serialize(new
        {
            status = "solved",
            error_m = error,
            horizontal_error_m = Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y),
            z_offset_m = delta.Z,
            locator = best.LocatorName,
            fixes = trace.Used.Length,
            last_seen = trace.Used.Max(n => n.Link.LastHit)
        }, JsonDefaults.Verbatim);
    }

    /// <summary><c>espresense/settings/{id}/config</c></summary>
    public static string DeviceSettings(DeviceSettings settings) => JsonSerializer.Serialize(settings, JsonDefaults.Mqtt);

    /// <summary><c>espresense/companion/{id}/attributes</c> when only the provisional last-seen stamp is known</summary>
    public static string LastSeen(DateTime lastSeen) => JsonSerializer.Serialize(new { last_seen = lastSeen }, JsonDefaults.Verbatim);
}
