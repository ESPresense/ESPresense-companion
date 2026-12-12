# When Companion should locate a tracked device

A receiver report updates the device's receiver state and presence immediately. Companion can defer a location pass to collect observations from several receivers while a person moves between rooms. The scheduler uses Companion's monotonic MQTT receipt times and works with regular, early and older firmware reports. Each locator keeps its existing solve and input requirements. [Firmware reporting schedule](https://github.com/ESPresense/ESPresense/pull/2712)

## One pending round per device

The first fresh, usable distance from a receiver with a configured position opens a round. Record arrivals at ingress. Keep the latest usable reading per receiver. Repeated reports update that reading and leave the first arrival time and deadline in place. Independent devices can have overlapping rounds.

A round with fresh readings always schedules a location pass by its deadline. A quorum permits an earlier pass. For the first replay, use a five-second maximum from the first arrival and a one-second minimum gap between passes for the same device. A newly opened round may close immediately when the previous pass was long enough ago. The minimum gap must fit within the maximum wait. Compare maximum waits of one, two, three and five seconds. These are tuning candidates.

At closure, freeze the fresh, unexpired readings and hand the same set to each enabled locator. Retain the frozen work until the locating consumer accepts it. At an exact deadline, close the old round before admitting the new arrival. Queue later arrivals for the next round, even while the previous pass runs. Preserve per-device order. The deadline bounds the scheduling decision; record any additional time waiting for the worker. If all readings expired or the locators cannot produce a fix, preserve the previous fix's timestamp and let it expire normally.

## Weighted quorum and expected arrivals

Use the receivers that contributed fresh inputs to the last location pass as the starting expected set. Freeze their weights for the round. Use all input receivers for this purpose, including when a nearest-node locator ultimately selects only one. Give nearer receivers more weight. For replay, normalize inverse squared distances with a positive distance floor to bound the influence of a near-zero reading. This is a scheduling weight. Each locator can apply its own geometry and weighting. A newly heard receiver is always usable by the solve and can enter the next expected set.

Let **F** be the sum of expected receiver weights that have supplied a fresh reading in this round. Each receiver counts once. Once the minimum gap allows a pass, close immediately if F reaches the candidate quorum of **0.8**. A single nearby receiver may reach quorum. Quorum describes the expected inputs that have arrived; Companion cannot know all receivers currently within radio range.

For each device–receiver pair, track inter-arrival time and jitter from observed reports. Condition the estimate on how long that receiver has already been silent. Replay must cover ordinary cadence, early bursts, skipped reports and cadence changes. A mean between the regular and early intervals can predict an arrival at a time when neither mode normally reports. With insufficient history, collect for up to one second before locating; a known quorum or the hard deadline can still close the round sooner. Write off a missed predicted opportunity after a jitter allowance and age persistently silent receivers out of the prediction history. Test three jitter widths as a starting allowance, with a positive floor for very regular links.

Below quorum, estimate the value of waiting. For a candidate wait h, sum each outstanding receiver's weight times its conditional probability of arriving within h. This estimates additional fresh weight. Compare that gain with the latency cost for h. Stop when none of the candidate waits up to the deadline justify their cost. Include both a short look-ahead (for example 50 ms) and the next predicted burst. With periodic traffic, a quiet next 50 ms can precede a valuable burst 200 ms away. The short look-ahead alone does not establish that stopping is optimal. Calibrate the cost against observed room transitions.

Run the decision on arrivals and on a monotonic timer. Arm the timer for the next relevant decision time, including minimum-gap expiry, a predicted opportunity or the deadline. Silence must never strand a pending round.

## Acceptance and replay

| Condition | Expected scheduling decision |
| --- | --- |
| Two nearby receivers with weights 0.55 and 0.30 have arrived; the minimum gap has elapsed. | Locate immediately with both. |
| A receiver with weight 0.2 arrives; the other 0.8 is likely to arrive in a burst 200 ms later. | Consider waiting for the burst even if nothing is due in the next 50 ms. |
| Only one receiver reports, repeatedly, while the expected peers remain silent. | Keep its latest distance. Locate by the original deadline with one input if still fresh. |
| A previously unknown receiver reports during a doorway crossing. | Include its fresh reading in the pending solve even though it had no predicted weight. |
| A round reaches quorum while the minimum gap is active; no further packets arrive. | The timer releases the pass when the gap expires. |
| A receiver reports exactly at the deadline while the worker is busy. | Freeze the earlier round, retain the new report for the next one, and process them in order. |

Replay moving and stationary captures with identical ingress timestamps for every policy. Compare weighted stopping with fixed one-, two-, three- and five-second waits. Record doorway-to-new-room delay, wrong-room transitions, time without a valid fix, calls per device per minute and decision-to-worker delay. Check cold start, single-receiver coverage, a silent near receiver and a transition into a new receiver's coverage separately. Choose production defaults from the accuracy and delay tradeoff.
