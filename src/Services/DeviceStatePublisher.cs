using System.Runtime.CompilerServices;
using ESPresense.Models;
using ESPresense.Utils;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Services;

/// <summary>What was last published for one device.</summary>
/// <param name="State">The last state topic value the broker accepted.</param>
/// <param name="Location">Where the last accepted attributes put the device.</param>
/// <param name="BestScenario">The best_scenario of the last accepted attributes.</param>
/// <param name="PreviousState">The accepted state before <paramref name="State"/>, for explanations.</param>
/// <param name="StateChanged">When <paramref name="State"/> was accepted.</param>
/// <param name="AttributesPending">The last attributes publish failed or was deferred.</param>
/// <param name="AnchorFix">The calculated position used for the last published anchor error.</param>
public sealed record ReportedDeviceState(
    string? State = null,
    Point3D? Location = null,
    string? BestScenario = null,
    string? PreviousState = null,
    DateTime? StateChanged = null,
    bool AttributesPending = false,
    Point3D? AnchorFix = null);

public interface IDeviceStatePublisher
{
    /// <summary>
    /// Publishes <paramref name="report"/> to espresense/companion/{id} (state) and
    /// espresense/companion/{id}/attributes, both retained.
    /// <list type="bullet">
    /// <item>The state is sent when it differs from the last state the broker accepted.</item>
    /// <item>The attributes are sent when the report has a location and
    /// <paramref name="locationChanged"/>, the state or best scenario changed, or the last attributes publish failed or was deferred.
    /// Removing an anchor without a replacement position also clears the retained error.</item>
    /// </list>
    /// </summary>
    /// <param name="locationChanged">The caller's view that the position moved since it was last reported.</param>
    /// <returns>True when the attributes went out (the caller then raises OnDeviceChanged and records history).</returns>
    Task<bool> PublishAsync(Device device, DeviceReport report, bool locationChanged, CancellationToken ct = default);

    /// <summary>What was last published for <paramref name="device"/>; empty if nothing yet.</summary>
    ReportedDeviceState Reported(Device device);

    void DeferAttributes(Device device);
}

/// <summary>
/// Owns the "last reported" bookkeeping for each device so <see cref="Device"/> doesn't carry it.
/// Keyed by the <see cref="Device"/> instance, not its id: a device deleted and seen again is a new
/// instance whose retained topics were cleared, so it must publish from scratch.
/// </summary>
public class DeviceStatePublisher(IMqttCoordinator mqtt) : IDeviceStatePublisher
{
    private static readonly ReportedDeviceState Nothing = new();
    private readonly ConditionalWeakTable<Device, ReportedDeviceState> _reported = new();

    public ReportedDeviceState Reported(Device device) => _reported.TryGetValue(device, out var r) ? r : Nothing;

    public void DeferAttributes(Device device) =>
        Remember(device, Reported(device) with { AttributesPending = true });

    public async Task<bool> PublishAsync(Device device, DeviceReport report, bool locationChanged, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var last = Reported(device);

        // Decided by the comparison, not by whether the publish below succeeds: a failed state publish still
        // lets the attributes out ahead of it. That matches the old moved counter, which counted locator moves
        // regardless of the state publish, and the state retries next pass because `last` only advances on success.
        var stateChanged = report.State != last.State;
        if (stateChanged && await mqtt.TryEnqueueAsync(MqttTopics.CompanionDeviceState(device.Id), report.State, retain: true))
            last = Remember(device, last with { State = report.State, PreviousState = last.State, StateChanged = DateTime.UtcNow });

        var attributes = report.AttributesJson();
        // An unanchored device with no position normally sends no attributes. Replace any
        // retained anchor error with the last sighting until a new position is available.
        if (attributes == null && last.AnchorFix != null && device.LastSeen is { } seen)
            attributes = MqttPayloads.LastSeen(seen);
        if (attributes == null || !(locationChanged || stateChanged || last.AttributesPending || report.BestScenario != last.BestScenario))
            return false;

        var sent = await mqtt.TryEnqueueAsync(MqttTopics.DeviceAttributes(device.Id), attributes, retain: true);
        Remember(device, sent
            ? last with { Location = report.Location, BestScenario = report.BestScenario, AnchorFix = report.AnchorFix, AttributesPending = false }
            : last with { AttributesPending = true });
        return sent;
    }

    /// <summary>Records <paramref name="state"/> as published.</summary>
    /// <remarks>Internal rather than private only so tests can seed a prior report; production code goes through PublishAsync.</remarks>
    internal ReportedDeviceState Remember(Device device, ReportedDeviceState state)
    {
        _reported.AddOrUpdate(device, state);
        return state;
    }
}
