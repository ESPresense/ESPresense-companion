# ESPresense Multilateration Simulator

Compares real `ILocate` implementations from `ESPresense.Companion` under controlled conditions.
Also exposes those same implementations as a stdin/stdout JSON CLI so external accuracy
harnesses (e.g. firmware QA) can call them without taking a process-level dependency on
the full Companion service stack.

## Quick Start

From the repository root:

```bash
dotnet run --project tests/ESPresense.Companion.Simulation/ESPresense.Simulation.csproj
```

Or from this directory:

```bash
cd tests/ESPresense.Companion.Simulation
dotnet run
```

## Subcommands

- (no args) — Monte-Carlo comparison across scenarios and node layouts.
- `weightings` — compare weighting schemes for the chosen locator.
- `multifloor` — multi-floor confidence regression test.
- `locate` — read one JSON solve request on stdin, write one solve result on stdout.
- `accuracy baseline` — generate the public accuracy baseline against the
  real `ILocate` and emit JSON + markdown. See [`AccuracyHarness/`](AccuracyHarness/)
  and the public doc at [`docs/accuracy.md`](../../docs/accuracy.md).
- `accuracy check` — re-run the baseline and compare against the
  checked-in `AccuracyHarness/Reports/baseline-v1.json` within ±5%
  tolerance. CI uses this as a regression guard.
- `roomreplay` — replay a raw `espresense/devices/#` MQTT capture through the
  production locator stack and record the **room label** each beacon is published
  with over time. See below and the write-up at
  [`docs/room-flip-2220.md`](../../docs/room-flip-2220.md).

### `roomreplay` CLI

`replay` scores *position* error: it solves each fix in a fresh, isolated world, which is
the right thing for accuracy and the wrong thing for a room label. The published room
comes out of `ScenarioFusion` — cross-scenario probability smoothing plus a device-level
Kalman filter — and both of those carry state between passes and both read
`DateTime.UtcNow`. So the label can only be measured by running the real pipeline, in
order, on a clock it believes.

`roomreplay` therefore replays **in real time**: message *i* is applied at
`wallStart + (tᵢ − t₀)`, so a 12-minute window takes 12 minutes. `--speed` exists but
compressing the clock breaks the 30 s staleness timeout and the Kalman `dt` at the same
time, so anything other than `1` prints a warning and is not comparable.

```bash
dotnet run --project tests/ESPresense.Companion.Simulation -- roomreplay \
  --config path/to/config.yaml --trace path/to/capture.log \
  --beacon 'iBeacon:...-10011-19641=Green' --truth Green=Kitchen \
  --from 11:00:00 --to 11:12:00 --arm baseline --out /tmp/replay --detail
```

- `--config` takes a real Companion `config.yaml`: floors, rooms, nodes and locators are
  loaded by the production `ConfigLoader`, so the geometry is the contributor's own and
  not a paraphrase of it.
- `--locators as-config|<name,name>` overrides which locators are enabled without editing
  the config, so one arm can isolate a locator with the geometry held byte-identical.
- `--truth <label>=<room>` turns on the pass/fail half of the assertion. Both halves are
  required: zero room changes *and* the right room — zero changes alone would pass a build
  that parks every tag in one room forever.
- `--ref-delta <label>=<dB>` shifts one beacon's advertised `rssi@1m` and re-derives range
  by inverting the firmware's own model **per reading**, so the correction is purely
  multiplicative and does not also bend the range curve.
- `--detail` writes one row per scenario per pass, which is what lets a flip be attributed
  to a scenario rather than guessed at.

Every reported room is read back through `DeviceReport.From`, so the `room` column is the
value that would have gone out on `espresense/companion/<id>`.

### `locate` CLI

Reads a single JSON request describing the floor, the chosen locator, the stations,
and the per-station distance measurements. Emits a single JSON solve on stdout.

```bash
dotnet run --project tests/ESPresense.Companion.Simulation -- locate \
  < tests/ESPresense.Companion.Simulation/locate-example.json
```

Request shape (snake_case):

```json
{
  "floor_bounds": [[0, 0, 0], [10, 10, 3]],
  "locator": "NelderMead",
  "stations": [
    { "id": "n0", "x": 0,  "y": 0,  "z": 1 },
    { "id": "n1", "x": 10, "y": 0,  "z": 1 },
    { "id": "n2", "x": 10, "y": 10, "z": 1 },
    { "id": "n3", "x": 0,  "y": 10, "z": 1 }
  ],
  "distances": [
    { "station_id": "n0", "distance_m": 7.07 },
    { "station_id": "n1", "distance_m": 7.07 },
    { "station_id": "n2", "distance_m": 7.07 },
    { "station_id": "n3", "distance_m": 7.07 }
  ]
}
```

This is the bundled `locate-example.json`; the four `7.07 m` distances place the
device at the floor centre `(5, 5, 1)`.

Supported `locator` values: `NelderMead`, `GaussNewton`, `BFGS`, `MLE`
(case-insensitive; `nelder-mead` and `gauss-newton` also accepted).
`NadarayaWatson` is intentionally not exposed here because it depends on
node telemetry data that an offline harness does not have.

Response shape:

```json
{
  "x": 5.0, "y": 5.0, "z": 1.0,
  "confidence": 80,
  "fixes": 4,
  "error": 0.0000,
  "iterations": 251,
  "reason_for_exit": "Converged",
  "moved": true
}
```

Exit codes: `0` solve completed (whether or not `moved` is true);
`1` the locator itself threw at runtime; `2` invalid or empty input
(malformed JSON, missing fields, unknown locator, or a `station_id` with
no matching station).

## What It Tests

### Environmental Scenarios

1. **Perfect Data (no noise)**
2. **Realistic Noise (0.5m std dev)**
3. **Heavy Noise (1.5m std dev)**
4. **Noise + Outliers (5%)**
5. **Noise + Obstacles (30% walls)**
6. **Real World (all effects)**

### Node Layouts

1. **Perimeter (8 nodes)**
2. **Grid 4x4 (16 nodes)**
3. **Sparse (4 nodes)**
4. **Collinear (bad)**

### Algorithms Compared

- **Gauss-Newton**
- **Nelder-Mead**
- **BFGS**
- **MLE**
- **Nadaraya-Watson**

### Metrics

- **Solve Rate**: % of runs where the locator returned success and a finite location.
- **Accurate <= 1.0m**: % of all runs with 2D error at or below threshold.
- 2D/3D mean and median error.
- Error spread (std dev, min, max).
- Mean computation time.

## Reproducibility and Fairness

- Each algorithm run uses a fresh `State` and `Device` (no cross-run state leakage).
- Random seed is deterministic per `(node layout, scenario)`.
- Within a given layout/scenario, every algorithm evaluates the same random sample sequence.

## Customizing

Edit `Program.cs`:

- `BaseSeed` for repeatability.
- `SuccessThresholdMeters` for the accuracy pass/fail threshold.
- `iterations` for Monte Carlo run count.
- `scenarios`, `nodeConfigs`, and `locators` arrays.

## Interpreting Results

- Use **Solve Rate** to detect stability/failure behavior.
- Use **Accurate <= threshold** and mean/median error to compare practical quality.
- High solve rate with poor accuracy indicates a solver that converges to bad estimates.
