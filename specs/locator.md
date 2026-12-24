# Locating from the radio model

Companion locates a device with one model of how signal falls with distance, and
reports how sure it is. This replaces fitting ranges in metres with weights by rank.

## The model

Expected signal at a node is `device strength − 10·n·log10(distance)`. The error
around it is measured in dB.

- Compare readings with the model in dB, never in metres. Walls, bodies and antenna
  direction add or remove dB, so a range is wrong by a share of its distance: 6 dB
  at `n = 2.7` is about ±0.5 m at 1 m and ±5 m at 10 m.
- A node's influence falls with its distance from the candidate position. Do not
  weight nodes by their rank among the readings.
- Solve for the device's own strength. A phone in a pocket and one in a hand differ
  by several dB, and assuming a strength pushes every range the same wrong way.
- Constants are fixed: `n = 2.7`, 6 dB of error per reading, device strength unknown
  to ±6 dB. Per-node calibration still applies. Never tune a constant to one home.

## Output

Report a probability for each floor and position, not only a point. The reported
position is the average over that probability.

Example: a device 1 m from one node and 10 m from three others is placed by the
near node. The far nodes rule out other rooms but do not pull the position.

## Floor

Change floor only when the other floor's probability stays above 0.9 for 5 seconds.
Otherwise keep the current floor.

A single set of readings cannot settle the floor. With nothing between floors, such
as a two-storey room open to a landing, the model picks the wrong floor about 1
time in 4, even with every constant right. Reporting each of those picks is what
makes a device flip floors while it sits still.

Example: a watch downstairs in an open two-storey room reads 70% upstairs for a
minute. It stays downstairs. Carried upstairs, it reads 95% for 5 seconds and moves.

## Acceptance

Ship only when it beats the current locators, in this order:

1. Simulated homes with known positions and the true calibration: one to three
   floors, open and closed layouts, 4 to 17 nodes. Lower position error, and fewer
   floor changes for a device that does not move.
2. Recorded robot surveys with measured positions, constants unchanged.

Step 1 judges the locator without the optimizer. With the true calibration given,
any error left is the locator's. The optimizer is judged the same way, alone, in
[optimizer.md](optimizer.md). Run the two together only after each passes alone.

A result that needs a constant changed for one home does not count.

## Test data

Recorded homes are private and are not in this repository. Maintainers keep them on
the `files` share under `espresense/`. Its README lists each dataset, how it was
taken, and what is known to be wrong with it.

## Out of scope

Learning corrections for particular places, and changes to calibration.
