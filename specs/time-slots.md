# Time slots for live tracking

When someone walks through a doorway, the first report from the kitchen can reach Companion while the latest hall reading still describes the approach. For a device using time slots, Companion collects measurements for the same opportunity before estimating a position. Regular slots provide a predictable tracking cadence. An early opportunity can yield an intermediate fix when enough receivers report fresh observations.

Use the firmware definition of the regular period `P`, subdivision count `D`, ID-derived phase and UTC boundaries. For example, `watch:alice` with `P = 5000 ms` and `D = 2` has regular boundaries at 1.560 s and 6.560 s and an early opportunity at 4.060 s. [Firmware time-slot specification](https://github.com/ESPresense/ESPresense/pull/2712)

## Which observations belong together

Group reports by resolved device ID, active schedule (`P` and `D`), slot kind (regular or early), and UTC slot boundary. Take the scheduled boundary from the report. Use MQTT receipt time to enforce the delivery deadline and BLE capture time to assess freshness.

For a boundary `T`, the interval for a regular report is `[T − regular period, T)`. For an early report it is the shared subdivision ending at `T`. A capture at exactly `T` belongs to the next interval. Accept a report for locating only when all of these conditions hold.

* Its schedule and boundary agree with the device's active schedule, and the receiver supplies a valid range or RSSI estimate and trustworthy capture times.
* The latest contributing capture falls inside the stated interval. For a single advert the first and last capture times coincide. For a filtered estimate use the actual first and last contributing captures, even if the filter reaches back before the interval opened.
* Every contributing capture fits within the permitted age at the boundary. Set a maximum age for regular fixes and a separate maximum age for early fixes. Require `T − maxAge ≤ firstCapture ≤ lastCapture < T`. Limit the early maximum age to the duration of its subdivision so an early fix describes movement during that opportunity. A regular fix may use a longer history when its configured limit allows it.

Keep at most one contribution per receiver per group. Count an identical retry once. If two copies for that receiver and group disagree before close, exclude that receiver for the group. A receiver that supplied no eligible observation is absent. Never fill the gap with a previous slot's cached range or promote a regular report to an early one.

## When a fix becomes visible

Close each group at its boundary plus a bounded delivery grace. Record ingress time as Companion receives the MQTT message, before asynchronous processing. Include reports received before the deadline, even if the worker processes them later. Reports received exactly at the deadline or later miss the slot. A burst after a reconnect cannot reopen it. Process slots in boundary order for each device so a slow worker cannot publish an older position over a newer one.

At close, freeze the eligible set. Run at most one location pass for that device and opportunity, giving each enabled locator the same immutable inputs to apply its own receiver and geometry requirements. Publish at most one live fix, dated by the slot boundary. Keep the last successful position and its original fix time when observations are insufficient. The presence or application-level publish timer cannot make an old position fresh.

An early opportunity uses the same closing rule. One receiver can trigger an early transmission while the others stay silent. Publish an early fix only if the configured locating policy has sufficient evidence from the early group itself. Otherwise keep the last fix and wait for the next opportunity. The regular slot stays on schedule in either case.

A regular interval can overlap an early one. Before updating the track, require at least one receiver used by the winning fix to contribute a newer capture than that receiver supplied to earlier accepted fixes, or to contribute for the first time. Record those capture times when the fix is accepted. Repeated evidence alone cannot update fix time or advance location smoothing, even when the report bears a later regular boundary.

## Mixed firmware and schedule changes

Select the locating mode per device. Legacy mode keeps existing tracking behavior. Once a device switches to time slots, only successful slot fixes update its live position. Legacy, immediate discovery, and unsynchronized or unthrottled reports can still refresh presence. Silence or sparse coverage leaves the device in its selected mode. Discard pending groups on a mode, identity or schedule change and start with the first complete opportunity on the new schedule. Ignore late reports from the old schedule when locating.

## Acceptance examples

These examples use a one-second regular period, 250 ms subdivisions, and 100 ms delivery grace. The example locator needs three distinct receivers with usable geometry.

| Received evidence | Expected behavior |
| --- | --- |
| For the regular boundary at 13.000 s, three receivers' eligible reports reach Companion at 13.002, 13.040 and 13.090 s. A duplicate arrives at 13.092 s. | Close at 13.100 s and make one pass with three receivers. A fourth report arriving at 13.100 s is too late. Reordering the eligible deliveries produces the same inputs. |
| For the early boundary at 12.750 s, three receivers each report captures within [12.500, 12.750) s. | One early fix is possible after close. If only two receivers report, hold the previous fix. The next regular boundary stays at 13.000 s either way. |
| An early report's filter spans 12.100–12.710 s. A different receiver supplies a regular report with a recent capture but no early report. | Neither can fill a missing receiver for the 12.750 s early fix. The early filter includes evidence from before its permitted interval. |
| An early fix at 12.750 s and a regular group at 13.000 s use the same receivers with the same latest capture times. | Keep the early fix and its time. If an eligible receiver used in the regular fix has new data, a regular update is possible. |
| A legacy receiver reports during a windowed track. Another receiver misses the deadline and retries after a disconnect. | Presence can remain current while the last position ages. Neither delivery opens another pass for the closed slot. |

Replay a doorway crossing and a stationary dwell. For each slot record the due time and kind, constituent capture spans, eligible receiver count, rejection reasons, close time and emitted fix time. Verify the number of fixes per slot, delay to the first new-room fix and proportion of early opportunities with enough independent receivers. Use the replay to set age limits and grace that satisfy the tracking latency and coverage required for the deployment.
