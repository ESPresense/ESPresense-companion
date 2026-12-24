# #2220 room flip-flopping: does `multi_floor` fix it?

[ESPresense/ESPresense#2220](https://github.com/ESPresense/ESPresense/issues/2220) —
*"Room flip-flopping in vertically stacked rooms with stable XYZ"*.

The firmware repo's `PLATFORM_ROADMAP.md` has carried this position on #2220 for months:

> we haven't re-verified it against the original report ourselves, so treat this as "likely fixed on
> a new install, opt-in on an existing one," not "closed."

This document is that re-verification. Everything below is measured by replaying the reporter's own
MQTT captures through the production locator stack; nothing is inferred from reading the code.

**Answer: `multi_floor` fixes the flip, on both captures, for three of the four beacons — and does
not fix the fourth.**

On the canonical May trace, with `multi_floor` on, the per-floor locator off, and the one known
defect in the input corrected (the tags' `rssi@1m` was mis-set; see
[below](#the-may-trace-needs-its-rssi1m-corrected-first)), the Green beacon goes from 153 room
changes to **zero**, and reports Kitchen on **1208 of 1208** passes. Blue and Orange take one change
each. Yellow takes 24.

On the November capture — a calibrated install, needing no correction — Green goes from 269 room
changes in 681 s to **4**, and from 25.0% to 99.8% agreement with the room the reporter says it was
in. Orange takes 3 changes. Blue stops naming a room at all and publishes a bare floor name on 77% of
its reports. Yellow is *not* fixed: 101 changes across 11 labels, and it is the beacon the reporter
himself named as the one that went wrong when he field-tested `multi_floor`.

So "likely fixed on a new install" is now measured rather than assumed. It needs two qualifications
it did not have before: the residue on one beacon out of four is real and reproducible rather than
noise, and Blue swaps the flip for a different failure — a published floor name with no room.

## What was replayed

| | |
|---|---|
| Companion | `main` at `041cb49` (after `v2.6.9-beta.5`) |
| Tool | `dotnet run --project tests/ESPresense.Companion.Simulation -- roomreplay` |
| Geometry | the reporter's own `config.yaml`, loaded by the production `ConfigLoader` |
| Room label | read back through `DeviceReport.From`, i.e. the value that goes out on `espresense/companion/<id>` |
| Pacing | real time, 1×. Mean lateness 1–21 ms, worst 278 ms across every arm |

Real-time pacing is not a nicety. `ScenarioFusion`, each scenario's Kalman filter and the 30 s
staleness check all read `DateTime.UtcNow`, so a compressed replay measures the compression. Each
arm therefore costs its window in wall clock: 12 min for May, 11.4 min for November.

Two captures, both from the same contributor and the same house:

- **May 2026** — `mqtt_2026052711.log`, `espresense/devices/#` only, 23 302 lines, 0 malformed.
  The trace qualified as canonical for this bug by QA's earlier corpus review.
- **November 2026** — `capture.txt`, `espresense/devices/#` **and** `espresense/companion/#` on one
  clock, 62 231 lines, 0 malformed, Companion 2.6.8, plus the `config.yaml` that produced it.

The November capture is the one that can answer the question, for a reason that only became visible
once both were measured side by side. See [Why the May trace cannot answer it](#why-the-may-trace-cannot-answer-it).

## The harness reproduces the bug before it is asked to grade a fix

The November capture carries Companion's own published output, so the baseline arm is checkable
against what 2.6.8 actually did rather than against a code reading.

| Green beacon, 681 s | room changes | rooms visited |
|---|---|---|
| recorded on the wire by Companion 2.6.8 | 324 | Sitting Room, Bedroom One, Lower Ground Floor Hallway, Shower Room, Bedroom Two |
| this replay, same config, `main` | 269 | Sitting Room, Bedroom One, Lower Ground Floor Hallway, Bedroom Two |

269 against 324 changes, four of five rooms identical. Not bit-identical, and it cannot be: the
converged per-node calibration at capture time is in neither attachment, and `main` is 80-odd commits
past 2.6.8. But the failure mode, its rate and its destinations all reproduce, which is what the
no-flip assertion needs in order to mean anything when it passes.

Blue, Yellow and Orange flip among `{Dining Room, Kitchen, Bathroom}` in the baseline arm — exactly
the three rooms named in #2220.

## Results

Room changes and truth agreement are per *fusion pass*, one pass per inbound node reading, which is
what the live pipeline does per dirty-set flush. `truth%` is only defined for Green: it is the one
beacon with a reporter-stated room in either capture.

### November capture — calibrated install, 681 s

| arm | locators | Green changes | Green truth% | Blue | Yellow | Orange |
|---|---|---|---|---|---|---|
| **N-A** baseline | `nadaraya_watson` + `nearest_node` | **269** | **25.0%** | 151 | 135 | 119 |
| **N-B** | `multi_floor` + `nearest_node` | **4** | **99.8%** | 41 | 101 | 3 |

(`N-B` was run twice, before and after a fix to the harness's payload parsing; both runs give Green 4
changes and 99.4% / 99.8% truth, Yellow 101, Blue 41. The numbers quoted are the later run.)

Per-beacon detail for the `multi_floor` arm:

- **Green** — 2850 of 2857 reports say Sitting Room, which is where the reporter says it hung for the
  whole capture. 4 say Bedroom Two, 2 Lower Ground Floor Hallway. Fixed.
- **Orange** — 915 of 917 say Kitchen, three changes. Fixed, though with no stated truth to check it
  against.
- **Blue** — 41 changes, but the top label is `Ground Floor`, a bare **floor name** on 855 of 1113
  reports. That is `DeviceReport.Place` falling through: the solve landed on a floor but inside no
  room, so there is no room to publish. Not a flip; a different failure.
- **Yellow** — 101 changes across 11 labels. Not fixed.

Yellow is the result worth stopping on. The reporter wrote, of this capture:

> If you were to use this data and run through the multi_floor config the beacon that was always
> wrong when I ran the tests with multi_floor was the Yellow Beacon.

He ran `multi_floor` on hardware months ago and remembered which beacon it failed on. This replay,
driven by a capture taken under his *non*-`multi_floor` config, independently picks out the same
beacon. That is an outside confirmation of the measurement that owes nothing to our own analysis.

### May canonical trace — mis-calibrated install, 719 s

| arm | locators | `rssi@1m` | Green changes | Green truth% | Green position sd (x/y/z) |
|---|---|---|---|---|---|
| **A** baseline | `nadaraya_watson` + `nearest_node` | as logged | 153 | 21.6% | 0.66 / 0.74 / 0.54 m |
| **A2** baseline, repeat | same | as logged | 158 | 26.9% | 0.66 / 0.74 / 0.54 m |
| **B** | `multi_floor` + `nearest_node` | as logged | 66 | 0.5% | 1.30 / 1.49 / 1.74 m |
| **B2** / **B3** | same, repeats | as logged | 69 / 67 | 0.5% | 1.30 / 1.49 / 1.74 m |
| **C** | `multi_floor` + `nadaraya_watson` + `nearest_node` | as logged | 77 | 0.7% | 1.27 / 1.47 / 1.72 m |
| **D3** | `multi_floor` + `nearest_node` | corrected | **0** | **100.0%** | 0.38 / 0.63 / 0.27 m |

Blue, Yellow and Orange in the corrected arm: **1, 24 and 1** room changes, against 89, 169 and 185
in the baseline. Blue reports Kitchen on 628 of 631 passes.

Taken as logged, `multi_floor` roughly halves the change count on this trace and makes the published
label *worse*: Green names the right room on 0.5% of passes against the baseline's 21.6%, and spends
most of the trace emitting bare floor names. That arm is not measuring the locator — see below.

Corrected, `multi_floor` satisfies both halves of the assertion on the canonical trace: zero
transitions, and the right room at every single publish.

**How much of arm D3 is circular, and how much is not.** The per-beacon `rssi@1m` corrections were
fitted, in earlier QA work, against the surveyed beacon positions — so "Green lands in the Kitchen"
is partly a restatement of the fit, because Kitchen is the room at the surveyed point the fit aimed
at. The same applies to Blue. That half of the result should not be leaned on.

What was *not* fitted is stability. Nothing in the correction targets the number of room
transitions, and the arm drops Green from 153 to 0 and Orange from 185 to 1. And the correctness half
is independently available from the November capture, where the truth room is the reporter's own
statement and no fitting is involved at all: 99.8%.

### What the repeats tell you

A and A2 are the same arm run twice. Green's change count is stable (153, 158) but the split across
rooms is not: A gives Bathroom 475 / Dining Room 440 / Kitchen 261, A2 gives Dining Room 484 /
Bathroom 375 / Kitchen 325. The baseline arm is **not reproducible run to run**.

B and B2 are reproducible to within a few counts, and Yellow lands on 5 changes in both.

That difference is the mechanism, below.

## Why the baseline flips: the per-floor scenarios are mathematically identical

Every node in this contributor's config lists all three floors — which is correct for hearing, since
a node does hear through a ceiling. The consequence is that each per-floor `nadaraya_watson` scenario
sees the **same** node set with the **same** weights, and so computes the **same** position. The
scenarios differ only in which floor's polygons they look that one position up in:

| trace time | NW position (identical on all three floors) | lower_ground | ground | first |
|---|---|---|---|---|
| 11:09:40 | (1.63, 2.38, 6.89) | Dining Room | Kitchen | Bedroom Three |
| 11:10:00 | (3.02, 0.54, 4.76) | Dining Room | Kitchen | Bathroom |
| 11:11:20 | (2.99, 0.53, 4.79) | Dining Room | Kitchen | Bathroom |

Measured over Green's 1193 passes in arm A2, on the 1177 where all three per-floor scenarios are
current:

- they report the **identical confidence on 1177 of 1177 passes (100%)**
- they sit at the **identical x, y, z on 943 (80.1%)**
- the smoothed probability that decides between them differs by a **median of exactly 0**, p90
  1 × 10⁻⁶, max 1.1 × 10⁻⁴
- and the winner still lands on all three floors: Lower Ground 481, First 392, Ground 318

So the published room is picked from three candidates that agree on every measurable quantity, by a
margin of zero to one part in a million. `ScenarioFusion` runs the scenarios under `AsParallel()` and
each one's Kalman filter stamps itself from `DateTime.UtcNow`, so the microseconds between those
stamps are enough to order them — which is why the room walks the vertical stack, and why two runs of
the same arm give different splits.

`multi_floor` is a single scenario that solves in 3-D and takes the floor from its own answer. There
is no per-floor tie to break, which is why it is reproducible and why it fixes Green and Orange.

## The May trace needs its `rssi@1m` corrected first

The two captures are the same house and nearly the same config — the `locators`, `nodes`, floors and
room polygons are identical apart from one corrected Bedroom Three vertex. What changed is the
beacons' advertised `rssi@1m`:

| beacon | May `rssi@1m` | Nov `rssi@1m` | shift | May median range | Nov median range |
|---|---|---|---|---|---|
| Green | −63 | −71 | −8 dB | 10.23 m | 4.36 m |
| Blue | −59 | −71 | −12 dB | 13.37 m | 4.85 m |
| Yellow | −59 | −69 | −10 dB | 9.15 m | 6.13 m |
| Orange | −59 | −77 | −18 dB | 11.08 m | 2.84 m |

The reporter re-calibrated his tags between the two captures. In May every range in the house was
2–3× too long; the span of the whole building is about 10 m.

This barely touches the baseline arm, because Nadaraya-Watson is a distance-weighted average of *node
positions* — inflate every range by one factor and the weights hardly move. It wrecks `multi_floor`,
which is a 3-D least-squares fit that needs absolute range to be roughly right. Arm B's Green
position standard deviation is 1.3–1.7 m per axis against the baseline's 0.5–0.7 m, and the solve is
pushed into floor-with-no-room territory. Correcting the offset in arm D3 brings it to
0.27–0.63 m — tighter than the baseline.

So arm B measures the May calibration and arm D3 measures the locator. The May trace shows the bug
either way (arm A, with Green flipping to `Bathroom` exactly as reported), but it can only grade the
fix with the offset corrected.

The size of the offset is independently corroborated: the corrections QA fitted against the surveyed
points (−13.2, −18.2, −14.7, −13.2 dB for Green, Blue, Yellow, Orange) have the same sign and
magnitude as the ones the reporter went and applied to his own tags six months later (−8, −12, −10,
−18 dB). Those two numbers were arrived at with no knowledge of each other.

The firmware's range model holds across both captures:
`distance = 10^((rssi@1m − rssi) / (10·a))`, with the implied `a` at p1 3.00, median 3.07, p99 3.21
over the canonical May trace and p1 2.50, median 2.84, p99 3.19 over the November one. A single
absorption of 3.02 reproduces the logged distance only to 3.77 m worst case, so the correction is
applied by inverting each reading's own `a` rather than one figure for the trace — that keeps
`--ref-delta` a purely multiplicative change and stops it bending the range curve as well.

## Limits

- **One house, one reporter, four beacons.** Every number here comes from one contributor's install.
  It is the install #2220 was filed against, which is the point, but it is n=1.
- **Yellow is unexplained.** It is the one beacon `multi_floor` does not fix, in both captures (24
  changes corrected-May, 101 changes November) and in the reporter's own field test. This document
  does not say why, and nothing here should be read as saying #2220 is closed while that holds.
- **Only Green has a stated truth room**, and only for the November capture. Every `truth%` above is
  Green's. Blue, Yellow and Orange are reported on change count and label distribution alone, which
  can show instability but cannot show wrongness.
- **Not bit-reproducible.** The converged per-node `absorption` / `rx_adj_rssi` / `tx_ref_rssi` at
  capture time is in neither attachment, and both configs have `optimization.enabled: true`. The
  replay does not run the optimizer.
- **Node online state is faked.** The harness treats every configured node as online, because node
  telemetry is not in either capture. `nadaraya_watson` divides its coverage score by the online count
  on its floor while `multi_floor` divides by the total node count, so in a live install
  Nadaraya-Watson's confidence would sit relatively higher than it does here. That affects arm C,
  where both are enabled; it does not affect arms A, B or their November counterparts, where only one
  of the two is on.
- **`nearest_node` is starved on the May trace.** `max_distance: 10` against ranges inflated past 10 m
  leaves it with nothing to fall back to for much of that trace. It won 2 of Green's 1193 passes.
- **A room-level result only.** No assertion here is on x, y or z.

## Two corrections to QA's own earlier analysis

Both of these were QA conclusions stated more strongly than the evidence supported, and this
measurement overturns them. They are recorded here because they were used to scope this work.

**1. "Do not feed the logged `distance`; replay raw rssi and let `per_node_absorption` derive it."**
Companion has no such path. No locator reads `rssi` — `grep -n 'Rssi' src/Locators/*.cs` returns
nothing — and every locator consumes `DeviceToNode.Distance`, which is the firmware's own number
verbatim. `per_node_absorption` computes calibration proposals that are published *back to the nodes*
over MQTT; it never re-derives range locally. The logged `distance` is not a shortcut to be avoided,
it is the input Companion actually had.

The underlying worry was real, though — the ranges in the May trace genuinely are 2–3× long, and
that is exactly what breaks `multi_floor` on it. What it needed was not a different replay path but
the offset corrected on the way in (`--ref-delta`, arm D3) and a capture that never had the problem
(November). Both are now measured.

**2. "The flips are not vertical-stack neighbours, so they carry horizontal displacement."**
They are vertical-stack neighbours — of the **solved** position, not of the surveyed one. The earlier
check looked for the stack above the surveyed XY, which is a point the solver was never at. At the
solved position the stack is `{Dining Room, Kitchen, Bathroom}`, which is exactly the set #2220
reports. #2220's own framing — stable coordinates, wrong label — was right all along, and the flip is
a pure floor-selection flip.

## Reproducing this

```bash
# baseline arm, November capture
dotnet run --project tests/ESPresense.Companion.Simulation -- roomreplay \
  --config config-nov-original.yaml --trace capture.txt \
  --beacon 'iBeacon:fda50693-a4e2-4fb1-afcf-c6eb07647825-10011-19641=Green' \
  --beacon 'iBeacon:1b6295d5-4f74-4c58-a2d8-cd83ca26bdf4-3838-4949=Blue' \
  --beacon 'iBeacon:1b6295d5-4f74-4c58-a2d8-cd83ca26bdf5-3939-5050=Yellow' \
  --beacon 'iBeacon:1b6295d5-4f74-4c58-a2d8-cd83ca26bdf6-4040-5151=Orange' \
  --truth Green='Sitting Room' --arm N-A-as-config --out ./out --detail

# multi_floor arm: same geometry, locators swapped for the shipped defaults
dotnet run --project tests/ESPresense.Companion.Simulation -- roomreplay \
  --config config-nov-multifloor.yaml --trace capture.txt \
  ... --arm N-B-multifloor-only --out ./out
```

The two configs are the contributor's `config.txt` from the thread with only the `locators:` block
changed; floors, rooms, nodes and devices are byte-identical between them, so no arm can move the
geometry its ground truth comes from. The captures are the attachments on
[#2220](https://github.com/ESPresense/ESPresense/issues/2220) (`capture.txt` and `config.txt`,
2026-11-25; `mqtt_2026052711.log`, 2026-05-27). `--out` writes a per-pass timeline CSV and, with
`--detail`, a per-scenario CSV — the second is what the probability-spread numbers above come from.

Thanks to **@plackettsj1**, who supplied both captures, the ground truth, and the one annotation that
makes Yellow legible.
