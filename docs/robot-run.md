# Robot run: measured accuracy for a PR

A robot run puts a PR's image on a real install, drives a LiDAR robot vacuum carrying a beacon
around a fixed route, and posts one block of numbers to the PR. Every PR that can change where a
device is placed gets one. The numbers are absolute, so any two PRs can be compared by reading
their blocks side by side.

This complements [the simulated baseline](accuracy.md), which cannot see what real radio does.
The robot is a measuring instrument for maintainers: it supplies ground truth to a few centimetres.
Nothing in Companion depends on having one.

## What is measured: the MQTT messages

Home Assistant never sees Companion's internals. It sees two retained topics per device, and a run
scores exactly those:

| Topic | Payload | Used for |
| --- | --- | --- |
| `espresense/companion/{id}` | The room name, or the floor name when no room contains the fix, or `not_home` | Right room, room changes |
| `espresense/companion/{id}/attributes` | JSON with `x`, `y`, `z`, `confidence`, `fixes`, `best_scenario`, `last_seen` | Position error, wrong floor, jitter |

If a number in the block cannot be reproduced from a capture of those two topics plus the robot's
position (also on MQTT, see below), it does not belong in the block. `GET /api/device/{id}/explain` is a supplement: it says
why a fix came out as it did (per-scenario results, which readings were used), and it is where to
look after the block shows a problem.

Two details of the payloads matter when scoring:

- A coordinate that is exactly zero is left out of the attributes JSON. Read a missing `x`, `y` or
  `z` as 0.
- Attributes are published only while there is a position to report, so a gap in them is itself a
  result. Count it; do not skip it.

## Ground truth: Surveyor, on the same broker

[Surveyor](https://github.com/ESPresense/surveyor) publishes the robot's own position to MQTT
while it moves. Its pose bridge reads the position from Home Assistant and republishes it every
10 s, and sooner when it changes:

```
<pose topic>   {"robot": {"position": {"x": <mm>, "y": <mm>}, "angle": <degrees>}}
```

Run it for the whole tour and subscribe to its topic in the same capture. Truth and Companion's
answer then arrive through one subscriber and are stamped by one clock, in one file, and scoring
needs nothing but that file. This has been tried: a 25 s capture with the robot docked held 2 pose
messages, 25 attributes messages and 67 raw readings for the beacon.

Three limits to design around:

- **The pose lags while the robot moves**, because it comes through the vendor's cloud. Score only
  while the pose has been unchanged for 20 s, which the dwell guarantees.
- **The pose is in the robot's own frame.** Converting it to the floorplan needs a transform that
  describes a home, so it stays with the install (see Scoring).
- **A missing pose is a failed run.** If the pose topic goes quiet for more than 30 s during a
  dwell, discard that stop.

Surveyor should run as a Home Assistant add-on, the way Companion does: it already depends on Home
Assistant for the robot's position and on the same broker, and an add-on keeps the route, the
transform and the access token with the install they describe. Today it is a set of scripts run by
hand. Until the add-on exists, start the pose bridge by hand for the length of a run.

## When a PR needs one

Anything that can move a fix or change a reported room: locators, weighting, filtering and
smoothing, room and floor assignment, distance handling, calibration and the optimizer. UI-only,
docs and build changes do not.

## What must stay the same between runs

The numbers are only comparable if the run is. Change any of these and say so in the block,
because it starts a new series:

| Fixed | Why |
| --- | --- |
| The route file (stops and their order) | Error varies several-fold between stops |
| The beacon, its mount and its settings | A different transmitter is a different experiment |
| The dwell at each stop (60 s) and the settle time (20 s) | The smoothed position lags arrival |
| The install's `config.yaml` (nodes, floors, locators) | It is half of what is being measured |
| The scoring rules below | Otherwise the columns mean different things |

Two things cannot be held fixed, so the block records them instead: the calibration in force (it
drifts when the optimizer is on) and the time of day. If the optimizer accepts a change during a
run, say so.

## Procedure

1. **Put the PR on the install.** Label it `alpha` (see `CLAUDE.md`). Wait for the `alpha`
   deployment to succeed, then confirm with `scripts/alpha status` that the running commit is the
   PR's head. The `Alpha / request` check alone does not prove the swap happened.
2. **Let it warm up for 10 minutes.** A restart empties every device's readings and filter state.
3. **Check the starting conditions.** Robot docked and charged, beacon seen by at least four nodes,
   doors in their usual positions, nobody carrying the stationary devices around.
4. **Start Surveyor's pose bridge and the capture.** Subscribe to the pose topic, and to the state
   and attributes topics of the beacon and of a fixed list of devices that do not move (anchors,
   plus tags and sensors left in place), and write every message with its arrival time. Subscribe to `espresense/devices/{id}/+` for the same
   devices as well: those are the raw readings, kept for replay and never scored. Keep the capture
   running for the whole tour.

   ```bash
   mosquitto_sub -h <broker> -F '%U %t %p' -t '<pose topic>' \
     -t 'espresense/companion/<id>' -t 'espresense/companion/<id>/attributes' \
     -t 'espresense/devices/<id>/+' > capture.txt     # repeat the three -t for each device
   ```

5. **Drive the route.** For each stop: send the robot there (travel only, never a cleaning run),
   wait for it to arrive, then stay for 60 s. The robot's position is already in the capture.
   Finish with the same 60 s on the dock. Optionally poll the beacon's `/explain` during each
   dwell, for diagnosis.
6. **Score it** with the rules below.
7. **Post the block** as a PR comment and keep the raw recording.
8. **Put the release back** with `scripts/alpha off`, unless the PR is staying on for a soak.

A run takes about 20 minutes, 15 of them unattended.

### Things that invalidate a run

- **The beacon fell off.** If the robot moved 2 m or more and the beacon's readings did not
  change, discard the run.
- **A stop was not reached.** Score only stops where the robot ended within 0.25 m of the target,
  and report how many that was. Fewer than 8 of 10 is not a comparable run.
- **The image changed mid-run.** A push to a labelled PR redeploys it. Check the commit again at
  the end.
- **The route crosses a place that knocks the beacon off.** Fix the route file, which starts a new
  series.

## Scoring

Truth is the robot's position from Surveyor's pose topic, converted to floorplan coordinates with a
transform fitted from geometry (the robot's map against the room polygons). Never fit that transform from RSSI: it
would hide the errors being measured.

Every row except anchor error is computed from the captured state and attributes messages. Robot
rows use the beacon's messages from 20 s after arrival to the end of the dwell; the retained value
in force at the start of that window counts as the first one. When a stop is quiet, a position
that was published once and never changed still stands for the whole window, so weight each
message by how long it stayed current.

| Row | Definition |
| --- | --- |
| Stops scored | Stops reached, out of the route's total |
| Median error | Median over stops of each stop's median horizontal error, from `x` and `y` in the attributes |
| Worst 10% | 90th percentile of horizontal error over every scored fix |
| Right room | Stops where the state topic held the room that contains the robot for most of the window |
| Wrong floor | Share of the scored time in which `z` falls within a floor the robot is not on |
| Near-node error | Median error on the dock, which sits beside a node |
| Room changes per device-hour | Messages on the stationary devices' state topics whose value differs from the one before, divided by the device-hours captured. This is exactly the number of state changes Home Assistant records |
| Time not placed | Share of the captured time a stationary device's state was `not_home` or a bare floor name |
| Stationary jitter | Median over stationary devices of the median distance of the published position from that device's own median position |
| Anchor error | Median 3D error of the raw fit for anchors, replayed from the captured readings. The one row not taken from the published topics: an anchored device publishes its anchor's position, so its messages say nothing about the solver. See below |
| Solve errors | Locator errors logged during the run |

### Anchors need a message of their own

An anchor is a device whose true position is already known, which makes every anchor a permanent
ground-truth point that needs no robot. Companion solves a position for it and then discards the
result, publishing the anchor's configured position instead. Publishing how far the solved
position landed from the configured one, on a topic of its own so the Home Assistant attributes
contract is untouched, would move the anchor error row onto MQTT with the rest. It would also let
that row be collected for hours, not for one tour. That message does not exist yet; until it does,
anchor error comes from replay.

## The block

Post exactly this shape, so blocks can be compared by eye now and parsed by a check later. The
example is the trial run that led to this procedure. It used a 50 s dwell and scored a stop the
robot ended 0.6 m short of, and it was taken by polling `/explain`, not from the MQTT capture this
page now specifies. Treat it as an illustration of the format, not as the first entry in the
series.

```markdown
<!-- robot-run v1 -->
### Robot run

| | |
| --- | --- |
| Commit | `36613e6` |
| Route | `route-1`, 10 stops |
| Stops scored | 10 of 10 |
| Median error | 1.94 m |
| Worst 10% | 4.28 m |
| Right room | 5 of 10 |
| Wrong floor | 21% |
| Near-node error | 0.29 m |
| Room changes per device-hour | 67 (10 devices, 2.3 device-hours) |
| Time not placed | not measured |
| Stationary jitter | 0.46 m |
| Anchor error | 1.9 m (4 anchors) |
| Solve errors | 0 |
| Calibration | optimizer on |
| Run | 2026-12-11 06:52 to 07:08 local |
```

Never put anything that identifies the install in the block or anywhere else on the PR: no room,
node or device names, no ids, MAC addresses or hostnames. Refer to "a stop beside a node" or "an
upstairs anchor".

## Reading two blocks

Two runs of the same build do not give the same numbers. Radio conditions change, and the heading
the robot arrives on can alone move a fix by more than a metre. Until the repeatability is measured
(run `main` three times on different days and take the spread of each row), treat these as the
smallest differences worth acting on:

| Row | Smaller than this is noise |
| --- | --- |
| Median error | 0.3 m |
| Worst 10% | 0.5 m |
| Right room | 2 stops |
| Wrong floor | 10 points |
| Room changes per device-hour | 25% |

Replace that table with measured figures once they exist.

When two PRs are closer than that and the choice matters, replay instead of rerunning. The
capture holds every reading the locator was given (`espresense/devices/{id}/+`), so both builds
can be fed the same input and the difference is then exact. That is the tie-breaker, and it is how the first run established
that a 0.02 m difference in median error was nothing while a fourfold difference in room changes
on one device was real.

## A regression is

- median error or worst 10% worse than `main`'s latest block by more than the noise figure,
- fewer right rooms by more than the noise figure,
- more room changes per device-hour by more than the noise figure, or
- any solve errors.

More room changes is a regression even when positions are more accurate. A device that is right on
average but changes room every few seconds breaks automations.

## Towards a check

Not built yet. What it needs:

- Surveyor packaged as a Home Assistant add-on that holds the route, the transform and the
  stationary device list (they describe a home, so they stay out of this repository), publishes
  the robot's position, and can drive the route;
- the anchor message described under Scoring;
- one command that runs steps 4 to 7 and prints the block from the capture alone, so the same
  scorer can be pointed at any saved capture;
- a runner that can reach the install and the robot, triggered by the `alpha` deployment
  succeeding;
- a stored block for `main`, refreshed on a schedule, for the check to compare against;
- a rule for when the robot is busy, away from its dock or low on battery: report "not run", never
  a pass.
