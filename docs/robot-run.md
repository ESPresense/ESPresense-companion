# Robot run for a PR

For each PR that can change a device's position or room, drive a robot vacuum carrying a beacon
around the same route and post [one block of results](#the-block). Report absolute numbers so
maintainers can compare PRs without driving the route twice. This complements the
[simulated baseline](accuracy.md) with real radio conditions.

Run this for changes to locators, weighting, filtering, smoothing, room and floor assignment,
distances, calibration or the optimizer. Skip UI-only, docs and build changes.

## What to measure

Record what Home Assistant receives from Companion and what the robot reports through Surveyor.
Use **one MQTT subscriber** so all messages and stop markers share an arrival clock.

| Topic | Payload | Purpose |
| --- | --- | --- |
| `espresense/companion/{id}` | Room name, bare floor name or `not_home` | Right room, room changes, time unplaced |
| `espresense/companion/{id}/attributes` | JSON with `x`, `y`, `z`, `confidence`, `best_scenario`, `last_seen` and optional `error` | Position error, wrong floor, jitter, anchor accuracy |
| `{run}/MapData/map-data` | Surveyor JSON with `robot.position.x` and `robot.position.y` | Robot position |
| `{run}/events` | Stop number and event | Dwell boundaries |
| `espresense/devices/{id}/+` | Raw node readings | Diagnostics only |

Use `GET /api/device/{id}/explain` only to investigate a surprising result. Polling can miss
room changes between samples. Solve errors come from the Companion log. Use only the published
`error` attribute for [anchor accuracy](#anchor-diagnostics).

## Before the run

- Keep the route, stop order, beacon and mount, stationary device list, install configuration,
  frame transform, timing and scoring rules fixed. Give the series a new name if any change.
  Record the calibration, any optimizer changes and time of day for each run.
- Keep a private route file with numbered targets, including the dock, and the room polygons
  and floor bounds. Fit the conversion from robot map units to floorplan metres using map
  geometry. Fitting it to RSSI would hide the errors being measured.
- Check that the robot is docked, charged, free of errors and available. If it is busy, stuck
  or low on battery, report **not run**. Check the beacon is secure, doors are in their usual
  positions and the stationary tags will stay put.
- For an authorized alpha test, label the PR `alpha`, wait for the deployment to succeed and
  confirm the running commit with `scripts/alpha status`. The `Alpha / request` check only
  requests the swap. Allow 10 minutes for the filters to warm up.
- Save the Companion log covering the run, starting before the first move. For a container,
  use `docker logs --timestamps --follow --since 0s "$container" > companion.log 2>&1`
  on the host. Keep logs, configuration, route and captures private.

## Manual capture

Use the standalone `ha_pose_bridge.py` from the private
[Surveyor checkout](https://github.com/ESPresense/surveyor) for the duration of the run.
It needs Python 3 with `paho-mqtt` 2.x and read access to the Home
Assistant map camera's `vacuum_position`. No installed service or Home Assistant app is needed.

In a fresh private directory, put the beacon ID and stationary device IDs in `ids`, one per
line. Use the IDs from the published topics. Include anchors for diagnostics and unanchored
stationary tags for stability. Save the expected anchor IDs separately in a fixed order so
even silent anchors have a place in the results. If collecting [anchor exports](#anchor-diagnostics),
start those captures now.

Use Bash with the Mosquitto clients installed. Set `broker` (hostname), `ha_url` (base URL),
`camera` (map entity ID) and `surveyor` (checkout directory). Export `HA_TOKEN` privately.
The example assumes a trusted local broker on port 1883. Use the install's normal broker
credentials and keep them out of shell history.

Run this in the shell you will use to mark stops. The columns are Unix time, retained flag,
topic and payload. Split on the first three spaces only, since room names can contain spaces.

```bash
umask 077
run=surveyor/run-$(date +%s)
pose=$run/MapData/map-data
events=$run/events
topics=(-t "$pose" -t "$events")
while read -r id || [[ -n "$id" ]]; do
  [[ -n "$id" ]] || continue
  topics+=(-t "espresense/companion/$id" -t "espresense/companion/$id/attributes"
           -t "espresense/devices/$id/+")
done < ids
mosquitto_sub -h "$broker" -F '%U %r %t %p' "${topics[@]}" > capture.txt &
sub=$!
python3 -u "$surveyor/ha_pose_bridge.py" --ha-url "$ha_url" --entity "$camera" \
  --broker "$broker" --mqtt-topic "$pose" > bridge.log 2>&1 &
bridge=$!
mark() {
  mosquitto_pub -h "$broker" -t "$events" -m "$1" || return 1
  for attempt in {1..25}; do
    grep -Fq " 0 $events $1" capture.txt && return 0
    sleep 1
  done
  echo "Missing marker: $1" >&2
  return 1
}
```

1. Check `capture.txt` for each device's state, live beacon attributes (flag 0), readings from
   at least four nodes and a pose that matches the dock. The bridge polls every 5 s and repeats
   the last known pose roughly every 10 s. The payload has no map timestamp, sequence number
   or heartbeat flag. An unchanged position in a new message cannot prove the map is current.
2. In the same shell, run `mark "run start"` before leaving the dock. Drive to each numbered
   stop using travel only. Check that the reported position changes from the previous stop.
   Once stopped, wait for a pose within 0.25 m of the target.
   Run `mark "01 start" && sleep 62 && mark "01 end"`. Keep the robot still until
   `mark` confirms that `01 end` appears in `capture.txt`. If any marker fails, abort the
   run and stop the recorders. Use each marker only once per run.
   The extra 2 s allow for differences in marker delivery time. Only the first 60 s after
   the recorded start count toward settling and scoring.
   During seconds 20–60, [verify the position independently](#verifying-a-stop).
   Use the corresponding number at each stop. Mark a missed target with `mark "01 missed"`.
   Return to the dock and use the same command with the final stop number.
3. Run `mark "run end"`. Verify that the end marker reached the file. Stop both processes
   with the commands below, including on an aborted run. Stop log collection too.

   ```bash
   kill "$bridge" "$sub"
   wait "$bridge" "$sub" || true
   ```

4. If using [optional anchor replay](#anchor-diagnostics), export the captures now.
   Recheck the running commit. Unless keeping the image for a soak, remove the `alpha` label,
   wait for pending deployments to finish, run `scripts/alpha off` and verify the release with
   `scripts/alpha status`. Removing the label prevents another push from redeploying the PR.
5. Score the saved files and post the block. Keep the original files for diagnosis.

### Verifying a stop

For **each** stop, including the dock, save one fresh position observation made during the
40 s scoring window. Use a robot map frame whose source timestamp advances into that window
and whose coordinates match the captured pose. MQTT arrival times and the time Home Assistant
was polled cannot establish when the robot measured its position.

If the map lacks a reliable frame timestamp or stops updating while stationary, measure the
robot's centre against fixed floorplan reference marks during the window. Convert that reading
and the captured pose to the same frame and require agreement within 0.25 m. Record the stop
number, observation time, source and measured position privately alongside `capture.txt`.
Discard the stop if neither method verifies it or if the readings disagree.

## Scoring

Reject a run if the image changed, the subscriber disconnected, the run markers are missing
or the beacon came loose. If the robot moved 2 m and the beacon readings barely changed,
check the mount before trusting the capture.

Require [position verification](#verifying-a-stop) and stop markers at least 60 s apart.
Check the last pose at or before the start and every update through the first 60 s.
Discard the stop if the initial pose is missing, the position changes, the robot misses
the target or the pose goes silent for more than 30 s, including at the edges. Ignore heading.
Use the first 20 s to settle and score exactly the following 40 s. Convert the measured pose
to the floorplan to find the true room and floor. Never substitute the requested destination.

Reconstruct each device's state and attributes in arrival order.

- Use the first state (including a retained value, flag 1) as the starting value. Count only
  subsequent changes. Ignore retained attributes for scoring. They can predate a `not_home`
  transition if the next attributes publish failed before the capture began.
- Start with no usable coordinates. Clear them whenever the state value changes, including
  transitions to `not_home`. A room or floor state must be followed by a valid live attributes
  message (flag 0) before coordinates become usable. Never backfill the preceding interval.
  In a valid attributes object, read each omitted `x`, `y` or `z` as zero.
- Weight values by the time they remain current inside the window. A live fix can carry
  forward while the state stays unchanged. A bare floor can have a valid position but
  does not count as a room. Count state changes even while coordinates are unavailable.
- A stationary tag can go the entire run without a live attributes update. Exclude tags with
  no usable coordinate intervals from jitter only. Keep their state changes and time unplaced.
  Report the excluded count and use `not measured` if no tags qualify for jitter.
- Record the share of the beacon's window with usable coordinates. Report incomplete coverage
  and keep unplaced time in the right-room denominator. Never turn an absent fix into zero
  error. A valid stop with no usable coordinates has no distance error score and counts
  as a room miss. For example, if eight of ten valid stops are correct and the other two
  have no fixes, report **8 of 10** for right room. Do not declare an improvement from
  reduced coverage.

| Row | Definition |
| --- | --- |
| Stops scored | Valid stops with usable coordinates, out of the route total. List omitted stop numbers by reason (invalid dwell or no fix) |
| Position coverage | Seconds with usable beacon coordinates across valid dwells divided by their total scored seconds |
| Median error | Median over scored stops of each stop's time-weighted median horizontal error |
| Worst 10% | Time-weighted 90th percentile of horizontal error pooled across scored stops |
| Right room | For each valid stop, total the time with both the correct room and usable coordinates. Count a hit only above 20 of 40 seconds. Divide hits by all valid stops, including those with no fix |
| Wrong floor | Share of usable beacon time with `z` in the bounds of a different floor |
| Near-node error | Median horizontal error for the dock stop, if scored |
| Room changes per device-hour | For stationary tags, count every state value change, including transitions to and from a floor or `not_home`. Divide by total tag-hours between run markers |
| Time not placed | Share of those tag-hours with `not_home` or a bare floor name |
| Stationary jitter | For each tag with usable fixes, take the time-weighted median 3D distance from its coordinate-wise median position over those intervals. Report the median across tags and how many lacked fixes |
| Anchor error | Median of the per-anchor time-weighted medians of `error`. Include [coverage](#anchor-diagnostics) or report `not measured` |
| Solve errors | Count locator error entries in the log between run markers, including `Error in MultiScenarioLocator`, `Error finding location` and `Locator error`. Report `not measured` if logs are incomplete |

### Anchor diagnostics

An anchor's published coordinates are pinned to its configured position. Comparing the two
would always give zero. On [builds that support anchor error](https://github.com/ESPresense/ESPresense-companion/pull/1945),
`error` in the same attributes message gives the 3D distance in metres from the filtered
position to the anchor. The locators run normally. To keep a reference tag out of calibration,
turn off **Use for calibration** before starting the series.

For each anchor, start without an error value. Read the capture in order, including preflight.
Ignore retained attributes. A live attributes message with `best_scenario` equal to `Anchored`
and a finite, nonnegative `error` sets the current value. Zero is valid. Any other live
attributes message or a change of state clears it until the next valid update. An absent
field can mean a fallback or no fix. The payload cannot distinguish those cases.

Between `run start` (inclusive) and `run end` (exclusive), weight each value by how long
it was current. Updates are change-driven, so counting messages would overweight bursts
of movement. Take the time-weighted median for each anchor with coverage,
then the median across those anchors. If none qualify, report `not measured`.

Report the number of anchors with coverage out of the fixed list and the percentage of the
run covered for each, in list order without IDs. Include the number of live error updates
during the run. A steady value can cover the whole run without a new message. There is no
fixed reporting interval from which to infer packet loss. For example, if a 600 s run has
a first valid error at 300 s on one anchor and none on the other, the row could read
`1.2 m (1/2 anchors, coverage [50%, 0%], 1 update)`. Compare only anchors with coverage in
both runs and flag any loss of coverage. On builds without the field, report `not measured`
and mark coverage unavailable.

For a separate offline comparison, use Companion's capture API for each anchor. Check
`GET /api/device/{id}/capture` first to avoid replacing an existing recording. Before the tour,
`POST` to `/api/device/{id}/capture/start`, then `POST` the known position in metres as JSON
(`x`, `y`, `z`, `floor`) to `/api/device/{id}/capture/position`. After the tour and **before
restoring the release**, `POST` to `/api/device/{id}/capture/stop` and save
`GET /api/device/{id}/capture/export` as a private JSON file. Reject truncated exports or ones
missing nodes, messages or positions.

```bash
dotnet run --project tests/ESPresense.Companion.Simulation -- replay anchor.json
```

Run the same export and locator on both builds. The replay command requires the exported JSON.
It measures horizontal error with a fresh device per fix. It cannot reproduce
live room changes or measure 3D anchor error.

## The block

Post only aggregate results. Keep room names, node and device IDs, MAC addresses, hostnames
and the underlying files private. The numbers below illustrate the format using the earlier
trial with a 50 s dwell, a missed target included and `/explain` polling. Exclude this trial
from the MQTT series.

```markdown
<!-- robot-run v1 -->
### Robot run

| | |
| --- | --- |
| Commit | `36613e6` |
| Route | `trial/route-1`, 10 stops |
| Stops scored | 10 of 10 |
| Position coverage | not measured |
| Median error | 1.94 m |
| Worst 10% | 4.28 m |
| Right room | 5 of 10 |
| Wrong floor | 21% |
| Near-node error | 0.29 m |
| Room changes per device-hour | 67 (10 devices, 2.3 device-hours) |
| Time not placed | not measured |
| Stationary jitter | 0.46 m |
| Anchor error | not measured |
| Solve errors | 0 |
| Calibration | optimizer on |
| Run | 2026-12-11 06:52 to 07:08 local |
```

## Comparing PRs

Compare runs from the same series. Recompute route metrics on the stops common to both runs.
Skip a route metric if fewer than 8 of 10 stops qualify for it.

- For right room and position coverage, use every stop with a valid dwell in both runs,
  including stops with no fix.
- For median error, worst 10% and wrong floor, also require usable coordinates in both runs.

Compare near-node error separately when both runs scored the dock. Use the same stationary
tags for state metrics. Compare jitter only on tags with usable intervals in both runs.

Radio conditions and arrival heading vary. These thresholds are provisional estimates until
we have three runs of `main` on different days to measure repeatability.

| Metric | Estimated noise |
| --- | --- |
| Median error | 0.3 m |
| Worst 10% | 0.5 m |
| Right room | 2 stops |
| Wrong floor | 10 percentage points |
| Room changes per device-hour | 25% |

Flag a regression against the latest comparable `main` block if median or tail error increases,
right-room count drops or room changes increase by more than the corresponding threshold.
Any solve error is a regression. **More room flapping blocks a merge even when position error
improves.** Repeat a close result before deciding. Use the live state messages for flapping.

## Towards a check

A future check could run the same manual steps after an alpha deployment, with a private route
driver, a scorer that can reread saved files and a stored baseline. A Home Assistant app could
host Surveyor later. The manual procedure works independently of that packaging.
