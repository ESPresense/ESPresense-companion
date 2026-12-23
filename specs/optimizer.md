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

## Acceptance

Judge the optimizer without the locator. In simulated homes the true settings are
known, so the test is whether accepted proposals move each receiver toward its true
settings, and whether the dB score accepts repairs the metre score refuses.

Do not judge a calibration by where devices are then located. That mixes two
systems, and a fault in one gets blamed on the other. The shared model in
[locator.md](locator.md) is what joins them: both use the same equation and both
measure error in dB.

Only after this and the locator each pass alone, run both together on recorded
homes, with nothing tuned to one home.

## Out of scope

How proposals are fitted, and which gates a proposal must pass.
