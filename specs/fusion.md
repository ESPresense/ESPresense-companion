# Location fusion

Fusion chooses one location scenario for a device. Presence answers whether a node
still hears the device; a position answers where it is. Keep these separate so a
device with too few readings for a position does not appear to have left home.

## Multi-floor reading count

Attempt a `multi_floor` position solve only with at least four current readings.
With fewer readings, refresh `LastHit`, `Minimum`, and `Fixes` from the readings,
set confidence to zero, and preserve the last room, floor, and position. Report
`NoFix` and do not update the scenario's position filter.

Three ranges can leave two positions mirrored through the nodes' plane. A
numerical solver returning a point does not remove that ambiguity. Four readings
are the minimum count for this unconstrained 3D solve; they do not guarantee good
geometry or accurate distances.

Use reading count to trigger fallback, rather than a poor-fit confidence threshold.
The error, correlation, and coverage score is a heuristic, not calibrated position
accuracy. Switching to a node's position whenever that score drops can produce
jarring room changes even while a position is available.

## Multi-floor floor selection

Choose the floor by comparing complete explanations of the readings, one per floor.
Do not read it from the solved altitude. Receivers are usually mounted at similar
heights, so range errors move the altitude by metres and the published floor flips.

For each floor, place the device about 1 m above that floor and search a horizontal
grid covering the house. Compare log ranges and leave the overall scale almost free. A
tag with the wrong calibrated power reads every range too long or too short by the same
factor; that says nothing about its floor. Prefer an unscaled fit only weakly.

Let each floor plane between device and receiver lengthen the range by any factor from
1 to about 1.65, whichever fits that link best. Do not assume the full loss. In a
two-storey great room nothing separates a receiver on the upstairs walkway from someone
on the sofa below. Expecting a loss there makes the walkway receiver look too close, and
sends the person upstairs.

Score a floor on two errors:

- The spread of the log-range errors at the best grid position, weighting each
  receiver by inverse squared range. Distant readings cross more walls.
- The mismatch in how near the closest two receivers on each floor are, relative to
  the other floors, between the readings and that same position.

The second error keeps many vague distant readings from outvoting close ones. Do not
use it without the first: simply choosing the floor with the nearest receivers fails
when one floor has more of them. With six receivers downstairs and two upstairs, a
device in an upstairs bedroom is often closest to one directly below it.

Add a penalty to positions outside every room drawn on that floor, or outside its bounds
when it has no rooms. A beacon parked in a two-storey foyer or great room can look upstairs although
there is no upstairs at that spot. Keep this a penalty, not a ban: many maps are
unfinished, and a device in an undrawn bedroom must still be able to be upstairs.

Count against a floor whose loudest node receives the device more than 10 dB quieter than
the loudest node in the house: 0.4 in log score for each dB beyond the 10. Treat a floor whose working nodes
do not hear the device as receiving it at -95 dBm. The ranges alone cannot do this: they
say nothing about nodes that do not hear the device, and an extra floor can always claim
that its slab explains long ranges. Example: a home has one node in the basement, at the
far end from Family. A watch in Family is heard at -65 dBm on the first floor and not at
all in the basement. Without this rule, drawing the basement on the map moves the watch
there.

Leave the first 10 dB out. A node on a walkway in plain view is often the loudest for
someone on the sofa below, so counting every dB sends that person upstairs. Requiring one
of a floor's nodes to be among the loudest few fails where one node covers a whole floor:
someone at its other end is often nearer to several nodes below.

Compare signals as received, before the receiver offset, for the reason given under
[A device beside a node](#a-device-beside-a-node). A node is working if it reported any
device in the last five minutes. A floor whose nodes are all silent is judged on ranges
alone, as is a floor without nodes. Otherwise one unplugged node would make its floor
much harder to report.

Smooth each floor's log score over ten seconds of reading time. Keep the current floor
until another leads by 0.25. One bad round should not move a device upstairs, while
a person who climbs the stairs should be followed within about half a minute. The
first solve has nothing to keep, so take the best floor immediately.

Publish a room on the selected floor and hold the solved and the smoothed altitude
within that floor. Smoothing alone would leave the point downstairs for many seconds
after the floor and room say upstairs.
Floors that overlap in height, such as the two halves of a split level, explain the
readings equally well. Look for the room on the selected floor first, then on floors
sharing that altitude. Keep the existing solver and position smoothing: the horizontal
position is already steady.

A floor change is a move even when the horizontal position is still.

This needs no receivers on every floor, but a floor without any is a weaker guess.

## Scenario selection

Run the configured locators. Only scenarios that have produced a position are
eligible; a fresh reading alone does not establish a position. Select the first
nonempty group:

1. Current non-nearest scenarios with positive confidence.
2. Current nearest-node scenarios with positive confidence.
3. Current non-nearest scenarios retaining their last-known placement.

Rank scenarios within the selected group by smoothed probability, then confidence,
then their configured scenario order. A stationary position remains eligible:
`Locate` returning false means no movement, not necessarily no position.

Nearest node is a fallback, not a competing position estimate. Giving it confidence
1 alone does not enforce this: a smoothed prior can keep fallback selected after a
solve recovers, or keep a zero-confidence retained room selected when solving stops.
Eligibility must therefore precede probability and confidence ranking.

An ineligible scenario has zero weighted confidence and probability. It supplies
no device Kalman measurement and contributes no position-change event. When a
newly eligible group has no probability prior, seed it from normalized weighted
confidence, including when smoothing is configured to retain all prior weight.

For a device configured with only `multi_floor` and `nearest_node`:

| Current readings | Selected result | Why |
| --- | --- | --- |
| None | `not_home` | No node provides current evidence of presence. |
| One to three | Eligible nearest node; otherwise last-known placement | Presence is known, but the 3D position is underconstrained. |
| Four or more with a positive-confidence position | Multi-floor position | An available position takes priority over a node's coarse estimate. |

Handoff in both directions takes effect in the same fusion pass, although a change of
room is [reported later](#changing-rooms). For example, a
node in Entry is the fallback with three readings; a four-reading solve in Living
Room selects the Living Room position immediately. Dropping back to three selects Entry again,
regardless of which scenario previously had the higher probability.

## A device beside a node

Report a node's room when all of these hold for a device that is not anchored:

- The node hears the device at least 10 dB louder than every other node with a
  current reading, for 5 seconds. At least two nodes must hear it.
- The node hears it no more than 10 dB below its strength at 1 m, about 2.5 m away.
- Exactly one room contains the node or comes within 10 cm of it.

Keep that room until the lead falls below 7 dB, another node is loudest, or one of
the other conditions fails. Then the room follows the selected scenario again, as
described in [Changing rooms](#changing-rooms).
Only the room and floor change: the position, `best_scenario` and the device filter
still come from the scenario.

Compare signals as each node received them, before its receiver offset. The offset
comes from calibration, and a wrong one must not decide which node a device is beside.
Example: two nodes on different floors both receive a wallet at -69 dBm, and one has
an 8 dB offset. With the offset the lead hovers near 10 dB and the room flips every
few seconds. Without it neither node leads, and the scenario's room stands.

A position fit weighs range errors in metres, so it can put a device on the wrong
side of a wall while the node next to it leaves little doubt about the room.
Example: a watch charges on a nightstand beside the Bedroom node, which hears it at
-60 dBm. The next node hears -72 dBm. The fit lands 20 cm past the wall, in
Bathroom. Report Bedroom.

Each condition prevents a wrong answer:

- Loudest is not enough. From inside Bathroom, a node on the shared wall in
  Bedroom can be the loudest by 6 dB. Keep the scenario's room.
- With few nodes, one can be 10 dB louder from the next room. The strength limit
  leaves those to the fit.
- A lead that comes and goes is not evidence. The 5 seconds and the lower limit for
  leaving stop the room from flipping with it.
- A node on the wall between Kitchen and Family cannot tell which side a device is
  on. One on an outside wall can, because only one room is there.

This does not fill in space between rooms. A device on a landing that no node hears
10 dB louder than the rest still reports the floor name.

## Changing rooms

Keep reporting a room until the device has been out of it for 10 seconds in a row.
Then report wherever it is at that moment. A device seen back in the room starts the
10 seconds again. The floor name reported between rooms is held the same way.

A position estimate wanders by a metre or two while the device lies still, so near a
wall it crosses into the next room and back many times an hour. An automation cannot
tell those crossings from someone walking through.

| Where the position is | Reported |
| --- | --- |
| Den, 6 s in Garage, Den | Den throughout |
| Kitchen, then Family and staying | Family, 10 s after leaving Kitchen |
| Kitchen, then 4 s Hall, 4 s Family, 4 s Hall | Hall, 10 s after leaving Kitchen |
| Bedroom, then the open landing upstairs | `Second Floor`, 10 s after leaving Bedroom |

The third row is why the time counts from leaving the old room rather than from
entering the new one. Otherwise flicker between two new rooms, or on a new floor,
would leave the device in a room it left long ago.

The 10 seconds end on time even if no node hears the device again. Otherwise one that
goes quiet just after moving would keep its old room until it times out. Example: a
beacon's last reading puts it in Family, 3 seconds after it left Kitchen. Report Family
7 seconds later, without waiting for another reading.

Report at once, without the 10 seconds, when:

- the device arrives, or every node stops hearing it
- it is anchored or its anchor is removed
- it is [beside a node](#a-device-beside-a-node), which already took 5 seconds to establish

The cost is that every ordinary room change is reported 10 seconds late. Coordinates
are not held, so the map still moves at once.

## Fallback and presence

Use nearest node only when explicitly enabled. Choose the closest current reading
within its configured `max_distance`; an unset, zero, or negative limit is unlimited.
Enabling it implicitly would change the requested locator configuration and could
snap a device to a distant node without the user choosing that behavior.

Use the reading's timestamp for fallback presence. If no acceptable reading exists,
clear fallback confidence, `LastHit`, and `Minimum`, and set `Fixes` to zero. A
processing pass must not renew an old reading or retain a distance-rejected fallback.

Without an eligible fallback, `multi_floor` retains its last-known placement with
one to three readings, and `nadaraya_watson` does so with one floor-matching reading.
Keep confidence zero: knowing that the device is present does not constitute a new
position. The map requires confidence greater than 1, so this does not promise map
visibility. With no previous placement, report `not_home` rather than inventing one.

When no readings remain current, both locators clear their reading metadata and
become ineligible. Publish `not_home`; do not retain stale presence indefinitely.
Queue idle tracked devices for re-evaluation regardless of confidence. A retained
room has zero confidence, so excluding it from idle processing would leave its last
room published forever when no further messages arrive.

Publish changed `best_scenario` attributes even when the room is unchanged and no
eligible locator moved. A stationary handoff must not leave the previous scenario
advertised in retained MQTT attributes.

## Filtering and accuracy

The highest-confidence eligible scenario supplies the device Kalman measurement.
Track whether a scenario has produced a position explicitly: the origin can be a
real position, and confidence zero can accompany an established placement. A sparse
cold start must not seed the filter with the default origin and pull the first real
positions toward a point never measured.
Motion consistency weights eligible confidence before probability smoothing.
The Kalman measurement noise starts from configuration and increases for implausible
movement. Reported room and floor come from the selected scenario after the
[hold](#changing-rooms), or from the node the
device is [beside](#a-device-beside-a-node), while device
coordinates pass through the device Kalman filter.

Confidence is not measurement covariance. Weighting fixes by their total inaccuracy
requires calibrated positional uncertainty that accounts for ranging error and node
geometry. Coordinate smoothing alone does not smooth room transitions, because
room assignment comes from the selected scenario. Keep these distinctions when
changing filtering or introducing quality-based fallback.

## Room assignment

Use the room outlines on the selected floor. In the example, (8, 12) falls
in Den downstairs and Office upstairs. The walkway from Master to the front
stairs belongs to Upstairs Hall. Leave the open space above the foyer
unassigned so a position there does not put a device on the walkway.

## Verification

[SparseReadingPresenceTests](../tests/ESPresense.Companion.Tests/Services/SparseReadingPresenceTests.cs)
checks the one/two/three/four-reading boundary, both handoff directions with frozen
probability priors, sparse-only presence, cold start, recovery, and expiry through
tracker, fusion, and publisher. The nearest node is in Entry and the solved position
is in Living Room so the published room exposes incorrect selection.

[ScenarioFusionTests](../tests/ESPresense.Companion.Tests/Services/ScenarioFusionTests.cs)
checks eligibility, probability initialization, stationary positions, and exclusion
of unused fallback measurements and movement.
[CloseNodeTests](../tests/ESPresense.Companion.Tests/Locators/CloseNodeTests.cs)
checks each condition for a device beside a node, and that the published room
follows it while the position does not.
[NearestNodeTests](../tests/ESPresense.Companion.Tests/Locators/NearestNodeTests.cs)
checks reading timestamps, expiry, and distance rejection.
[MultiFloorMultilateralizerTests](../tests/ESPresense.Companion.Tests/Locators/MultiFloorMultilateralizerTests.cs)
checks that zero to three readings preserve placement without producing a new fix.
[FloorSelectorTests](../tests/ESPresense.Companion.Tests/Locators/FloorSelectorTests.cs)
checks generated houses with even, lopsided and sparse receivers, wrong tag power,
two and three floors, brief bad readings and real floor changes. Always test floor
changes alongside steadiness: a selector that never switches looks perfectly steady.
[DeviceTrackerTests](../tests/ESPresense.Companion.Tests/DeviceTrackerTests.cs)
checks idle scheduling at zero confidence, and
[DeviceStatePublisherTests](../tests/ESPresense.Companion.Tests/Services/DeviceStatePublisherTests.cs)
checks that a stationary same-room handoff updates retained scenario attributes.
