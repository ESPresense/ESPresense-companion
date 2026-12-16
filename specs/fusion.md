# Location fusion

Presence answers whether receivers still hear a device. Position estimates where
it is. Losing a receiver removes information. It does not move a stationary tag
to the position of a different receiver.

## Starting and continuing a track

Use four current, finite, nonnegative ranges from positioned receivers to
initialize MultiFloor by multilateration. Three spheres can intersect on opposite
sides of the receiver plane. Four is a minimum for initialization, not a guarantee
of good geometry. Before initialization, explicitly enabled nearest node can
provide a coarse placement within its configured distance limit. Otherwise a
sparse cold start has no placement. Never seed the filter at the default origin.

Check the initial fit before trusting its altitude. When the mean squared
range residual normalized by the range noise floor exceeds one, use the
receiver heights weighted by inverse squared range to choose the closest
typical tag height. Bound the denominator by measurement noise. Long ranges
through walls can otherwise put the unconstrained seed well above the house.
This prior selects a floor only. Keep the solved XY and let later evidence
change the selection.

Once initialized, track with every fresh range, even when only three, two or one
receiver remains. Each measurement constrains distance along the line to that
receiver. It says little about transverse motion. Reusing the receiver position
as the device position would invent both direction and height. Expiration alone
does not produce a measurement. Process a receiver timestamp at most once.
Discard the track after a gap of the device timeout. If a late sparse report arrives
before the idle pass, retain the last known room with zero confidence until a
new solve or explicit fallback. A pass with no readings clears placement too.
After that, a lone receiver cannot resurrect an old solve.

A tag in Living Room is heard by four receivers including Entry. When
the fourth expires, three unchanged ranges keep the tag in Living Room. A fresh
range from Entry alone can refine the estimate along that direction. It does not
snap the map pin to Entry. Once all readings expire, publish `not_home`, even
without another message. Idle processing must include zero-confidence devices.

## Collecting receiver reports

Update last seen at ingress. Hold the last position while gathering new
distances for an unanchored MultiFloor tag. Receivers report about every five
seconds and can report sooner during movement. A one-second slice can split
one set of staggered reports into several misleading corrections.

Expect the distinct positioned receivers that reported usable distances in
the previous round. Release when all have reported again or five seconds
after the previous release, whichever comes first. A first round collects
for up to five seconds to learn coverage. After a device timeout start over.
Cap each collection window at half the presence timeout so a short timeout
cannot strand a reading. Use monotonic time. A silent tag creates no work
beyond the usual presence checks.

For example, after A, B and C report, A at one second and B at three seconds
leave the previous position visible. C at four seconds releases the group.
If C stays silent, release A and B at five seconds. A repeat from A updates
its distance without extending the deadline. Include new receiver D even
though the scheduler did not wait for it. Use that round's reporters to
set the next expectation. Distance to the closest node has no special
scheduling role.

Freeze the readings when the tracker releases a MultiFloor round. Share
that snapshot across scenarios. A queued pass cannot consume the first
report of the next round while the other receivers are still reporting. Keep the latest current
range per receiver, including newly heard receivers. Use current ranges to
initialize and only unapplied timestamps to correct an established track.
An arrival during a solve belongs to the next pass. During a lease outage
coalesce pending work to the newest released snapshot per device and discard
expired readings when processing resumes. Retry only for the tracked instance
that earned the work. A replacement with the same ID must qualify independently.
Otherwise a stale retry can publish retained coordinates for an excluded tag.

Apply map changes between location passes. Reading the configuration, solving
and constructing the report use one map generation. Mixing new receiver
coordinates with old floors and noise settings can corrupt the track after
the timestamp has been consumed. Publishing and writing history may proceed
while the next configuration loads. If a tracking recheck interrupts publication
after a locator has committed movement, keep the attributes pending for that
device. On the next eligible pass publish the latest coordinates once, even
if the device stayed still in the same room. A locator can already have
advanced its movement threshold before the broker saw the change.

## Measurement and floor evidence

A missing receiver fades after a five-second reporting cycle. Its last
range remains part of the estimate. Do not inject it again as a fresh
measurement or move the point merely because the clock advanced. After
five seconds, exponentially relax the uncertainty reduction along its
range direction with a two-second time constant. About 8% remains after
ten seconds. Represent the most recent correction per receiver by a vector
equal to the Kalman gain times the measurement standard deviation.
Its outer product represents the part of the posterior covariance associated
with that range's noise. Use this bounded contribution as the scale for
forgetting so one late report cannot undo an entire high-uncertainty prediction.
At initialization divide one unit of variance among the seed directions.
Transport each vector through subsequent prediction and correction steps.
Newer observations attenuate that reduction where they constrain the same
direction. Project the fade through silence and apply
only the elapsed increment when a new reading arrives. Replace the receiver's
stored contribution on a new report. Keep distance order stable and multiply the
rank weight by the remaining fraction. Reordering the whole group when
one receiver gets old would change every other receiver's precision.
Apply the same decay to the influence of each range on the initial choice
of floor. The presence timeout remains independent.

Maintain an extended Kalman position estimate and covariance for each bounded
floor. Use a single unrestricted estimate without floor bounds. Model motion as
a random walk. Uncertainty grows with elapsed time, without extrapolating an
old velocity through a dropout. Use slower vertical motion within each floor.
Combine range variance, distance-dependent error and age in measurement noise.
A moving tag can have high recent distance variance even as it arrives beside a
receiver. Bound that contribution by the square of the observed range plus the
noise floor. Use the configured rank weights as relative precision with a 10%
minimum so distant receivers still constrain the estimate. Limit the effect of
large innovations. Receiver geometry enters through the range derivative.
Parallel directions cannot establish precise depth.

Keep vertical estimates inside their own floor. In a bounded floor, let height
drift toward a typical carried-device height (one metre above the floor, capped
at mid-height) over ten seconds. Otherwise ambiguous ranges can pin two competing
estimates against opposite sides of the same ceiling, leaving them unable to
distinguish a real ascent. Treat this as a weak prior.

Score competing floors on how well they predict new ranges before incorporating
them. A wall can bias several consecutive reports from one receiver. Give
that receiver's next floor log likelihood weight `1 − exp(−interval / 3 s)`
and a new receiver full weight. The integrated evidence of a rapid burst
then depends on its duration, so a chatty receiver cannot overwhelm slower
peers. Retain evidence over twelve seconds to cover two ordinary five-second
report cycles and allow independent receivers time to support a real switch.
Cap individual evidence and forget old odds to allow a real change.
Require a two-unit log likelihood lead for two seconds and favorable
observations from three distinct receivers within six seconds. Count from
each observation's own timestamp. Giving coordinates to two receivers on
reload cannot turn their ten-second-old distances into two new votes. A single bad
scan or a frequently reporting receiver must not move a device upstairs.
A real ascent with consistent new measurements must eventually
win. Averaging the two heights could put the device in the ceiling.

Prefer the room enclosing the filtered position on the selected floor. If
there is none, check the other active floors whose height interval contains
that same Z, in floor ID order. A split level can have two floor plans at the
same height. An arbitrary tie between their filters must not erase a room.
Report the enclosing room and its own floor together. This spatial lookup
does not switch the filter or borrow a room from a different height. Publish that
same point without a second smoothing pass. Report uncertainty as a relative
confidence score, never as a calibrated probability. Draw the horizontal
uncertainty ellipse from the selected filter covariance, including sparse passes.
A larger receiver count alone does not establish accuracy.

## Noise model

For elapsed seconds `dt` and expected speed `v` (at least 0.1 m/s), add
`dt × (v² + process_noise)` to each horizontal variance and 12% of that to
vertical variance. With at least three recent receiver comparisons, use
their range changes to estimate motion. Divide each absolute change by
the range standard deviation including reported variance. Use the second
largest change to scale the speed-squared term from zero at one standard
deviation to full at two. This allows one noisy link while requiring
corroboration to accelerate. When two receivers report early (within
four seconds), allow at least one tenth of the speed-squared term. The
normal five-second cycle can have jitter, but several early reports can
signal slow movement even when each change is below the noise floor.
Keep the full allowance with sparse coverage,
where a quiet range can conceal sideways travel. Prefer comparisons from
the last six seconds. If there are fewer than three, use the last eleven
seconds instead. Allow up to eleven seconds between the two reports of a
comparison. This covers one skipped five-second cycle plus jitter. A single
missed report should not force a still tag to full motion noise. This
lookback estimates motion only, without reapplying any range.

When two consecutive ranges from the same receiver are
within one metre and agree within one measurement standard deviation, use
only process noise for that update's drift. Require both a reporting interval
and a latest sample age of at most six seconds. The metre bounds the ambiguity
of a close range. Agreement alone at a distant receiver still allows substantial
sideways movement. Restore the speed allowance on departure or loss of that
evidence. Never reduce the uncertainty projected through silence.

A new, uncorroborated short range from another receiver cannot displace
this evidence. Choose the shortest range among the corroborated pairs.
Keep its drift rule and variance bound on passes with only fresh reports from
peers, without applying the old measurement or its floor score again.
Ease this extra constraint linearly from full strength at five seconds
to zero at six seconds. A new report that breaks the pair removes the
constraint immediately. Passes without fresh measurements still project
uncertainty through silence.

A linearized range update only reduces uncertainty along the receiver direction.
Near a receiver the curvature of the range sphere matters. A 30 cm range
cannot leave several metres of sideways uncertainty. For a stable close range,
bound each principal variance after the correction by the expected squared
radius (range squared plus measurement variance). This limits how much a
distant report can pull sideways without assigning the receiver's position
to the tag or counting the range twice.

Apply measurements in timestamp order. A distance received at the start of a
round can describe a different position by the time the group is complete.
Use its age in seconds at release to account for possible travel, including
any extra delay before the solve. At range `d`, use `max(0.1, measurement_noise) + (0.18d)²
+ (v × age)² + min(distance_variance, d² + 0.1)` before rank weighting.
These defaults express uncertainty in square metres. Beyond three predicted
standard deviations, inflate the innovation variance and cap the residual's
contribution to the floor score. Decay score differences with a twelve-second time
constant and cap the deficit at eight so a long stay cannot lock the floor.

## Scale, configuration and diagnostics

Fit only position at initialization. Predict every range as geometric distance in
metres, with scale one for initialization, floor scores, updates and diagnostics.
A scale learned from a noisy first scan can bias the entire track. Changing scale
at handoff can move a stationary tag even when its ranges stay the same.

A floor defined by two XY corners has fixed height zero. Equal Z bounds likewise
pin the estimate at that height. Ignore inverted bounds. After configuration
reload, apply new filtering and rank weights on the next measurement. Reconcile
floor models with the active map, preserving unchanged estimates and consumed
timestamps so a settings edit cannot replay old measurements.
Validate the entire map before updating live floors, rooms or nodes. A room
point missing its Y coordinate rejects the reload and leaves the previous map
usable. Otherwise a partial update could hide a floor from the next solve.

Distinguish current receiver count from measurements actually applied. If one
of four receivers updates, show four current readings and one applied range.
If none updates, show a [retained estimate](retained-track.png) without a new
fit or residuals. Project confidence and the horizontal ellipse to the time of
the pass. Ten seconds without a new range increases uncertainty because the
tag may have moved. Keep the estimate at measurement time so repeated passes
cannot count that interval twice when a new range arrives.
The ellipse describes the selected floor model only,
excludes uncertainty about other floors and makes no calibrated coverage claim.

## Other locators and publication

Rank current, established positive-confidence primary scenarios before explicit
nearest node, then retained placements. Within a group use smoothed probability,
confidence and configured order. Exclude other groups from motion updates.
If MultiFloor wins, its point drives the device. When another locator wins,
use the highest-confidence eligible non-range estimate for the device filter.
A stationary candidate is eligible. A retained estimate is not a new measurement.
Nadaraya-Watson can retain its prior room at zero confidence with one matching
reading. Anchors override reported position but use actual sightings for presence.
Publish a changed best scenario even without movement in the same room.

## Verification

- [End-to-end presence tests](../tests/ESPresense.Companion.Tests/Services/SparseReadingPresenceTests.cs)
  exercise cold start, 4 → 3 → 4, one receiver, expiry and recovery.
- [Range tests](../tests/ESPresense.Companion.Tests/Locators/RangeTrackerTests.cs)
  measure stationary drift, motion, uncertainty, repeated samples, outliers,
  transient wrong-floor evidence and sustained floor changes with known truth.
- Replay each spread survey stop from a cold start for 120 seconds at
  five-second intervals, sampling its reported means and standard deviations.
  Count wrong-floor samples and room transitions. Pair that test with simulated
  ascents and descents under persistent receiver errors. A tracker that never
  switches can look stable at rest while failing every real crossing.
- Compare identical captured receiver readings with the previous multilateration
  baseline. For a moving beacon record independent room observations, receiver
  coverage, wrong-floor samples and room agreement. Separate normal coverage
  from simulated dropout. A successful handoff alone cannot validate accuracy.
