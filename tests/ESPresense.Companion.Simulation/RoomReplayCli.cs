using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Simulation.Tests;
using MathNet.Spatial.Euclidean;
using ESPresense.Utils;

namespace ESPresense.Simulation;

/// <summary>
/// Replays a raw <c>espresense/devices/#</c> MQTT capture through the production locator stack and
/// records the <b>room label</b> each beacon is published with over time.
///
/// Why this exists and why it is not <see cref="ReplayCli"/>: ReplayCli scores position error with a
/// fresh, isolated world per fix. The room label is not a per-fix quantity. It comes out of
/// <see cref="ScenarioFusion"/> -- probability smoothing across scenarios and a device-level Kalman
/// filter -- both of which carry state between passes and both of which read
/// <see cref="DateTime.UtcNow"/>. So a label replay has to run the real pipeline, in order, on a
/// clock the pipeline believes.
///
/// It therefore replays <b>in real time</b> by default (<c>--speed 1</c>): message <i>i</i> is
/// applied at <c>wallStart + (t_i - t_0)</c>. Faster than real time silently breaks two things at
/// once -- the 30 s staleness timeout and the Kalman dt -- so a speed other than 1 prints a warning
/// and marks the output as not comparable.
///
/// Everything it reports is read through the production wire path
/// (<see cref="DeviceReport.From"/>), so the "room" column is the value that would have gone out on
/// <c>espresense/companion/&lt;id&gt;</c>.
///
/// Usage:
///   roomreplay --config &lt;config.yaml&gt; --trace &lt;capture.log&gt;
///              --beacon &lt;id&gt;=&lt;label&gt; [--beacon ...]
///              [--truth &lt;label&gt;=&lt;room&gt;]        ground-truth room, for the pass/fail half
///              [--locators as-config|multi_floor|&lt;name,name&gt;]
///              [--from HH:MM:SS] [--to HH:MM:SS]   window in the trace's own clock
///              [--ref-delta &lt;label&gt;=&lt;dB&gt;]        shift one beacon's advertised rssi@1m and
///                                                  re-derive range with the firmware's own model
///              [--absorption A]                    absorption that model uses (default 3.02, the
///                                                  value the #2220 nodes were measured running)
///              [--speed N] [--arm LABEL] [--out DIR] [--detail]
/// </summary>
public static class RoomReplayCli
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? configPath = null, tracePath = null, outDir = null;
        string locators = "as-config", arm = "arm";
        double speed = 1.0;
        TimeSpan? from = null, to = null;
        var beacons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var truth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var refDeltaRaw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var refDelta = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double absorption = 3.02;
        bool detail = false;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--config": configPath = Next(args, ref i); break;
                    case "--trace": tracePath = Next(args, ref i); break;
                    case "--out": outDir = Next(args, ref i); break;
                    case "--locators": locators = Next(args, ref i); break;
                    case "--arm": arm = Next(args, ref i); break;
                    case "--speed": speed = NextDouble(args, ref i); break;
                    case "--from": from = NextTime(args, ref i); break;
                    case "--to": to = NextTime(args, ref i); break;
                    case "--beacon": Pair(Next(args, ref i), beacons); break;
                    case "--truth": Pair(Next(args, ref i), truth); break;
                    case "--ref-delta": Pair(Next(args, ref i), refDeltaRaw); break;
                    case "--absorption": absorption = NextDouble(args, ref i); break;
                    case "--detail": detail = true; break;
                    default: throw new ArgumentException($"Unknown option: {args[i]}");
                }
            }

            if (configPath == null || tracePath == null) throw new ArgumentException("--config and --trace are required");
            if (!File.Exists(configPath)) throw new ArgumentException($"Config not found: {configPath}");
            if (!File.Exists(tracePath)) throw new ArgumentException($"Trace not found: {tracePath}");
            if (beacons.Count == 0) throw new ArgumentException("At least one --beacon <id>=<label> is required");
            if (speed <= 0) throw new ArgumentException("--speed must be > 0");
            if (absorption <= 0) throw new ArgumentException("--absorption must be > 0");
            foreach (var (label, raw) in refDeltaRaw)
            {
                if (!beacons.Values.Contains(label, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException($"--ref-delta names an unknown beacon label: {label}");
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dB))
                    throw new ArgumentException($"--ref-delta {label} is not a number: {raw}");
                refDelta[label] = dB;
            }
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine(ex.Message);
            stderr.WriteLine("Usage: roomreplay --config <config.yaml> --trace <capture.log> --beacon <id>=<label> [...]");
            return 2;
        }

        if (Math.Abs(speed - 1.0) > 1e-9)
            stderr.WriteLine($"WARNING: --speed {speed} compresses the clock the pipeline reads. Staleness and Kalman dt "
                             + "are wall-clock driven, so these numbers are NOT "
                             + "comparable to a real-time run.");

        // ---- config -----------------------------------------------------------------------------
        var cfgDir = Path.Combine(Path.GetTempPath(), "roomreplay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cfgDir);
        File.Copy(configPath, Path.Combine(cfgDir, "config.yaml"));
        var loader = new ConfigLoader(cfgDir);
        loader.LoadAsync().GetAwaiter().GetResult();
        var config = loader.Config;
        if (config == null) { stderr.WriteLine("Config failed to parse; see the log above."); return 2; }

        ApplyLocatorOverride(config, locators);

        var nts = new MockNodeTelemetryStore();
        var state = new State(new MockConfigLoader(config), nts);

        var enabled = state.ScenarioFactory.Enabled(config).Select(l => l.Name).ToList();

        // ---- trace ------------------------------------------------------------------------------
        var (msgs, stats) = LoadTrace(tracePath, beacons, from, to, stderr);
        if (msgs.Count == 0) { stderr.WriteLine("No beacon messages in the requested window."); return 2; }

        var unknownNodes = msgs.Select(m => m.Node).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !state.Nodes.ContainsKey(n)).ToList();

        stdout.WriteLine($"arm           : {arm}");
        stdout.WriteLine($"config        : {Path.GetFileName(configPath)}");
        stdout.WriteLine($"trace         : {Path.GetFileName(tracePath)}");
        stdout.WriteLine($"locators      : {(enabled.Count > 0 ? string.Join(", ", enabled) : "NONE (fallback)")}");
        stdout.WriteLine($"filtering     : smoothing_weight={config.Filtering.SmoothingWeight} "
                         + $"motion_sigma={config.Filtering.MotionSigma} max_velocity={config.Filtering.MaxVelocity} "
                         + $"timeout={config.Timeout}s");
        stdout.WriteLine($"window        : {msgs[0].T:HH:mm:ss} -> {msgs[^1].T:HH:mm:ss} "
                         + $"({(msgs[^1].T - msgs[0].T).TotalSeconds:0}s, {msgs.Count} beacon messages)");
        stdout.WriteLine($"lines         : {stats.Lines} read, {stats.Malformed} malformed, {stats.DeviceTopics} device topics");
        stdout.WriteLine($"stations      : {msgs.Select(m => m.Node).Distinct(StringComparer.OrdinalIgnoreCase).Count()}"
                         + (unknownNodes.Count > 0 ? $"  (NOT IN CONFIG, ignored by the locators: {string.Join(", ", unknownNodes)})" : ""));
        stdout.WriteLine($"speed         : {speed}x  (estimated wall time {(msgs[^1].T - msgs[0].T).TotalSeconds / speed / 60:0.0} min)");
        stdout.WriteLine();

        // ---- devices ----------------------------------------------------------------------------
        var devices = new Dictionary<string, Device>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, label) in beacons)
        {
            var d = new Device(id, null, TimeSpan.FromSeconds(config.Timeout)) { Track = true, Name = label };
            d.KalmanFilter.Settings = state.KalmanSettings;
            foreach (var s in state.ScenarioFactory.Create(d)) d.Scenarios.Add(s);
            state.Devices[id] = d;
            devices[id] = d;
        }

        // ---- replay -----------------------------------------------------------------------------
        var rows = new List<Row>();
        StreamWriter? detailWriter = null;
        if (detail && outDir != null)
        {
            Directory.CreateDirectory(outDir);
            detailWriter = new StreamWriter(Path.Combine(outDir, $"{Sanitize(arm)}.scenarios.csv"));
            detailWriter.WriteLine("trace_t,beacon,scenario,locator,current,confidence,probability,weighted_confidence,"
                                   + "room,floor,fixes,x,y,z,error,scale,is_best");
        }
        var t0 = msgs[0].T;
        var wall0 = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        var lastIdleTick = wall0;
        int applied = 0, skippedUnknownNode = 0;

        double maxLateMs = 0, sumLateMs = 0, modelResidual = 0;
        var absorptions = new List<double>();
        int unmodelled = 0;

        foreach (var m in msgs)
        {
            // Pace to the trace's own clock: the pipeline's staleness and Kalman dt read the wall
            // clock, so the wall clock is what has to carry the trace's intervals.
            var due = wall0.AddSeconds((m.T - t0).TotalSeconds / speed);
            while (true)
            {
                var remaining = (due - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0.5) break;
                if (DateTime.UtcNow - lastIdleTick >= TimeSpan.FromSeconds(1))
                {
                    lastIdleTick = DateTime.UtcNow;
                    foreach (var d in devices.Values)
                        if (d.LastCalculated == null || DateTime.UtcNow - d.LastCalculated.Value > d.Timeout)
                            rows.Add(Pass(d, beacons[d.Id], m.T, state, config, sw, "idle", detailWriter));
                }
                System.Threading.Thread.Sleep((int)Math.Min(20, Math.Max(1, remaining)));
            }

            // How far behind the trace's own schedule this message landed. A starved process would
            // stretch the intervals the pipeline measures, so the number goes in the output.
            var lateMs = (DateTime.UtcNow - due).TotalMilliseconds;
            if (lateMs > maxLateMs) maxLateMs = lateMs;
            sumLateMs += Math.Max(0, lateMs);

            if (!state.Nodes.TryGetValue(m.Node, out var rx) || !rx.HasLocation) { skippedUnknownNode++; continue; }
            var device = devices[m.Id];

            // Shifting the tag's advertised rssi@1m, using each reading's OWN implied absorption
            // rather than one global figure: the #2220 nodes ran 2.98-3.22, so a single constant
            // would quietly change the range curve as well as the offset. Inverting the firmware's
            // model per reading makes --ref-delta a pure multiplicative correction and nothing else.
            var implied = ImpliedAbsorption(m.Payload.RefRssi, m.Payload.Rssi, m.Payload.Distance);
            if (implied is { } a) absorptions.Add(a); else unmodelled++;

            // Fit against ONE absorption for the whole run. Unlike the per-reading inverse -- which
            // round-trips by algebra and so proves nothing -- this can fail, and that is the point:
            // it is the check on "the firmware turned rssi into distance with a single absorption".
            modelResidual = Math.Max(modelResidual,
                Math.Abs(Range(m.Payload.RefRssi, m.Payload.Rssi, 0, absorption) - m.Payload.Distance));

            if (refDelta.TryGetValue(beacons[m.Id], out var dB) && dB != 0)
                m.Payload.Distance = implied is { } ab
                    ? Range(m.Payload.RefRssi, m.Payload.Rssi, dB, ab)
                    : Range(m.Payload.RefRssi, m.Payload.Rssi, dB, absorption);

            device.Nodes.GetOrAdd(m.Node, _ => new DeviceToNode(device, rx)).ReadMessage(m.Payload);
            applied++;

            // One fusion pass per message, as the live pipeline does per dirty-set flush.
            rows.Add(Pass(device, beacons[device.Id], m.T, state, config, sw, "msg", detailWriter));
        }

        detailWriter?.Dispose();

        stdout.WriteLine($"replayed      : {applied} messages applied, {skippedUnknownNode} dropped (station not in config), "
                         + $"{rows.Count} fusion passes in {sw.Elapsed.TotalMinutes:0.0} min wall");
        stdout.WriteLine($"pacing        : mean {sumLateMs / msgs.Count:0} ms late, worst {maxLateMs:0} ms late "
                         + $"(a starved run stretches the intervals the pipeline measures)");
        absorptions.Sort();
        stdout.WriteLine($"range model   : implied absorption p1 {Pct(absorptions, 1):0.00}, median {Pct(absorptions, 50):0.00}, "
                         + $"p99 {Pct(absorptions, 99):0.00} over {absorptions.Count} readings ({unmodelled} too near 1 m to invert); "
                         + $"one absorption of {absorption} reproduces the logged distance to {modelResidual:0.00} m worst case");
        if (refDelta.Count > 0)
            stdout.WriteLine($"rssi@1m shift : {string.Join(", ", refDelta.Select(kv => $"{kv.Key} {kv.Value:+0.0;-0.0} dB"))} "
                             + "(applied by inverting each reading's own absorption, so the correction is purely multiplicative)");
        stdout.WriteLine();

        Report(rows, beacons, truth, config, arm, stdout);

        if (outDir != null)
        {
            Directory.CreateDirectory(outDir);
            var csv = Path.Combine(outDir, $"{Sanitize(arm)}.csv");
            using var w = new StreamWriter(csv);
            w.WriteLine("arm,trace_t,beacon,room,floor,best_scenario,confidence,fixes,x,y,z,trigger");
            foreach (var r in rows)
                w.WriteLine(string.Join(",", arm, r.TraceT.ToString("HH:mm:ss.fff"), r.Beacon, Csv(r.Room), Csv(r.Floor),
                    Csv(r.BestScenario), r.Confidence, r.Fixes,
                    F(r.X), F(r.Y), F(r.Z), r.Trigger));
            stdout.WriteLine($"timeline      : {csv}");

            var json = Path.Combine(outDir, $"{Sanitize(arm)}.summary.json");
            File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(Summaries(rows, beacons, truth), new JsonSerializerOptions { WriteIndented = true }));
            stdout.WriteLine($"summary       : {json}");
        }

        return 0;
    }

    // ---- one fusion pass, read back through the production wire path -----------------------------

    private static Row Pass(Device d, string label, DateTime traceT, State state, Config config, Stopwatch sw, string trigger,
        TextWriter? detail = null)
    {
        var fusion = ScenarioFusion.Update(d, config.Filtering, DateTime.UtcNow);
        var report = DeviceReport.From(d, fusion.Best, config.Gps);
        var loc = report.Location ?? new Point3D(double.NaN, double.NaN, double.NaN);

        // Per-scenario state, so a flip can be attributed rather than guessed at: with every node
        // listing every floor, the per-floor scenarios see the same nodes and should agree on
        // everything except which floor's rooms they look the answer up in.
        if (detail != null)
            foreach (var s in d.Scenarios)
                detail.WriteLine(string.Join(",", traceT.ToString("HH:mm:ss.fff"), label, Csv(s.Name), Csv(s.LocatorName),
                    s.Current ? 1 : 0, s.Confidence, s.Probability.ToString("0.######", CultureInfo.InvariantCulture),
                    s.WeightedConfidence.ToString("0.######", CultureInfo.InvariantCulture),
                    Csv(s.Room?.Name), Csv(s.Floor?.Name), s.Fixes,
                    F(s.Location.X), F(s.Location.Y), F(s.Location.Z),
                    s.Error?.ToString("0.######", CultureInfo.InvariantCulture),
                    s.Scale?.ToString("0.######", CultureInfo.InvariantCulture),
                    ReferenceEquals(s, fusion.Best) ? 1 : 0));
        return new Row(traceT, label, report.State, d.Floor?.Name, report.BestScenario, report.Confidence,
            report.Fixes, loc.X, loc.Y, loc.Z, trigger);
    }

    private sealed record Row(DateTime TraceT, string Beacon, string Room, string? Floor, string? BestScenario,
        int? Confidence, int? Fixes, double X, double Y, double Z, string Trigger);

    // ---- reporting -------------------------------------------------------------------------------

    private static void Report(List<Row> rows, Dictionary<string, string> beacons, Dictionary<string, string> truth,
        Config config, string arm, TextWriter stdout)
    {
        stdout.WriteLine($"{"beacon",-8} {"passes",7} {"changes",8} {"rooms",6} {"truth",-18} {"truth%",7} {"sdX",6} {"sdY",6} {"sdZ",6}");
        stdout.WriteLine(new string('-', 92));
        foreach (var s in Summaries(rows, beacons, truth))
        {
            stdout.WriteLine($"{s.Beacon,-8} {s.Passes,7} {s.RoomChanges,8} {s.DistinctRooms,6} "
                             + $"{s.TruthRoom ?? "-",-18} {(s.TruthRoom == null ? "-" : $"{s.TruthMatchPct:0.0}"),7} "
                             + $"{s.SdX,6:0.000} {s.SdY,6:0.000} {s.SdZ,6:0.000}");
        }
        stdout.WriteLine();

        foreach (var s in Summaries(rows, beacons, truth))
        {
            stdout.WriteLine($"{s.Beacon}: " + string.Join("  ", s.RoomCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
            if (s.TruthRoom != null)
            {
                var verdict = s.RoomChanges == 0 && s.TruthMatchPct >= 100 ? "PASS"
                    : s.RoomChanges == 0 ? "FAIL (steady, wrong room)"
                    : "FAIL (flips)";
                stdout.WriteLine($"{s.Beacon}: no-flip assertion vs truth \"{s.TruthRoom}\" -> {verdict}");
            }
        }
        stdout.WriteLine();
    }

    private static List<Summary> Summaries(List<Row> rows, Dictionary<string, string> beacons, Dictionary<string, string> truth)
    {
        var result = new List<Summary>();
        foreach (var label in beacons.Values.Distinct(StringComparer.Ordinal))
        {
            var mine = rows.Where(r => r.Beacon == label).ToList();
            if (mine.Count == 0) continue;
            var counts = mine.GroupBy(r => r.Room).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var changes = mine.Zip(mine.Skip(1)).Count(p => p.First.Room != p.Second.Room);
            truth.TryGetValue(label, out var truthRoom);
            var placed = mine.Where(r => !double.IsNaN(r.X)).ToList();
            result.Add(new Summary(label, mine.Count, changes, counts.Count, counts, truthRoom,
                truthRoom == null ? 0 : 100.0 * mine.Count(r => r.Room == truthRoom) / mine.Count,
                Sd(placed.Select(r => r.X)), Sd(placed.Select(r => r.Y)), Sd(placed.Select(r => r.Z)),
                mine.Count(r => r.Room == DeviceReport.NotHome)));
        }
        return result;
    }

    private sealed record Summary(string Beacon, int Passes, int RoomChanges, int DistinctRooms,
        Dictionary<string, int> RoomCounts, string? TruthRoom, double TruthMatchPct,
        double SdX, double SdY, double SdZ, int NotHome);

    private static double Sd(IEnumerable<double> xs)
    {
        var v = xs.ToList();
        if (v.Count == 0) return double.NaN;
        var mean = v.Average();
        return Math.Sqrt(v.Sum(a => (a - mean) * (a - mean)) / v.Count);
    }

    // ---- trace loading ---------------------------------------------------------------------------

    private sealed record Msg(DateTime T, string Id, string Node, DeviceMessage Payload);

    private readonly record struct TraceStats(int Lines, int Malformed, int DeviceTopics);

    /// <summary>
    /// Reads a <c>mosquitto_sub</c> capture of <c>espresense/devices/&lt;id&gt;/&lt;node&gt;</c>. Handles both
    /// timestamp styles seen on #2220: <c>-F '%I ...'</c> (ISO 8601, 1 s resolution) and the
    /// <c>YYYY-MM-DD HH:MM:SS.ffffff</c> form of the May 2026 logs.
    /// </summary>
    private static (List<Msg>, TraceStats) LoadTrace(string path, Dictionary<string, string> beacons,
        TimeSpan? from, TimeSpan? to, TextWriter stderr)
    {
        var msgs = new List<Msg>();
        int lines = 0, malformed = 0, deviceTopics = 0;

        foreach (var line in File.ReadLines(path))
        {
            lines++;
            if (line.Length == 0) continue;

            var sp1 = line.IndexOf(' ');
            if (sp1 <= 0) { malformed++; continue; }
            var stamp = line.Substring(0, sp1);
            var rest = line.Substring(sp1 + 1);

            // The May logs put a space between date and time; the ISO form does not.
            if (!stamp.Contains('T') && rest.Length > 0 && char.IsDigit(rest[0]))
            {
                var sp1b = rest.IndexOf(' ');
                if (sp1b <= 0) { malformed++; continue; }
                stamp = stamp + " " + rest.Substring(0, sp1b);
                rest = rest.Substring(sp1b + 1);
            }

            var sp2 = rest.IndexOf(' ');
            if (sp2 <= 0) { malformed++; continue; }
            var topic = rest.Substring(0, sp2);
            var payload = rest.Substring(sp2 + 1);

            if (!topic.StartsWith("espresense/devices/", StringComparison.Ordinal)) continue;
            deviceTopics++;

            var tail = topic.Substring("espresense/devices/".Length);
            var slash = tail.LastIndexOf('/');
            if (slash <= 0) { malformed++; continue; }
            var id = tail.Substring(0, slash);
            var node = tail.Substring(slash + 1);
            if (!beacons.ContainsKey(id)) continue;

            if (!DateTime.TryParse(stamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
            { malformed++; continue; }

            var tod = t.TimeOfDay;
            if (from is { } f && tod < f) continue;
            if (to is { } tt && tod > tt) continue;

            // JsonDefaults.MqttRead is the boundary the Companion itself reads node reports with
            // (MqttPayload.Deserialize). Deserializing DeviceMessage any other way silently drops
            // rssi@1m and rxAdj, because its names are System.Text.Json attributes.
            DeviceMessage? dm;
            try { dm = JsonSerializer.Deserialize<DeviceMessage>(payload, JsonDefaults.MqttRead); }
            catch (JsonException) { malformed++; continue; }
            if (dm == null) { malformed++; continue; }

            msgs.Add(new Msg(t, id, node, dm));
        }

        if (malformed > 0) stderr.WriteLine($"NOTE: {malformed} malformed lines skipped.");
        // The capture is already in wire order; OrderBy is stable so same-second records keep it.
        return (msgs.OrderBy(m => m.T).ToList(), new TraceStats(lines, malformed, deviceTopics));
    }

    // ---- option plumbing -------------------------------------------------------------------------

    /// <summary>
    /// <c>as-config</c> leaves the file alone. Anything else is the exact set to enable, so an arm can
    /// isolate one locator without hand-editing the contributor's config (and drifting the geometry
    /// with it).
    /// </summary>
    private static void ApplyLocatorOverride(Config config, string spec)
    {
        if (spec.Equals("as-config", StringComparison.OrdinalIgnoreCase)) return;

        var want = new HashSet<string>(spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        var l = config.Locators;
        l.NadarayaWatson.Enabled = want.Contains("nadaraya_watson");
        l.NelderMead.Enabled = want.Contains("nelder_mead");
        l.Bfgs.Enabled = want.Contains("bfgs");
        l.Mle.Enabled = want.Contains("mle");
        l.MultiFloor.Enabled = want.Contains("multi_floor");
        l.NearestNode.Enabled = want.Contains("nearest_node");

        var known = new[] { "nadaraya_watson", "nelder_mead", "bfgs", "mle", "multi_floor", "nearest_node" };
        var unknown = want.Where(w => !known.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Unknown locator(s): {string.Join(", ", unknown)}");
    }

    private static void Pair(string raw, Dictionary<string, string> into)
    {
        var eq = raw.LastIndexOf('=');
        if (eq <= 0 || eq == raw.Length - 1) throw new ArgumentException($"Expected <key>=<value>, got: {raw}");
        into[raw.Substring(0, eq)] = raw.Substring(eq + 1);
    }

    private static string Next(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"Missing value for {args[i]}");
        return args[++i];
    }

    private static double NextDouble(string[] args, ref int i)
    {
        var name = args[i];
        var raw = Next(args, ref i);
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            throw new ArgumentException($"Invalid number for {name}: {raw}");
        return v;
    }

    private static TimeSpan NextTime(string[] args, ref int i)
    {
        var name = args[i];
        var raw = Next(args, ref i);
        if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var v))
            throw new ArgumentException($"Invalid time for {name} (want HH:MM:SS): {raw}");
        return v;
    }

    /// <summary>
    /// The firmware's range model. <paramref name="dB"/> shifts the tag's advertised <c>rssi@1m</c>,
    /// which is the one parameter #2220's corpus is known to have wrong (ESPA-570 fitted -13 to
    /// -18 dB per beacon against the surveyed points).
    /// </summary>
    private static double Range(double refRssi, double rssi, double dB, double absorption)
        => Math.Max(0.1, Math.Pow(10, (refRssi + dB - rssi) / (10.0 * absorption)));

    /// <summary>
    /// The absorption the firmware must have used to turn this reading's rssi into this reading's
    /// distance. Null when the inverse is undefined: distance at or below zero, or exactly 1 m
    /// (log10 d = 0, where any absorption fits).
    /// </summary>
    private static double? ImpliedAbsorption(double refRssi, double rssi, double distance)
    {
        if (distance <= 0) return null;
        var log = Math.Log10(distance);
        // Readings within a few cm of 1 m divide by ~0 and return absurd absorptions. Reporting the
        // min and max of this quantity over a whole trace is therefore meaningless; percentiles and
        // this guard are what make the figure say something about the firmware.
        if (Math.Abs(log) < 0.02) return null;
        var a = (refRssi - rssi) / (10.0 * log);
        return a > 0 && double.IsFinite(a) ? a : null;
    }

    /// <summary>Percentile of an already-sorted list; NaN when empty.</summary>
    private static double Pct(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return double.NaN;
        if (sorted.Count == 1) return sorted[0];
        var rank = p / 100.0 * (sorted.Count - 1);
        int lo = (int)Math.Floor(rank), hi = (int)Math.Ceiling(rank);
        return lo == hi ? sorted[lo] : sorted[lo] + (rank - lo) * (sorted[hi] - sorted[lo]);
    }

    private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.####", CultureInfo.InvariantCulture);
    private static string Csv(string? v) => v == null ? "" : v.Contains(',') ? "\"" + v + "\"" : v;
    private static string Sanitize(string v) => string.Concat(v.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-'));
}
