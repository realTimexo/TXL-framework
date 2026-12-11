#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TxlRuntime;

// ShiftTracker library: turns marker measurements (position, size, angle, ...) into a stable gear and drives keyboard / vJoy output.
//   train  : shiftTrain / shiftRecord collect several measurements per gear
//   detect : shiftFeed (one measurement per camera frame) / shiftLost (marker not found)
//   decide : weighted distance to every trained gear, feature smoothing, hysteresis, confirm frames, lost-frame handling
//   output : modes v1 (tap), v2 (hold while in gear), hold (keep the last gear), with full release on change / stop / exit

public sealed record TxlShiftOutput(string Kind, int Key, int Device, int Button);

public sealed record TxlShiftDecision(string Gear, string Previous, bool Changed, string Raw, double Confidence, double Distance, string Status, string PreviousStatus);

public sealed class TxlShiftTracker
{
    public const string Neutral = "N";
    public const int MaxSamplesPerGear = 500;
    private static readonly Regex GearName = new("^[A-Za-z0-9]{1,8}$", RegexOptions.CultureInvariant);

    private readonly object sync = new();
    private readonly List<string> featureNames = new() { "x", "y" };
    private double[] weights = { 1, 1 };
    private readonly Dictionary<string, List<double[]>> samples = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, (double[] Mean, double[] Sigma)>? model;
    private double[]? smoothed, last;
    private string gear = Neutral, candidate = Neutral, status = "untrained";
    private int candidateCount, lostCount;
    private double confidence, distance;
    private string raw = Neutral;
    private string? recordGear; private int recordRemaining, recordDone; private TaskCompletionSource<int>? recordSignal;

    public string Name { get; }
    public string Mode { get; private set; } = "v2";
    public double Smooth { get; private set; } = 0.35;
    public int Confirm { get; private set; } = 3;
    public int LostFrames { get; private set; } = 8;
    public double MaxDistance { get; private set; } = 4;
    public double Hysteresis { get; private set; } = 0.15;
    public double MinSpread { get; private set; } = 2;
    public int PulseMs { get; private set; } = 40;
    public int GapMs { get; private set; }

    // Output side (managed by the engine under Output).
    public readonly SemaphoreSlim Output = new(1, 1);
    public readonly List<TxlShiftOutput> Held = new();
    public bool OutputEnabled = true;
    public readonly Dictionary<string, List<TxlShiftOutput>> Maps = new(StringComparer.OrdinalIgnoreCase);
    public string? GearRoutine, StatusRoutine;

    public TxlShiftTracker(string name, string mode = "v2") { Name = name; SetOption("mode", mode); }

    public static string CheckGear(string text)
    {
        text = text.Trim();
        if (!GearName.IsMatch(text)) throw new InvalidOperationException($"'{text}' is not a gear name. Use 1-8 letters or digits, for example 1, 2, R or N.");
        return text.ToUpperInvariant();
    }

    public int FeatureCount { get { lock (sync) return featureNames.Count; } }
    public string Gear { get { lock (sync) return gear; } }
    public string Status { get { lock (sync) return status; } }
    public (string Gear, double Confidence, string Raw, double Distance, string Status) Snapshot() { lock (sync) return (gear, confidence, raw, distance, status); }

    // ----- configuration -----------------------------------------------------------------------------------------

    /// <summary>Feature specs are `name` or `name*weight`, for example x, y*2, size*0.5. Changing them clears all training.</summary>
    public void SetFeatures(IReadOnlyList<string> specs)
    {
        if (specs.Count < 1 || specs.Count > 8) throw new InvalidOperationException("A tracker needs 1 to 8 features.");
        var names = new List<string>(); var w = new List<double>();
        foreach (var spec in specs)
        {
            var parts = spec.Split('*', 2, StringSplitOptions.TrimEntries);
            if (!Regex.IsMatch(parts[0], "^[A-Za-z_][A-Za-z0-9_]{0,23}$")) throw new InvalidOperationException($"'{parts[0]}' is not a valid feature name.");
            var weight = 1.0;
            if (parts.Length == 2 && (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out weight) || weight < 0 || weight > 1000 || double.IsNaN(weight))) throw new InvalidOperationException($"Feature weight '{parts[1]}' must be a number from 0 to 1000.");
            if (names.Contains(parts[0], StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException($"Feature '{parts[0]}' is listed twice.");
            names.Add(parts[0]); w.Add(weight);
        }
        if (w.Sum() <= 0) throw new InvalidOperationException("At least one feature needs a weight above 0.");
        lock (sync) { featureNames.Clear(); featureNames.AddRange(names); weights = w.ToArray(); samples.Clear(); model = null; ResetState(); }
    }

    public void SetOption(string option, string value)
    {
        double Number(double min, double max)
        {
            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || double.IsNaN(n) || n < min || n > max)
                throw new InvalidOperationException($"{option} must be a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}.");
            return n;
        }
        lock (sync)
        {
            switch (option.Trim().ToLowerInvariant())
            {
                case "mode":
                    var mode = value.Trim().ToLowerInvariant();
                    if (mode is not ("v1" or "v2" or "hold")) throw new InvalidOperationException("mode must be v1 (tap), v2 (hold while in gear) or hold (keep the last gear).");
                    Mode = mode; break;
                case "smooth": Smooth = Number(0, 0.95); break;
                case "confirm": Confirm = (int)Number(1, 60); break;
                case "lostframes": case "lost": LostFrames = (int)Number(0, 1000); break;
                case "maxdistance": case "distance": MaxDistance = Number(0.1, 100); break;
                case "hysteresis": Hysteresis = Number(0, 0.9); break;
                case "minspread": case "spread": MinSpread = Number(0.001, 1_000_000); model = null; break;
                case "pulse": PulseMs = (int)Number(0, 2000); break;
                case "gap": GapMs = (int)Number(0, 1000); break;
                default: throw new InvalidOperationException($"Unknown tracker option '{option}'. Use mode, smooth, confirm, lostFrames, maxDistance, hysteresis, minSpread, pulse or gap.");
            }
        }
    }

    // ----- training ----------------------------------------------------------------------------------------------

    public int AddSample(string gearName, double[] values)
    {
        lock (sync) return AddSampleLocked(CheckGear(gearName), values);
    }

    private int AddSampleLocked(string gearName, double[] values)
    {
        CheckCount(values);
        if (!samples.TryGetValue(gearName, out var list)) samples[gearName] = list = new List<double[]>();
        list.Add((double[])values.Clone());
        if (list.Count > MaxSamplesPerGear) list.RemoveAt(0);
        model = null;
        return list.Count;
    }

    public void ClearSamples(string? gearName)
    {
        lock (sync) { if (gearName is null) samples.Clear(); else samples.Remove(CheckGear(gearName)); model = null; }
    }

    public int SampleCount(string? gearName)
    {
        lock (sync) return gearName is null ? samples.Values.Sum(l => l.Count) : samples.TryGetValue(CheckGear(gearName), out var l) ? l.Count : 0;
    }

    public IReadOnlyList<string> Gears() { lock (sync) return samples.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(); }

    /// <summary>Collects the next `count` measurements that arrive through Feed as samples for `gearName`.</summary>
    public TaskCompletionSource<int> BeginRecord(string gearName, int count)
    {
        lock (sync)
        {
            if (recordSignal is not null) throw new InvalidOperationException($"Tracker '{Name}' is already recording samples.");
            recordGear = CheckGear(gearName); recordRemaining = count; recordDone = 0;
            return recordSignal = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public int EndRecord() { lock (sync) { var done = recordDone; recordRemaining = 0; recordGear = null; recordSignal = null; return done; } }

    private void CheckCount(double[] values)
    {
        if (values.Length != featureNames.Count) throw new InvalidOperationException($"Tracker '{Name}' has {featureNames.Count} feature(s) ({string.Join(", ", featureNames)}) but {values.Length} value(s) were given.");
        foreach (var v in values) if (double.IsNaN(v) || double.IsInfinity(v)) throw new InvalidOperationException("Measurements must be finite numbers.");
    }

    // ----- classification ----------------------------------------------------------------------------------------

    private Dictionary<string, (double[] Mean, double[] Sigma)> Model()
    {
        if (model is not null) return model;
        var built = new Dictionary<string, (double[], double[])>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, list) in samples)
        {
            if (list.Count == 0) continue;
            var n = featureNames.Count; var mean = new double[n]; var sigma = new double[n];
            for (var i = 0; i < n; i++)
            {
                mean[i] = list.Average(s => s[i]);
                var std = Math.Sqrt(list.Average(s => (s[i] - mean[i]) * (s[i] - mean[i])));
                sigma[i] = Math.Max(std, Math.Max(MinSpread, 0.01 * Math.Abs(mean[i])));
            }
            built[name] = (mean, sigma);
        }
        return model = built;
    }

    /// <summary>Weighted RMS distance to every trained gear, in units of each feature's spread. 1 = about one typical spread away.</summary>
    public Dictionary<string, double> Distances(double[] values)
    {
        lock (sync) return DistancesLocked(values);
    }

    private Dictionary<string, double> DistancesLocked(double[] values)
    {
        CheckCount(values);
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var total = weights.Sum();
        foreach (var (name, (mean, sigma)) in Model())
        {
            double sum = 0;
            for (var i = 0; i < values.Length; i++) { var z = (values[i] - mean[i]) / sigma[i]; sum += weights[i] * z * z; }
            result[name] = Math.Sqrt(sum / total);
        }
        return result;
    }

    /// <summary>One-shot classification without touching the tracker state: best gear (or N when too far), its distance and a 0..1 confidence.</summary>
    public (string Gear, double Distance, double Confidence) Classify(double[] values)
    {
        lock (sync) return ClassifyLocked(DistancesLocked(values));
    }

    private (string Gear, double Distance, double Confidence) ClassifyLocked(Dictionary<string, double> distances)
    {
        if (distances.Count == 0) return (Neutral, double.PositiveInfinity, 0);
        var ordered = distances.OrderBy(d => d.Value).ToList();
        var best = ordered[0]; var closeness = Math.Clamp(1 - best.Value / MaxDistance, 0, 1);
        var margin = ordered.Count > 1 && ordered[1].Value > 1e-9 ? Math.Clamp(1 - best.Value / ordered[1].Value, 0, 1) : 1;
        return (best.Value <= MaxDistance ? best.Key : Neutral, best.Value, closeness * margin);
    }

    // ----- live decision -----------------------------------------------------------------------------------------

    public TxlShiftDecision Feed(double[] values)
    {
        lock (sync)
        {
            CheckCount(values);
            var previousGear = gear; var previousStatus = status;
            lostCount = 0; last = (double[])values.Clone();
            if (recordRemaining > 0 && recordGear is not null)
            {
                AddSampleLocked(recordGear, values); recordDone++;
                if (--recordRemaining == 0) recordSignal?.TrySetResult(recordDone);
            }
            if (smoothed is null || Smooth <= 0) smoothed = (double[])values.Clone();
            else for (var i = 0; i < smoothed.Length; i++) smoothed[i] = Smooth * smoothed[i] + (1 - Smooth) * values[i];
            var distances = DistancesLocked(smoothed);
            if (distances.Count == 0) { status = "untrained"; return Make(previousGear, previousStatus, false); }
            status = "tracking";
            var (best, bestDistance, conf) = ClassifyLocked(distances);
            // Hysteresis: the current gear is only left when another gear is clearly closer.
            if (gear != Neutral && best != gear && distances.TryGetValue(gear, out var currentDistance) && currentDistance <= MaxDistance && bestDistance >= currentDistance * (1 - Hysteresis)) best = gear;
            raw = best; confidence = conf; distance = bestDistance;
            var changed = Decide(best);
            return Make(previousGear, previousStatus, changed);
        }
    }

    /// <summary>The marker was not found in this frame. After `lostFrames` such frames the tracker reports "lost" and (except in hold mode) falls back to neutral.</summary>
    public TxlShiftDecision Lost()
    {
        lock (sync)
        {
            var previousGear = gear; var previousStatus = status; var changed = false;
            if (Model().Count == 0) status = "untrained";
            else if (++lostCount > LostFrames)
            {
                status = "lost"; smoothed = null; raw = Neutral; confidence = 0;
                changed = Decide(Neutral);
            }
            return Make(previousGear, previousStatus, changed);
        }
    }

    private bool Decide(string wanted)
    {
        if (Mode == "hold" && wanted == Neutral && gear != Neutral) { candidate = gear; candidateCount = 0; return false; }
        if (wanted == gear) { candidate = wanted; candidateCount = 0; return false; }
        if (wanted == candidate) candidateCount++; else { candidate = wanted; candidateCount = 1; }
        if (candidateCount < Confirm) return false;
        gear = wanted; candidateCount = 0;
        return true;
    }

    private TxlShiftDecision Make(string previousGear, string previousStatus, bool changed)
        => new(gear, previousGear, changed, raw, confidence, double.IsInfinity(distance) ? -1 : distance, status, previousStatus);

    private void ResetState() { gear = candidate = raw = Neutral; candidateCount = lostCount = 0; smoothed = null; confidence = distance = 0; status = "untrained"; }

    /// <summary>Back to neutral with no smoothing history. Training is kept.</summary>
    public void Reset() { lock (sync) { ResetState(); if (Model().Count > 0) status = "tracking"; } }

    // ----- save / load -------------------------------------------------------------------------------------------

    public string Export()
    {
        lock (sync)
        {
            var root = new JsonObject
            {
                ["features"] = new JsonArray(featureNames.Select((n, i) => (JsonNode)new JsonObject { ["name"] = n, ["weight"] = weights[i] }).ToArray()),
                ["settings"] = new JsonObject { ["mode"] = Mode, ["smooth"] = Smooth, ["confirm"] = Confirm, ["lostFrames"] = LostFrames, ["maxDistance"] = MaxDistance, ["hysteresis"] = Hysteresis, ["minSpread"] = MinSpread, ["pulse"] = PulseMs, ["gap"] = GapMs }
            };
            var gears = new JsonObject();
            foreach (var (name, list) in samples) gears[name] = new JsonArray(list.Select(s => (JsonNode)new JsonArray(s.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray())).ToArray());
            root["gears"] = gears;
            var maps = new JsonObject();
            foreach (var (name, outputs) in Maps)
                maps[name] = new JsonArray(outputs.Select(o => o.Kind == "key" ? (JsonNode)new JsonObject { ["key"] = o.Key } : new JsonObject { ["device"] = o.Device, ["button"] = o.Button }).ToArray());
            root["maps"] = maps;
            return root.ToJsonString();
        }
    }

    public void Import(string json)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(json); } catch (Exception) { throw new InvalidOperationException("shiftImport needs the JSON that shiftExport produced."); }
        if (parsed is not JsonObject root || root["features"] is not JsonArray features || root["gears"] is not JsonObject gears) throw new InvalidOperationException("shiftImport needs the JSON that shiftExport produced.");
        var specs = features.Select(f => $"{f?["name"]?.GetValue<string>()}*{(f?["weight"]?.GetValue<double>() ?? 1).ToString(CultureInfo.InvariantCulture)}").ToList();
        SetFeatures(specs);
        if (root["settings"] is JsonObject settings)
            foreach (var (key, value) in settings) if (value is not null) SetOption(key, value.ToString());
        foreach (var (name, list) in gears)
            if (list is JsonArray rows)
                foreach (var row in rows)
                    if (row is JsonArray cells) AddSample(name, cells.Select(c => c!.GetValue<double>()).ToArray());
        lock (sync)
        {
            if (root["maps"] is JsonObject maps)
            {
                Maps.Clear();
                foreach (var (name, list) in maps)
                    if (list is JsonArray items)
                        Maps[CheckGear(name)] = items.Select(i => i!["key"] is { } k ? new TxlShiftOutput("key", k.GetValue<int>(), 0, 0) : new TxlShiftOutput("button", 0, i["device"]!.GetValue<int>(), i["button"]!.GetValue<int>())).ToList();
            }
        }
    }
}

public sealed partial class TxlEngine
{
    private const int MaxTrackers = 8;
    private readonly ConcurrentDictionary<string, TxlShiftTracker> trackers = new(StringComparer.OrdinalIgnoreCase);

    private TxlShiftTracker Tracker(IReadOnlyList<string> args, int index)
    {
        var name = host.ResolveValue(Arg(args, index)).Trim();
        return trackers.TryGetValue(name, out var tracker) ? tracker : throw new InvalidOperationException($"Tracker '{name}' does not exist. Create it with shiftNew = {name}.");
    }

    private double[] Measurements(TxlShiftTracker tracker, IReadOnlyList<string> args, int first)
    {
        var values = new double[args.Count - first];
        for (var i = first; i < args.Count; i++)
        {
            var text = host.ResolveValue(args[i]).Trim();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i - first])) throw new InvalidOperationException($"'{text}' is not a number (measurement {i - first + 1} of tracker '{tracker.Name}').");
        }
        return values;
    }

    private async Task<bool> TryExecuteShiftAsync(string op, IReadOnlyList<string> args, CancellationToken ct)
    {
        string R(int i) => host.ResolveValue(Arg(args, i)).Trim();
        switch (op.ToLowerInvariant())
        {
            case "shiftnew":
            {
                var name = R(0);
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_-]{0,31}$")) throw new InvalidOperationException("A tracker name must start with a letter and use letters, digits, _ or -.");
                if (!trackers.ContainsKey(name) && trackers.Count >= MaxTrackers) throw new InvalidOperationException($"At most {MaxTrackers} trackers can exist at once.");
                if (trackers.TryRemove(name, out var old)) await ShiftReleaseAsync(old, ct).ConfigureAwait(true);
                trackers[name] = new TxlShiftTracker(name, args.Count > 1 ? R(1) : "v2");
                return true;
            }
            case "shiftdelete":
            {
                var t = Tracker(args, 0); trackers.TryRemove(t.Name, out _); await ShiftReleaseAsync(t, ct).ConfigureAwait(true); return true;
            }
            case "shiftfeatures": { var t = Tracker(args, 0); var specs = Enumerable.Range(1, args.Count - 1).Select(R).ToList(); await ShiftChangeAsync(t, () => t.SetFeatures(specs), ct).ConfigureAwait(true); return true; }
            case "shiftset":
            {
                var t = Tracker(args, 0); var option = R(1); var value = R(2);
                if (option.Equals("mode", StringComparison.OrdinalIgnoreCase)) await ShiftChangeAsync(t, () => t.SetOption(option, value), ct).ConfigureAwait(true);
                else t.SetOption(option, value);
                return true;
            }
            case "shiftmapkey":
            {
                var t = Tracker(args, 0); var gear = TxlShiftTracker.CheckGear(R(1));
                var outputs = R(2).Split('+', StringSplitOptions.TrimEntries).Select(k => new TxlShiftOutput("key", TxlKeys.Parse(k), 0, 0)).ToList();
                lock (t.Maps) { if (!t.Maps.TryGetValue(gear, out var list)) t.Maps[gear] = list = new List<TxlShiftOutput>(); list.AddRange(outputs); }
                return true;
            }
            case "shiftmapbutton":
            {
                var t = Tracker(args, 0); var gear = TxlShiftTracker.CheckGear(R(1));
                var output = new TxlShiftOutput("button", 0, IntArg(args, 2, "vJoy device number", 1, 16), IntArg(args, 3, "vJoy button number", 1, 128));
                lock (t.Maps) { if (!t.Maps.TryGetValue(gear, out var list)) t.Maps[gear] = list = new List<TxlShiftOutput>(); list.Add(output); }
                return true;
            }
            case "shiftmapclear":
            {
                var t = Tracker(args, 0);
                lock (t.Maps) { if (args.Count > 1) t.Maps.Remove(TxlShiftTracker.CheckGear(R(1))); else t.Maps.Clear(); }
                return true;
            }
            case "shifttrain": { var t = Tracker(args, 0); t.AddSample(R(1), Measurements(t, args, 2)); return true; }
            case "shifttrainclear":
            {
                var t = Tracker(args, 0); var which = args.Count > 1 ? R(1) : null;
                await t.Output.WaitAsync(ct).ConfigureAwait(true);
                try
                {
                    t.ClearSamples(which);
                    var active = t.Gear;
                    if (t.SampleCount(null) == 0 || (active != TxlShiftTracker.Neutral && t.SampleCount(active) == 0)) { await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true); t.Reset(); }
                }
                finally { t.Output.Release(); }
                return true;
            }
            case "shiftsamples":
            {
                var t = Tracker(args, 0); var gear = R(1);
                SetOut(Arg(args, 2), t.SampleCount(gear.Equals("all", StringComparison.OrdinalIgnoreCase) ? null : gear).ToString(CultureInfo.InvariantCulture));
                return true;
            }
            case "shiftrecord":
            {
                var t = Tracker(args, 0); var gear = R(1);
                var count = IntArg(args, 2, "sample count", 1, TxlShiftTracker.MaxSamplesPerGear);
                var timeout = OptionalIntArg(args, 3, "record timeout", 10_000, 100, 600_000);
                var signal = t.BeginRecord(gear, count);
                try { await signal.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout), ct).ConfigureAwait(true); }
                catch (TimeoutException) { }
                finally { var added = t.EndRecord(); if (args.Count > 4) SetOut(args[4], added.ToString(CultureInfo.InvariantCulture)); }
                return true;
            }
            case "shiftfeed":
            {
                var t = Tracker(args, 0); var values = Measurements(t, args, 1);
                TxlShiftDecision decision;
                await t.Output.WaitAsync(ct).ConfigureAwait(true);
                try { decision = t.Feed(values); await ApplyShiftOutputAsync(t, decision, ct).ConfigureAwait(true); }
                finally { t.Output.Release(); }
                FireShiftEvents(t, decision); return true;
            }
            case "shiftlost":
            {
                var t = Tracker(args, 0); TxlShiftDecision decision;
                await t.Output.WaitAsync(ct).ConfigureAwait(true);
                try { decision = t.Lost(); await ApplyShiftOutputAsync(t, decision, ct).ConfigureAwait(true); }
                finally { t.Output.Release(); }
                FireShiftEvents(t, decision); return true;
            }
            case "shiftgear":
            {
                var s = Tracker(args, 0).Snapshot();
                SetOut(Arg(args, 1), s.Gear);
                if (args.Count > 2) SetOut(args[2], TxlImageOps.Fmt(s.Confidence));
                if (args.Count > 3) SetOut(args[3], s.Raw);
                if (args.Count > 4) SetOut(args[4], TxlImageOps.Fmt(s.Distance));
                return true;
            }
            case "shiftstatus": SetOut(Arg(args, 1), Tracker(args, 0).Status); return true;
            case "shiftoutput":
            {
                var t = Tracker(args, 0); var on = ParseOnOff(R(1), "shiftOutput");
                await t.Output.WaitAsync(ct).ConfigureAwait(true);
                try
                {
                    t.OutputEnabled = on;
                    if (!on) await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true);
                    else if (t.Mode != "v1" && t.Gear != TxlShiftTracker.Neutral) await PressShiftAsync(t, t.Gear, ct).ConfigureAwait(true);
                }
                finally { t.Output.Release(); }
                return true;
            }
            case "shiftreset":
            {
                var t = Tracker(args, 0);
                await ShiftReleaseAsync(t, ct).ConfigureAwait(true); t.Reset(); return true;
            }
            case "shiftexport": SetOut(Arg(args, 1), Tracker(args, 0).Export()); return true;
            case "shiftimport":
            {
                var t = Tracker(args, 0); var json = R(1);
                new TxlShiftTracker(t.Name).Import(json); // a bad file fails here and changes nothing
                await ShiftChangeAsync(t, () => t.Import(json), ct).ConfigureAwait(true);
                return true;
            }
            case "shiftongear": Tracker(args, 0).GearRoutine = CheckEventRoutine(Arg(args, 1), 4, "shiftOnGear"); return true;
            case "shiftonstatus": Tracker(args, 0).StatusRoutine = CheckEventRoutine(Arg(args, 1), 3, "shiftOnStatus"); return true;
        }
        return false;
    }

    private void FireShiftEvents(TxlShiftTracker t, TxlShiftDecision d)
    {
        if (d.Changed && t.GearRoutine is { } gearRoutine) FireEvent("shift:" + t.Name, gearRoutine, new[] { t.Name, d.Gear, d.Previous, TxlImageOps.Fmt(d.Confidence) });
        if (d.Status != d.PreviousStatus && t.StatusRoutine is { } statusRoutine) FireEvent("shift:" + t.Name, statusRoutine, new[] { t.Name, d.Status, d.PreviousStatus });
    }

    // ----- output ------------------------------------------------------------------------------------------------

    private List<TxlShiftOutput> ShiftOutputsFor(TxlShiftTracker t, string gear)
    {
        lock (t.Maps) return t.Maps.TryGetValue(gear, out var list) ? list.ToList() : new List<TxlShiftOutput>();
    }

    private async Task ApplyShiftOutputAsync(TxlShiftTracker t, TxlShiftDecision d, CancellationToken ct)
    {
        if (!d.Changed || !t.OutputEnabled) return;
        if (t.Mode == "v1")
        {
            // Tap: press and release once per change; nothing stays held.
            var outputs = d.Gear == TxlShiftTracker.Neutral ? new List<TxlShiftOutput>() : ShiftOutputsFor(t, d.Gear);
            if (outputs.Count == 0) return;
            await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true);
            try
            {
                foreach (var o in outputs) ShiftSet(t, o, true);
                if (t.PulseMs > 0) await Task.Delay(t.PulseMs, ct).ConfigureAwait(true);
            }
            finally { await ReleaseShiftHeldAsync(t, CancellationToken.None).ConfigureAwait(true); }
            return;
        }
        // v2 and hold: the new gear's keys/buttons stay down for as long as the gear is active.
        var hadHeld = t.Held.Count > 0;
        await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true);
        if (hadHeld && t.GapMs > 0) await Task.Delay(t.GapMs, ct).ConfigureAwait(true);
        if (d.Gear != TxlShiftTracker.Neutral) await PressShiftAsync(t, d.Gear, ct).ConfigureAwait(true);
    }

    private Task PressShiftAsync(TxlShiftTracker t, string gear, CancellationToken ct)
    {
        foreach (var o in ShiftOutputsFor(t, gear)) ShiftSet(t, o, true);
        return Task.CompletedTask;
    }

    /// <summary>Changes a tracker while no output is being sent and nothing stays pressed.</summary>
    private async Task ShiftChangeAsync(TxlShiftTracker t, Action change, CancellationToken ct)
    {
        await t.Output.WaitAsync(ct).ConfigureAwait(true);
        try { await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true); change(); }
        finally { t.Output.Release(); }
    }

    private bool HeldByOther(TxlShiftTracker t, TxlShiftOutput output)
        => trackers.Values.Any(other => { if (other == t) return false; lock (other.Held) return other.Held.Contains(output); });

    private void ShiftSet(TxlShiftTracker t, TxlShiftOutput output, bool down)
    {
        // A key or button shared by two trackers goes up only when the last one lets go.
        if (!down && HeldByOther(t, output)) { lock (t.Held) t.Held.Remove(output); return; }
        if (output.Kind == "key") KeyboardKey(output.Key, down);
        else
        {
            joystickUsed = true; JoyAcquire(output.Device);
            Joystick.Button(output.Device, output.Button, down);
            lock (deviceGate) joyButtons[(output.Device, output.Button)] = down;
        }
        if (down) lock (t.Held) t.Held.Add(output); else lock (t.Held) t.Held.Remove(output);
    }

    /// <summary>Releases everything this tracker holds (in reverse order). Keeps going if one release fails and reports the first failure afterwards.</summary>
    private Task ReleaseShiftHeldAsync(TxlShiftTracker t, CancellationToken ct)
    {
        List<TxlShiftOutput> held; lock (t.Held) held = t.Held.ToList();
        Exception? first = null;
        for (var i = held.Count - 1; i >= 0; i--)
        {
            try { ShiftSet(t, held[i], false); }
            catch (Exception e) { first ??= e; } // stays in Held for a later retry
        }
        if (first is not null) throw new InvalidOperationException("Could not release a tracker output: " + first.Message, first);
        return Task.CompletedTask;
    }

    private async Task ShiftReleaseAsync(TxlShiftTracker t, CancellationToken ct)
    {
        await t.Output.WaitAsync(ct).ConfigureAwait(true);
        try { await ReleaseShiftHeldAsync(t, ct).ConfigureAwait(true); }
        finally { t.Output.Release(); }
    }
}
