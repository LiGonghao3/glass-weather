using System.Text.Json;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Fusion;

// Local calibration of hourly precipitation probability, a one-to-one port of src/core/fusion/popcal.js
// (docs/backtest-3.md section 9). Every source's pop is too high almost everywhere; each place learns at its learning
// airport how often it actually rained when a source said p %, and moves the source's p accordingly. Parameters:
// priors.json `popCal`.
//
// The state lives in the same per-airport store as the temperature bias (bias.js createState): `popPending`,
// `popTable`, `popGate`, and `obs[hour].wet` (0/1, from all reports within (hour − 55 min, hour + 5 min]).
//
// Keys: source × lead (bias.leadHours bins) × probability bin (popCal.binEdges, in %: [0], (0, 10], (10, 20] … (90, 100]).
// One table for the whole day (no time-of-day segments: backtest #3 found them worse for rain).
// Learning: decaying average of e = p/100 − wet, decaying with TIME, not with samples (high-probability bins see few
// samples; per-sample decay would make their memory months long):
//     before adding a sample at valid time s: num, den ×= (1−α)^((s − t)/1 h), t = s;  then num += α·e, den += α
//     (a sample older than t is added with weight α·(1−α)^((t − s)/1 h) instead)
//     α = 1/(memoryDays·24);  n = den(now)/α  (the decayed number of samples)
// Applied: p' = clamp(p − k·100·(num/den)·n/(n+n0)·freshness, 0, 100), k = popCal.k0 within maxStationKm (no distance
// or height decay: the bias is the model's, not the airport's). Gate per lead, like bias.js: the decaying Brier score
// of the equal-weight mean of the sources that have a weight, raw vs corrected-as-issued; the correction is used only
// while it is better.
// Learning changes how likely precipitation is, never whether a source mentions it: an hour for which no weighted source gives a
// probability above bin 0 or a precipitation category keeps its 0 % (backtest #11 part B, docs/backtest-11.md).

/// <summary>A shift to subtract from a probability (%): status 'active' | 'learning' | 'none' | 'off'.</summary>
public sealed record PopValue(double Value, double N, string Status);

public sealed class PopCalibration
{
    private const long Hour = 3_600_000;
    private readonly BiasCorrection bias;
    private readonly double alpha;
    private readonly double gateAlpha;

    public PopCalibration(PopCalParameters parameters, BiasCorrection bias)
    {
        Parameters = parameters;
        this.bias = bias;
        alpha = 1 / (Parameters.MemoryDays * 24);
        gateAlpha = 1 / (Parameters.GateMemoryDays * 24);
    }

    public PopCalibration(FusionPriors priors) : this(
        priors.PopCal ?? throw new InvalidDataException("priors.json has no popCal section"), new BiasCorrection(priors)) { }

    public PopCalParameters Parameters { get; }

    private static double Clamp(double v) => Math.Max(0, Math.Min(100, v));

    private static string Key(string src, int lead, int bin) => $"{src}|pop|{lead}|{bin}";

    // JS Number.isFinite: only a JSON number counts (a numeric string does not)
    private static double? FiniteNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? value.Num() : null;

    private static bool Eligible(JsonElement s) => s.Truthy() && !s.Flag("error") && !s.Flag("na");

    // probability bin of p (%): the number of bin edges below it ([0] → 0, (0, 10] → 1, … (90, 100] → 10)
    public int PopBin(double p)
    {
        var b = 0;
        foreach (var e in Parameters.BinEdges) if (p > e) b++;
        return b;
    }

    private static void Ensure(BiasState state)
    {
        state.PopPending ??= [];
        state.PopTable ??= [];
        state.PopGate ??= [];
    }

    // decayed weight sum of a cell at `now` (its own clock when now is missing)
    private double CellDen(PopCell? c, long? now)
    {
        if (c == null) return 0;
        var hours = now is { } at ? Math.Max(0, (at - c.T) / (double)Hour) : 0;
        return c.Den * Math.Pow(1 - alpha, hours);
    }

    // Learned shift of one key, in probability points (p − shift is the calibrated value; 0 when nothing is learned):
    // 100·bias·n/(n+n0)·freshness, with n the decayed number of samples at `now`.
    public (double Shift, double N) StateShift(BiasState state, string src, int lead, int bin, long? now)
    {
        if (state.PopTable == null || !state.PopTable.TryGetValue(Key(src, lead, bin), out var c) || !(c.Den > 0))
            return (0, 0);
        var n = CellDen(c, now) / alpha;
        var fresh = bias.Freshness(c.T, now, Parameters.MemoryDays);
        return (100 * (c.Num / c.Den) * (n / (n + Parameters.N0)) * fresh, n);
    }

    public bool GateOpen(BiasState state, int lead) =>
        state.PopGate != null && state.PopGate.TryGetValue(BiasCorrection.Js(lead), out var g) &&
        g.N >= Parameters.GateMinSamples && g.Bc < g.Raw;

    // Transfer factor from a learning airport to the spot: k0 within maxStationKm, nothing beyond (backtest #3 section 7).
    public double Shrink(double distKm) => distKm <= Parameters.MaxStationKm ? Parameters.K0 : 0;

    // Calibrated value of src's p (%) valid at t, issued hoursAhead before, at a spot with learning stations `learn`.
    // Several stations combine like bias.js (k-weighted mean, scaled by Σk²/Σk). Returns the shift subtracted, n and
    // status: 'active' | 'learning' | 'none' | 'off' (beyond popCal.maxLeadHours).
    public PopValue CorrectionFor(IReadOnlyList<BiasLearn>? learn, string src, double? p, double hoursAhead, long? now)
    {
        if (learn == null || learn.Count == 0 || p is not { } prob || !double.IsFinite(prob)) return new(0, 0, "none");
        if (hoursAhead > Parameters.MaxLeadHours) return new(0, 0, "off");
        var lead = bias.LeadBin(hoursAhead);
        var bin = PopBin(prob);
        double num = 0, ksum = 0, k2 = 0, n = 0;
        var open = false;
        foreach (var (state, k, _) in learn)
        {
            if (!(k > 0)) continue;
            var (shift, count) = StateShift(state, src, lead, bin, now);
            if (GateOpen(state, lead)) open = true;
            num += k * shift; ksum += k; k2 += k * k; n += count;
        }
        if (!(ksum > 0)) return new(0, 0, "none");
        if (!(n > 0)) return new(0, 0, "learning");
        if (!open) return new(0, n, "learning");
        // never move p outside 0–100
        var total = num / ksum * (k2 / ksum);
        return new(prob - Clamp(prob - total), n, "active");
    }

    // Store the station-position pop forecasts of this refresh (like BiasCorrection.Record: every hour of every lead bin,
    // the latest one fetched inside the bin wins). C = the shift known at issue time (at the station itself), for the gate.
    public void Record(BiasState state, IEnumerable<JsonElement>? sources, long now)
    {
        Ensure(state);
        var index = new Dictionary<string, PopPending>();
        foreach (var q in state.PopPending) index[$"{q.S}|{q.Lead}|{q.T}"] = q;
        var start = (long)Math.Floor(now / (double)Hour) * Hour;
        foreach (var s in sources ?? [])
        {
            if (!Eligible(s) || !s.Get("hourly").Truthy()) continue;
            var id = s.Text("source") ?? "";
            var at = BiasCorrection.ByHour(s.Get("hourly"));
            foreach (var (ahead, lead) in bias.RecordHours(Parameters.MaxLeadHours))
            {
                var t = start + ahead * Hour;
                if (!at.TryGetValue(t, out var h) || FiniteNumber(h.Get("pop")) is not { } pop) continue;
                var p = Clamp(pop);
                var c = Round(StateShift(state, id, lead, PopBin(p), now).Shift * 1e3) / 1e3;
                var pendingId = $"{id}|{lead}|{t}";
                if (index.TryGetValue(pendingId, out var old))
                {
                    if (!old.Done) (old.P, old.C) = (p, c);
                    continue;
                }
                state.PopPending.Add(index[pendingId] = new() { S = id, Lead = lead, T = t, P = p, C = c });
            }
        }
    }

    // Store reports at the station: [{t, wet}] (any report time). An hour is wet when any report in (hour − 55 min,
    // hour + 5 min] is wet, dry when it has reports and none is wet; later batches can only add wetness.
    public void AddReports(BiasState state, IEnumerable<(long T, bool Wet)> reports)
    {
        state.Obs ??= [];
        foreach (var r in reports)
        {
            var h = (long)Math.Ceiling((r.T - 5 * 60_000L) / (double)Hour) * Hour;
            var key = BiasCorrection.Js(h);
            if (!state.Obs.TryGetValue(key, out var cur)) state.Obs[key] = cur = [];
            cur["wet"] = (cur.GetValueOrDefault("wet") != 0 || r.Wet) ? 1 : 0;
        }
    }

    // Learn from every recorded pop whose valid hour has a wet/dry truth, oldest first. Idempotent. Returns whether
    // anything was scored.
    public bool Update(BiasState state)
    {
        Ensure(state);
        var groups = new List<(int Lead, double Y, List<double> Raw, List<double> Bc)>();
        var groupIndex = new Dictionary<string, int>();
        var due = state.PopPending.Where(q => !q.Done && state.Obs.TryGetValue(BiasCorrection.Js(q.T), out var hour) &&
            hour.ContainsKey("wet")).OrderBy(q => q.T).ToArray();
        foreach (var q in due)
        {
            var wet = state.Obs[BiasCorrection.Js(q.T)]["wet"];
            q.Done = true;
            var key = Key(q.S, q.Lead, PopBin(q.P));
            if (!state.PopTable.TryGetValue(key, out var c)) state.PopTable[key] = c = new() { T = q.T };
            var e = q.P / 100 - wet;
            if (q.T >= c.T)
            {
                var f = Math.Pow(1 - alpha, (q.T - c.T) / (double)Hour);
                c.Num *= f; c.Den *= f; c.T = q.T;
                c.Num += alpha * e; c.Den += alpha;
            }
            else
            {
                var w = alpha * Math.Pow(1 - alpha, (c.T - q.T) / (double)Hour);
                c.Num += w * e; c.Den += w;
            }
            if (!bias.Used(q.S)) continue;
            var gk = $"{q.Lead}|{q.T}";
            if (!groupIndex.TryGetValue(gk, out var gi))
            {
                groupIndex[gk] = gi = groups.Count;
                groups.Add((q.Lead, wet, [], []));
            }
            groups[gi].Raw.Add(q.P / 100);
            groups[gi].Bc.Add(Clamp(q.P - q.C) / 100);
        }
        // gate: decaying Brier score of the equal-weight mean, raw vs corrected-as-issued, per lead
        foreach (var g in groups)
        {
            var key = BiasCorrection.Js(g.Lead);
            if (!state.PopGate.TryGetValue(key, out var st)) state.PopGate[key] = st = new();
            st.RawN = (1 - gateAlpha) * st.RawN + gateAlpha * Math.Pow(g.Raw.Sum() / g.Raw.Count - g.Y, 2);
            st.BcN = (1 - gateAlpha) * st.BcN + gateAlpha * Math.Pow(g.Bc.Sum() / g.Bc.Count - g.Y, 2);
            st.Den = (1 - gateAlpha) * st.Den + gateAlpha;
            st.N += 1;
            st.Raw = st.RawN / st.Den;
            st.Bc = st.BcN / st.Den;
        }
        return due.Length > 0;
    }

    // a recorded pop is dropped once scored, or 2 days after its hour; the table is kept
    public BiasState Prune(BiasState state, long now)
    {
        Ensure(state);
        state.PopPending = state.PopPending.Where(q => !q.Done && q.T >= now - 2 * 86_400_000L).ToList();
        return state;
    }

    // Calibrate every eligible source's hourly pop before fusion. Measurements and sources without hourly pop are left as
    // they are. Each corrected source gets `bias.pop = {status, value, n}`: value = the mean shift (probability points)
    // over its next 24 hourly values, status of the next hour.
    public IReadOnlyList<JsonElement> ApplyToSources(IReadOnlyList<JsonElement> sources, IReadOnlyList<BiasLearn>? learn,
        long now)
    {
        learn ??= [];
        static long HourOf(long t) => (long)Round(t / (double)Hour) * Hour;
        var mentioned = sources.Where(s => Eligible(s) && !(s.Flag("observed") && s.Get("obs").Truthy()) && bias.Used(s.Text("source") ?? ""))
            .SelectMany(s => s.Get("hourly").Rows())
            .Where(h => h.Epoch("t") != null && (FiniteNumber(h.Get("pop")) > Parameters.BinEdges[0] ||
                WeatherCodes.Categories.GetValueOrDefault(h.Text("cat") ?? "")?.Precipitation == true))
            .Select(h => HourOf(h.Epoch("t")!.Value)).ToHashSet();
        return sources.Select(s =>
        {
            if (!Eligible(s) || (s.Flag("observed") && s.Get("obs").Truthy())) return s;
            var hourly = s.Get("hourly").Rows().ToArray();
            if (!hourly.Any(h => FiniteNumber(h.Get("pop")) is not null)) return s;
            var id = s.Text("source") ?? "";
            var shifts = new List<double>();
            PopValue? head = null;
            var corrected = hourly.Select(h =>
            {
                if (h.Num("t") is not { } t) return h;   // no valid time: left unchanged
                if (FiniteNumber(h.Get("pop")) is not { } pop) return h;
                var c = CorrectionFor(learn, id, pop, Math.Max(0, (t - now) / (double)Hour), now);
                if (c.Value < 0 && !mentioned.Contains(HourOf((long)t))) c = c with { Value = 0 };
                if (t > now && head == null) head = c;
                if (t > now && t <= now + 24 * Hour) shifts.Add(c.Value);
                return c.Value != 0 ? h.With(("pop", pop - c.Value)) : h;
            }).ToArray();
            head ??= new(0, 0, learn.Any(l => l.K > 0) ? "learning" : "none");
            var value = shifts.Count > 0 ? shifts.Average() : 0;
            var pop = WeatherJson.ToJson(new
            {
                status = head.Status, value = Round(value * 10) / 10, n = Round(head.N)
            });
            return s.With(("hourly", corrected), ("bias", s.Get("bias").With(("pop", pop))));
        }).ToArray();
    }
}
