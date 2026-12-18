# Can a short walkthrough improve receiver calibration?

**Proposal for [#1868](https://github.com/ESPresense/ESPresense-companion/issues/1868).**
First measure what Companion can learn from existing anchors. Then find the
smallest useful set of places a person can mark with a tracked phone or tag.
Success means better positions at places the calibration never saw, within an
amount of effort people will repeat. Keep today's link optimizer unchanged
throughout the experiment.

The first deliverable is a **coverage report and an offline comparison**.
No robot, hand-edited survey file, new locator or automatic settings writes
are required. A home with no usable known positions keeps working as today.

## Collect a pilot with today's Calibrate page

1. **Inventory existing anchors.** Use the [anchor report](../src/Optimizers/AnchorFit.cs)
   from #1877. Check that each device is still at its configured location.
   Count distinct locations, eligible receivers per location and gaps by floor.
   A hundred observations of one stationary tag still describe one place.
2. **Choose a route.** Start with a familiar floor and a device already visible
   to several receivers. Pick recognizable points such as a desk corner, a
   doorway and a shelf. Vary distances to receivers. Reserve separate landmarks
   for checking accuracy before looking at any results. Record the receiver
   layout, exclusions and incumbent offsets and absorption for the session.
3. **Record one stop at a time.** In the device's Calibrate page, select the
   floor, set height above the floor and drag the marker to the actual position.
   Set the device down, choose **Start recording**, wait 15 seconds, then
   **Stop** and **Export JSON** before starting the next recording. Starting
   again replaces a stopped in-memory session. Keep the device still until
   stopped. Leave **Anchor here** and device calibration settings alone.
4. **Repeat at the check points** in a separate pass. If possible repeat with a
   second tracked device. Log elapsed time including setup, retries and walking.
   Exports contain device identifiers and home geometry. Keep them local and
   share aggregate results by default.

Use the existing [replay command](../tests/ESPresense.Companion.Simulation/ReplayCli.cs)
to establish the as-captured baseline for each file.

```sh
dotnet run --project tests/ESPresense.Companion.Simulation -- replay capture.json --locator all
```

The command currently accepts per-node absorption. Comparing offset changes
also requires reconstructing raw readings and replaying the proposed offsets.
A device capture alone cannot reproduce a contemporaneous node-link cycle.
Save its diagnostics and settings separately if comparing a link proposal.

## Make collection practical

If the pilot shows useful coverage, reuse the [map and recording controls](../src/ui/src/lib/DeviceCalibration.svelte)
and [capture service](../src/Services/DeviceCaptureService.cs) for an optional
**Collect here** action. Eliminate the per-stop downloads.

- Ask the user to confirm the marker, floor and height. Never promote the
  locator's estimate or a room correction to an exact known position.
- Start a fresh 15-second window on confirmation. Show distinct eligible
  receivers and fresh report counts live. Cancel on a marker, floor or device
  change. Keep travel time and cached readings outside the window.
- Show a concrete result such as “Saved kitchen table. Four receivers heard
  it.” With too little evidence, explain why and offer a retry or another
  location. Suggest an area near an underrepresented receiver. Count distinct
  usable places and show which receivers still lack coverage.
- Save locally only on explicit collection. Support review, undo by sample ID,
  deletion and export. Keep recording, anchoring, applying RSSI@1m and changing
  receiver settings independent. A failed save must leave prior samples intact.

## What counts as a usable stop?

| Input | Treatment |
| --- | --- |
| Existing anchor | Use eligible validation observations at its confirmed position. Preserve the existing anchor report. |
| Manual stop | Keep sample ID, session, device alias, source, UTC interval, floor, x/y and absolute z in metres, plus receiver counts, mean raw RSSI and spread. Convert height to absolute z once. |
| Optional survey import | Accept the raw per-node RSSI map and floor/x/y/z from [#1753](https://github.com/ESPresense/ESPresense-companion/pull/1753). Mark missing timing or counts unknown. Report these samples separately from human captures. |

For version 2 captures compute `raw = rssi - rxOffset` per message using the
offset at capture. For example, −68 dBm with a −3 dB offset means −65 dBm raw.
Skip unknown offsets and invalid values. Never adjust an already raw import.
Keep only readings inside a confirmed stationary interval. Flag truncated
captures and layout changes for review.

Use placed, stationary, calibration-enabled receivers serving the spot's floor
with finite positive 3D distances. Respect device exclusions too. Require three
distinct eligible receivers. For the pilot, compare one versus three fresh
reports per receiver and report how many stops each rule drops. Track rejection
reasons so a failed walkthrough teaches us what to fix.

Group repeat visits by floor and 0.25 m x/y grid cell. Average within each
visit before combining repeats. Separate devices' signal levels. Keep all visits
and devices at one landmark on the same side of every split, including any
co-located anchor. Review nearby cells for duplicate landmarks. Never count
a training location as independent validation.

## Decide whether to bring back Spot Fit

1. **Test the collection budget.** Downsample the existing robot survey to
   one, two and three stops per room across several fixed seeds. Where timed
   data exists, restrict each stop to 15 seconds. Perturb training markers by
   0.25, 0.5 and 1 m while preserving evaluation truth. Label simulations
   separately and repeat with real walkthroughs in different homes.
2. **Compare on identical unseen locations.** Evaluate current settings, the
   available link proposal and an offline spot fit. Keep an untouched final
   check route separate from any data used to select a proposal. Report median
   and p90 position error in metres, correct-room rate where labels exist,
   missing fixes, coverage by floor and time spent. Weight locations equally.
   Include homes where no proposal was possible.
3. **Make a go/no-go decision.** Find the smallest budget that repeatedly
   lowers median error without worsening p90, room accuracy or fix coverage
   across independent walkthroughs. Publish paired results per home and the
   fraction that had enough data. If only dense surveys work, keep anchor
   reporting and park Spot Fit. A lower signal residual alone is insufficient.

## Deferred optimizer design

These are hypotheses to replay from the original stack. No configuration
switch or live optimizer ships with this spec.

- **[#1879](https://github.com/ESPresense/ESPresense-companion/pull/1879) · Taught locations.**
  Combine eligible anchors and independent taught locations for reporting.
  Use stable floor and cell IDs for splitting. Under the default links judge,
  report every usable spot.
- **[#1880](https://github.com/ESPresense/ESPresense-companion/pull/1880) · Spot Fit.**
  Reserve roughly a third of taught locations for judging using stable FNV-1a
  hashing. Require four remaining fit spots and three fit spots per fitted
  receiver after filtering. Fit receiver offsets and absorption within limits
  by minimizing within-spot disagreement in
  `raw + offset + 10 × absorption × log10(distance)`, with a weak prior toward
  the absorption midpoint. Preserve mean offset per connected receiver group.
  Scale changes together within each parameter to cap a step at 3 dB and 0.20
  respectively. Verify caps and mean after rounding. Leave txRef unchanged.
- **[#1878](https://github.com/ESPresense/ESPresense-companion/pull/1878) · Spot judge.**
  Compare all proposals on the same held-out spots and independent anchors.
  Require at least four, RMS gain ≥ 0.1 dB and
  `(wins − losses) / sqrt(wins + losses) ≥ 2` excluding ties. Four judge spots
  need four wins. Check mean offset shift ≤ 2 dB in magnitude and link RSSI
  RMSE degradation ≤ 1 dB using RSSI residuals separately from today's ranging
  RMSE in metres. Hold on insufficient evidence. Try named dry runs first.

With no anchors, eight usable locations are the theoretical minimum for the
old four-plus-four split. A hash split can still leave too few on either side.
Measure how often that happens before promising a number of stops to users.
The original #1880 replay improved held-out RMS from 5.78 to 5.10 dB on one
survey rig. The open question is whether a person can get better positions
with a few minutes of effort.
