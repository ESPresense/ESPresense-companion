using ESPresense.Models;
using ESPresense.Controllers;
using ESPresense.Events;
using MathNet.Spatial.Euclidean;

namespace ESPresense.Services;

/// <summary>
/// Background service that, each time a <see cref="Device"/> surfaces from the tracker pipeline:
///   1. Fuses its scenarios (<see cref="ScenarioFusion.Update"/>), including for anchored devices.
///   2. Builds one <see cref="DeviceReport"/> for it.
///   3. Publishes the report (<see cref="IDeviceStatePublisher"/>).
///   4. When the attributes went out: raises OnDeviceChanged and, for located devices, records history.
/// </summary>
public class MultiScenarioLocator(DeviceTracker dl,
                                   State state,
                                   IDeviceStatePublisher publisher,
                                   IDeviceHistoryWriter history,
                                   GlobalEventDispatcher globalEventDispatcher,
                                   ILeaseService leaseService,
                                   ILogger<MultiScenarioLocator> logger) : BackgroundService
{
    private const string LocatingLeaseName = "locating";

    internal async Task ProcessDevice(Device device, CancellationToken ct = default, DeviceTracker.LocateWork? work = null)
    {
        FusionResult fusion;
        DeviceReport report;
        lock (state.MapGate)
        {
            if (work != null && !dl.CanLocate(device)) return;
            var config = state.Config;
            fusion = ScenarioFusion.Update(device, config?.Filtering ?? new ConfigFiltering(), DateTime.UtcNow, work?.Readings);
            report = DeviceReport.From(device, fusion, config?.Gps);
        }
        if (work != null && !dl.CanLocate(device))
        {
            if (fusion.Moved > 0) publisher.DeferAttributes(device);
            return;
        }
        var reported = publisher.Reported(device);
        var wasAnchored = reported.BestScenario == DeviceReport.AnchoredScenario;
        var locationChanged = device.IsAnchored
            ? !wasAnchored || reported.Location != report.Location || FixChanged(reported.AnchorFix, report.AnchorFix)
            : wasAnchored || fusion.Moved > 0 || (fusion.Best is { IsRangeTrack: true } && FixChanged(reported.Location, report.Location));
        if (!await publisher.PublishAsync(device, report, locationChanged, ct)) return;

        globalEventDispatcher.OnDeviceChanged(device, false);
        if (!device.IsAnchored && report.Location != null)
            await history.RecordAsync(device, fusion.Best, ct);
    }

    // Match the locators' 10 cm movement threshold, measured from the last successful publish
    // so small steps accumulate. Gaining or losing a fix must also set or clear the error.
    private static bool FixChanged(Point3D? previous, Point3D? current) =>
        previous is { } a && current is { } b ? a.DistanceTo(b) >= 0.1 : previous.HasValue != current.HasValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        UpdateStatus("Started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                LeaseHandle? lease = null;
                while (lease == null && !stoppingToken.IsCancellationRequested)
                {
                    UpdateStatus("Acquiring lease...");
                    lease = await leaseService.AcquireAsync(
                        LocatingLeaseName,
                        timeout: TimeSpan.FromSeconds(60),
                        cancellationToken: stoppingToken);

                    if (lease == null)
                    {
                        logger.LogWarning("Still waiting for lease '{LeaseName}'...", LocatingLeaseName);
                    }
                }

                if (lease == null) return;

                var active = state.ScenarioFactory.Enabled(state.Config).Select(l => l.Name).ToList();
                UpdateStatus(active.Count > 0 ? string.Join(", ", active) : "None");

                await using (lease)
                {
                    logger.LogInformation("Acquired lease '{LeaseName}'", LocatingLeaseName);

                    await foreach (var work in dl.GetConsumingEnumerable(stoppingToken))
                    {
                        if (!lease.HasLease())
                        {
                            dl.Retry(work);
                            break;
                        }

                        await ProcessDevice(work.Device, stoppingToken, work);
                    }
                }

                UpdateStatus("Lost lease");
            }
            catch (OperationCanceledException)
            {
                // Ignore
            }
            catch (Exception ex)
            {
                UpdateStatus("Error: " + ex.Message);
                logger.LogError(ex, "Error in MultiScenarioLocator");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }

    private void UpdateStatus(string status)
    {
        if (state.LocatorState.Status == status) return;
        state.LocatorState.Status = status;
        globalEventDispatcher.OnLocatorStateChanged(state.LocatorState);
    }
}
