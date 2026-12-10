# Batch incoming reports for live tracking

When a person walks between rooms, several receivers may report the device a few milliseconds apart. Companion should let those reports arrive, then make one location decision using the new readings together. The firmware can align transmissions to help them arrive close together. Companion can batch any firmware version using only its own MQTT receive times. [Firmware reporting schedule](https://github.com/ESPresense/ESPresense/pull/2712)

## What goes in a batch

* The first usable location report for a tracked device opens a **100 ms** window for that device. A usable report has a valid location measurement from a receiver with a configured position. Start a fixed timer on Companion's monotonic clock at MQTT ingress. Each device has its own timer. More reports can fill the window without extending it.
* For a window opened at `t`, include reports received from `t` inclusive to `t + 100 ms` exclusive. The first eligible report at or after that deadline opens the next batch. Record receipt before queueing work so a busy solver cannot change which batch a report enters.
* Keep the most recently received usable measurement from each receiver in the batch. Ten messages from one node count as one receiver. Regular and early reports, including reports from older firmware, follow the same rule. Grouping requires no slot ID, synchronized receiver clock, or estimate of when an advert was captured.

## When to solve

At the deadline, freeze the readings and count the distinct receivers with usable measurements and configured locations. Compare that count with a configurable minimum for live tracking. Reaching the minimum early still leaves the full 100 ms for other receivers to contribute.

* **Enough receivers:** run one location pass, giving each enabled locator the same frozen set. Each locator still applies its own input and geometry requirements. Later arrivals belong to another batch. Publish at most one position update for this batch.
* **Too few receivers or no usable fix:** close the batch and let the previous fix keep its original timestamp. Presence can still update on each report.

Only measurements received in the batch can supply receiver ranges to the solve. Process batches in receive order so an older result cannot overwrite a newer fix.

The receiver minimum is a policy choice. Three distinct receivers is a starting point to test for a coordinate fix. A deployment using nearest-node tracking can choose one. The count is based on independent receivers that just reported, even when many more receivers have a cached distance for the device.

## Acceptance examples

The examples use a minimum of three receivers. Times are milliseconds relative to the first report for one device.

| Reports received by Companion | Expected result |
| --- | --- |
| A at 0, B at 24, C at 65, D at 99 | Close at 100 and run one pass with all four. |
| A at 0, A at 45, B at 75. C's last reading was in a previous batch. | Two receivers qualify. Keep A's later reading within this batch, skip the solve and let the previous fix age. |
| A at 0, B at 20, C at 99, D at exactly 100. The worker wakes at 140. | A, B and C form the first batch. D opens a new batch with a deadline of 200. |
| Early reports from A and B arrive at 0 and 8. A delayed regular report from C arrives at 18. | All three count toward one pass. Companion knows when each message arrived. The underlying BLE observations can be farther apart. |
| A sends early at 0 and its regular report arrives at 80. B and C arrive at 30 and 60. Three more deliveries from A, B and C arrive at 400, 410 and 430. | The first pass uses A's regular report with B and C. The later burst independently qualifies for a second pass, even if its messages repeat the first burst. Today's payload has no observation ID to distinguish a replay from a new measurement with the same value. |
| Reports for a watch and a phone arrive interleaved. The watch's first report arrives at 0 and the phone's at 70. | The watch closes at 100 and the phone at 170. Each uses only its own receiver readings. |

The 100 ms bounds the spread of **arrival times**. MQTT delay and RSSI smoothing can still bring older measurements into a batch. Receivers arriving several hundred milliseconds later can form a second batch or fall short of its minimum. Replay a doorway walk and a stationary dwell with timestamped MQTT deliveries. Record how many batches meet thresholds of one, two and three, how many yield a usable fix, and how often a later burst produces another fix. Measure the delay from the doorway crossing to the first new-room fix. Use those results to choose the default receiver minimum.
