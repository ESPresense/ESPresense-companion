using ESPresense.Models;
using ESPresense.Utils;

namespace ESPresense.Services;

/// <summary>
/// Periodically locate tracked anchors as if their positions were unknown. Keep the solves off
/// the device tracking loop and independent of changes to the retained Home Assistant reports.
/// </summary>
internal sealed class AnchorErrorService(State state, IMqttCoordinator mqtt, ILeaseService leases,
    ILogger<AnchorErrorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await SampleAsync(stoppingToken);
    }

    internal async Task SampleAsync(CancellationToken ct)
    {
        if (mqtt.IsReadOnly || !leases.HasLease(MultiScenarioLocator.LocatingLeaseName)) return;

        foreach (var (id, device) in state.Devices)
        {
            ct.ThrowIfCancellationRequested();
            if (!device.Track || device.Anchor is not { } anchor) continue;
            try
            {
                var best = Solve(device);
                ct.ThrowIfCancellationRequested();
                if (!leases.HasLease(MultiScenarioLocator.LocatingLeaseName)) return;
                // Settings and device deletion can race a solve. Discard a sample for an old anchor.
                if (!device.Track || device.Anchor != anchor || !state.Devices.TryGetValue(id, out var current) || current != device)
                    continue;

                await mqtt.TryEnqueueAsync(MqttTopics.AnchorError(device.Id),
                    MqttPayloads.AnchorError(anchor, best), retain: false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not sample anchor error for {DeviceId}", id);
            }
        }
    }

    private Scenario? Solve(Device source)
    {
        // SetAnchor seeds the real device's Kalman filter with the answer. Start from scratch,
        // including locator history, so neither the seed nor earlier fixes can influence the fit.
        var probe = new Device(source.Id, null, source.Timeout);
        probe.KalmanFilter.Settings = state.KalmanSettings;
        foreach (var (id, link) in source.Nodes)
        {
            var reading = link.SnapshotFor(probe);
            if (reading.Current && reading.Node.HasLocation && double.IsFinite(reading.Distance) && reading.Distance >= 0)
                probe.Nodes[id] = reading;
        }

        if (probe.Nodes.IsEmpty) return null;
        foreach (var scenario in state.ScenarioFactory.Create(probe, warnOnFallback: false))
            probe.Scenarios.Add(scenario);

        return ScenarioFusion.Update(probe, state.Config?.Filtering ?? new ConfigFiltering(), DateTime.UtcNow).Best;
    }
}
