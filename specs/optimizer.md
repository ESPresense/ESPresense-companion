# Receiver calibration

The optimizer proposes settings for each receiver and applies a proposal only if it
scores better than the current settings on readings it was not fitted to.

## Score proposals in dB

Score a calibration by how far measured signal is from predicted signal, in dB: the
root mean square of `measured RSSI − predicted RSSI` over the held-out readings.
Lower is better. Do not score the distance error in metres.

The fit already works in dB. Scoring in metres judges it by a different rule:

- The same fault counts far more on a long link. A link reading 3 dB loud is 0.2 m
  short at 1 m and 2.3 m short at 10 m, so it weighs 100 times more once squared.
  The longest links, which pass through the most walls, decide the result.
- Metres reward reading close. Shrinking every range shrinks every error in metres,
  so a calibration that reads loud can outscore an unbiased one.

Example: a proposal lowers the error on most receivers, from 4.4 to 3.7 dB on one,
but raises the error in metres from 3.4 to 3.6 m. Scored in metres it is refused.
Scored in dB it is accepted.

## Leave out what makes the fit worse

Before proposing anything, fit once with every node and anchor, then once more
without each one. Leave a node or anchor out of the fit when the readings between
all the others match the model at least 1 dB better without it. Measure that on
held-out readings, in dB.

One wrong input must not decide the result for the whole home. An anchor whose
`rssi@1m` is set 8 dB too weak makes the fit shift every receiver to match it. That
shift either blocks every repair or gets applied to receivers that were right.

- Decide from raw signal, not from current settings or reported distances. A node
  with a bad setting is repaired, not removed.
- Leaving something out of the fit does not change its settings. It is fitted again
  as soon as it stops making the others worse.
- Say which ones were left out and why, so the user can fix the cause: a wrong
  position on the map, a wrong `rssi@1m`, or a node inside a cabinet.

Example: five anchors, one set 8 dB too weak. Without it the other links fit 2 dB
better, so it is left out and a receiver reading 8 dB loud is repaired alone.

## Acceptance

Judge the optimizer without the locator. In simulated homes the true settings are
known, so the tests are:

- Accepted proposals move each receiver toward its true settings.
- The dB score accepts repairs the metre score refuses.
- A node or anchor made wrong on purpose is left out, and a healthy one never is.

Do not judge a calibration by where devices are then located. That mixes two
systems, and a fault in one gets blamed on the other. The shared model in
[locator.md](locator.md) is what joins them: both use the same equation and both
measure error in dB.

Only after this and the locator each pass alone, run both together on recorded
homes, with nothing tuned to one home.

## Test data

Recorded homes are private and are not in this repository. Maintainers keep them on
the `files` share under `espresense/`. Its README lists each dataset, how it was
taken, and what is known to be wrong with it.

## Out of scope

How proposals are fitted, which gates a proposal must pass, and which nodes the
locator uses.
