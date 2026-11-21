using System.Text.Json;
using System.Text.Json.Serialization;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Fusion;

// Local bias correction, a one-to-one port of src/core/fusion/bias.js (docs/plan-b-local.md section 3). Every place
// learns, from the nearest airport's measurements, how far each source's forecasts are off there, and subtracts it.
// Parameters: priors.json `bias` (backtest #2, docs/backtest-2.md). The state is plain JSON with the same shape as the
// Node state, so a store file can be read by either engine.
//
// One state per learning airport ("station"). The forecasts recorded into it are the forecasts AT THE STATION'S
// position, never the user's spot: the gap between the user's spot and the airport is real local climate, not a model
// error. The bias learned there is applied at the user's spot, shrunk by distance and height difference.
//
// Keys: source × field × lead (hours ahead, priors bias.leadHours) × local solar time segment (4 × 6 h).
// Learning: decaying average with start-up normalisation:
//     num ← (1−α)·num + α·e,  den ← (1−α)·den + α,  bias = num/den,  n += 1        (e = forecast − measured)
// Applied correction: bias · n/(n+n0) · k · freshness. A lead stays uncorrected while its own recent score says the
// correction does not help there ("gate").
//
// Safety (not fitted, priors bias.staleDays / maxErrorC): each key remembers the valid time of its newest sample `t`;
// staleDays after it the correction and its skill factor fade with e-folding memoryDays, so a bias learned weeks ago
// (PC off, airport silent, another season) no longer applies at full strength. A measurement outside the plausible
// range is not stored, and a forecast error above maxErrorC is not learned (a broken report or model run).

public sealed class BiasStation
{
    public string Id { get; set; } = "";
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double? Elev { get; set; }
}

public sealed class BiasCell
{
    public double Num { get; set; }
    public double Den { get; set; }
    public int N { get; set; }
    public double Ad { get; set; }   // decaying absolute error after correction (MAE = ad / den)
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? T { get; set; }     // valid time of the newest sample (freshness); absent in older stores
}

public sealed class BiasGate
{
    public double RawN { get; set; }
    public double BcN { get; set; }
    public double Den { get; set; }
    public int N { get; set; }
    public double Raw { get; set; }
    public double Bc { get; set; }
}

public sealed class BiasPending
{
    public string S { get; set; } = "";
    public int Lead { get; set; }
    public long T { get; set; }
    public Dictionary<string, double>? V { get; set; }
    public Dictionary<string, double>? C { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Done { get; set; }
}

// precipitation-probability calibration (PopCalibration.cs, popcal.js): a cell decays with time; T is its clock
public sealed class PopCell
{
    public double Num { get; set; }
    public double Den { get; set; }
    public long T { get; set; }
}

public sealed class PopPending
{
    public string S { get; set; } = "";
    public int Lead { get; set; }
    public long T { get; set; }
    public double P { get; set; }   // the source's pop (%) at the station, clamped to 0–100
    public double C { get; set; }   // the shift known at issue time (probability points), for the gate
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Done { get; set; }
}

public sealed class BiasState
{
    public int V { get; set; } = 1;
    public BiasStation Station { get; set; } = new();
    public long? Created { get; set; }
    public List<BiasPending> Pending { get; set; } = [];
    public Dictionary<string, Dictionary<string, double>> Obs { get; set; } = [];   // hour (ms) -> {off, temp, ...}
    public Dictionary<string, BiasCell> Table { get; set; } = [];
    public Dictionary<string, BiasGate> Gate { get; set; } = [];                    // lead -> gate score
    public List<PopPending> PopPending { get; set; } = [];
    public Dictionary<string, PopCell> PopTable { get; set; } = [];                 // "src|pop|lead|bin"
    public Dictionary<string, BiasGate> PopGate { get; set; } = [];                 // lead -> Brier score raw vs calibrated
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LastFcAt { get; set; }

    public static BiasState? FromJson(string json)
    {
        try
        {
            var state = JsonSerializer.Deserialize<BiasState>(json, Options);
            if (state is not { Station: not null, Table: not null, Obs: not null, Pending: not null, Gate: not null }) return null;
            // stores written before the precipitation calibration have no pop fields
            state.PopPending ??= [];
            state.PopTable ??= [];
            state.PopGate ??= [];
            return state;
        }
        catch (JsonException) { return null; }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>One learning station for a spot: its state, the shrink factor k and its distance.</summary>
public sealed record BiasLearn(BiasState State, double K, double DistKm = 0);

/// <summary>A correction to subtract: status 'active' | 'learning' | 'none' | 'off'.</summary>
public sealed record BiasValue(double Value, int N, string Status);

public sealed class BiasCorrection
{
    private const long Hour = 3_600_000;
    private const long Day = 24 * Hour;
    private readonly BiasParameters b;
    private readonly double alpha;
    private readonly double gateAlpha;

    public BiasCorrection(BiasParameters parameters)
    {
        b = parameters;
        alpha = 1 / (b.MemoryDays * (24 / b.SegmentHours));
        gateAlpha = 1 / (b.GateMemoryDays * 24);
    }

    public BiasCorrection(FusionPriors priors) : this(priors.Bias ?? throw new InvalidDataException("priors.json has no bias section")) { }

    public BiasParameters Parameters => b;

    public static BiasState CreateState(BiasStation station) => new() { Station = station };

    private static long HourOf(double t) => (long)Round(t / Hour) * Hour;

    private static string Key(string src, string field, int lead, int seg) => $"{src}|{field}|{lead}|{seg}";

    // local solar time segment 0..3 of a UTC instant at longitude lon
    public int Segment(long t, double lon)
    {
        var utc = DateTimeOffset.FromUnixTimeMilliseconds(t);
        var h = ((utc.Hour + utc.Minute / 60.0 + lon / 15) % 24 + 24) % 24;
        return (int)Math.Floor(h / b.SegmentHours);
    }

    // lead bin for a forecast `hoursAhead` hours ahead: the largest configured lead not above it (at least the first)
    public int LeadBin(double hoursAhead)
    {
        var bin = b.LeadHours[0];
        foreach (var lead in b.LeadHours) if (lead <= hoursAhead + 1e-9) bin = lead;
        return bin;
    }

    // 1 while a key's newest sample is at most staleDays old, then exp(−(age − staleDays)/memoryDays). Keys without T
    // (stores written before it existed) and calls without now count as fresh.
    public double Freshness(BiasCell? c, long? now) => Freshness(c?.T, now, b.MemoryDays);

    // freshness of anything whose newest sample is at t (popcal.js uses it with its own memoryDays)
    public double Freshness(long? newest, long? now, double memoryDays)
    {
        if (newest is not { } t || now is not { } at || b.StaleDays is not { } staleDays) return 1;
        var ageDays = (at - t) / (double)Day;
        return Math.Exp(-Math.Max(0, ageDays - staleDays) / memoryDays);
    }

    public double StateFresh(BiasState state, string src, string field, int lead, int seg, long? now) =>
        Freshness(state.Table.GetValueOrDefault(Key(src, field, lead, seg)), now);

    // shrunk bias of one key in one state (0 when nothing has been learned)
    public (double Bias, int N) StateBias(BiasState state, string src, string field, int lead, int seg, long? now = null)
    {
        if (!state.Table.TryGetValue(Key(src, field, lead, seg), out var c) || !(c.Den > 0) || c.N == 0) return (0, 0);
        return (c.Num / c.Den * (c.N / (c.N + b.N0)) * Freshness(c, now), c.N);
    }

    // decaying mean absolute error (after correction) of one key, or null before the first sample
    public double? StateMae(BiasState state, string src, string field, int lead, int seg) =>
        state.Table.TryGetValue(Key(src, field, lead, seg), out var c) && c.Den > 0 && c.N != 0 ? c.Ad / c.Den : null;

    public bool GateOpen(BiasState state, int lead) =>
        state.Gate.TryGetValue(Js(lead), out var g) && g.N >= b.GateMinSamples && g.Bc < g.Raw;

    // distance/height shrink factor for applying station-learned bias at a spot: k0 · exp(−d/L − |Δz|/H)
    public double Shrink(double distKm, double dz)
    {
        if (!(distKm <= b.MaxStationKm)) return 0;
        var l = b.DistanceKm ?? double.PositiveInfinity;
        var hm = b.HeightM ?? double.PositiveInfinity;
        return b.K0 * Math.Exp(-distKm / l - Math.Abs(dz) / hm);
    }

    // Correction to SUBTRACT from src's forecast of `field` valid at t, issued hoursAhead before. Several stations
    // combine as a k-weighted mean scaled by Σk²/Σk (one station: k·bias). 'off': beyond maxLeadHours, where
    // backtest #2 found the transferred correction harmful. `now` (for freshness) defaults to the issue time t − hoursAhead.
    public BiasValue CorrectionFor(IReadOnlyList<BiasLearn>? learn, string src, string field, long t, double hoursAhead, double lon,
        long? now = null)
    {
        now ??= t - (long)Math.Round(hoursAhead * Hour);
        if (learn == null || learn.Count == 0) return new(0, 0, "none");
        if (hoursAhead > b.MaxLeadHours) return new(0, 0, "off");
        var lead = LeadBin(hoursAhead);
        var seg = Segment(t, lon);
        double num = 0, ksum = 0, k2 = 0;
        var n = 0;
        var open = false;
        foreach (var (state, k, _) in learn)
        {
            if (!(k > 0)) continue;
            var (bias, count) = StateBias(state, src, field, lead, seg, now);
            if (GateOpen(state, lead)) open = true;
            num += k * bias; ksum += k; k2 += k * k; n += count;
        }
        if (!(ksum > 0)) return new(0, 0, "none");
        if (n == 0) return new(0, 0, "learning");
        if (!open) return new(0, n, "learning");
        return new(num / ksum * (k2 / ksum), n, "active");
    }

    private static bool Eligible(JsonElement s) => s.Truthy() && !s.Flag("error") && !s.Flag("na");

    // Store the station-position forecasts of this refresh: one entry per source × lead × valid hour (the first one
    // seen wins, so refreshing every 15 min does not multiply samples). `c` = the correction known at issue time, kept
    // so the gate can later compare corrected vs raw.
    public void Record(BiasState state, IEnumerable<JsonElement>? sources, long now)
    {
        state.Created ??= now;
        var seen = state.Pending.Select(p => $"{p.S}|{p.Lead}|{p.T}").ToHashSet();
        var start = (long)Math.Floor(now / (double)Hour) * Hour;
        var lon = state.Station.Lon;
        foreach (var s in sources ?? [])
        {
            if (!Eligible(s) || !s.Get("hourly").HasValue()) continue;
            var id = s.Text("source") ?? "";
            var hourly = s.Get("hourly").Rows().ToArray();
            foreach (var lead in b.LeadHours)
            {
                var t = start + lead * Hour;
                var h = hourly.FirstOrDefault(x => x.Num("t") is { } xt && HourOf(xt) == t);
                if (!h.HasValue()) continue;
                var pendingId = $"{id}|{lead}|{t}";
                if (seen.Contains(pendingId)) continue;
                var v = new Dictionary<string, double>();
                var c = new Dictionary<string, double>();
                foreach (var f in b.Fields)
                {
                    var field = h.Get(f);
                    if (field.ValueKind != JsonValueKind.Number || !double.IsFinite(field.GetDouble())) continue;
                    v[f] = field.GetDouble();
                    // the correction as known at issue time, whether or not the gate lets it through: the gate compares
                    // exactly this against raw, so it must be scored even while closed (else it could never open)
                    c[f] = StateBias(state, id, f, lead, Segment(t, lon), now).Bias;
                }
                if (v.Count == 0) continue;
                state.Pending.Add(new() { S = id, Lead = lead, T = t, V = v, C = c });
                seen.Add(pendingId);
            }
        }
    }

    // Store a measurement at the station, kept per hour (within ±10 min of the hour; the one closest to the hour wins).
    // Values outside the plausible range are dropped; a report with no usable value is not stored, so it cannot block a
    // good one for the same hour. The hour's wet/dry truth (PopCalibration.AddReports) is kept.
    public void AddObs(BiasState state, long t, IReadOnlyDictionary<string, double?> values)
    {
        var h = HourOf(t);
        var off = (double)Math.Abs(t - h);
        if (off > 10 * 60_000) return;
        var key = Js(h);
        if (state.Obs.TryGetValue(key, out var cur) && cur.GetValueOrDefault("off", double.PositiveInfinity) <= off) return;
        var rec = new Dictionary<string, double> { ["off"] = off };
        foreach (var f in b.Fields)
            if (values.TryGetValue(f, out var value) && value is { } x && double.IsFinite(x) &&
                (!WeatherFusion.Limits.TryGetValue(f, out var range) || (x >= range.Min && x <= range.Max))) rec[f] = x;
        if (!b.Fields.Any(rec.ContainsKey)) return;
        if (cur != null && cur.TryGetValue("wet", out var wet)) rec["wet"] = wet;
        state.Obs[key] = rec;
    }

    public void AddObs(BiasState state, long t, double? temp) =>
        AddObs(state, t, new Dictionary<string, double?> { ["temp"] = temp });

    // Learn from every recorded forecast whose valid hour has a measurement. Call after AddObs/Record; idempotent.
    public void Update(BiasState state)
    {
        var lon = state.Station.Lon;
        var groups = new List<(int Lead, double Y, List<double> Raw, List<double> Bc)>();
        var groupIndex = new Dictionary<string, int>();
        foreach (var p in state.Pending)
        {
            if (p.Done) continue;
            // an hour known only as wet/dry has no temperature yet
            if (!state.Obs.TryGetValue(Js(p.T), out var o) || !b.Fields.Any(o.ContainsKey)) continue;
            p.Done = true;
            var seg = Segment(p.T, lon);
            foreach (var f in b.Fields)
            {
                if (p.V == null || !p.V.TryGetValue(f, out var forecast) || !o.TryGetValue(f, out var measured)) continue;
                var e = forecast - measured;
                if (b.MaxErrorC is { } maxError && Math.Abs(e) > maxError) continue;   // a broken report or run, not a bias
                var key = Key(p.S, f, p.Lead, seg);
                if (!state.Table.TryGetValue(key, out var c)) state.Table[key] = c = new();
                var previous = c.Den > 0 ? c.Num / c.Den : 0;
                c.Ad = (1 - alpha) * c.Ad + alpha * Math.Abs(e - previous);
                c.Num = (1 - alpha) * c.Num + alpha * e;
                c.Den = (1 - alpha) * c.Den + alpha;
                c.N += 1;
                c.T = Math.Max(c.T ?? 0, p.T);   // newest sample, for freshness
                if (f == b.Fields[0])
                {
                    var gk = $"{p.Lead}|{p.T}";
                    if (!groupIndex.TryGetValue(gk, out var gi))
                    {
                        groupIndex[gk] = gi = groups.Count;
                        groups.Add((p.Lead, measured, [], []));
                    }
                    groups[gi].Raw.Add(forecast);
                    groups[gi].Bc.Add(forecast - (p.C != null && p.C.TryGetValue(f, out var corr) ? corr : 0));
                }
            }
        }
        // gate: decaying MAE of the equal-weight mean, raw vs corrected-as-issued, per lead (first field only)
        foreach (var g in groups)
        {
            var key = Js(g.Lead);
            if (!state.Gate.TryGetValue(key, out var st)) state.Gate[key] = st = new();
            st.RawN = (1 - gateAlpha) * st.RawN + gateAlpha * Math.Abs(g.Raw.Sum() / g.Raw.Count - g.Y);
            st.BcN = (1 - gateAlpha) * st.BcN + gateAlpha * Math.Abs(g.Bc.Sum() / g.Bc.Count - g.Y);
            st.Den = (1 - gateAlpha) * st.Den + gateAlpha;
            st.N += 1;
            st.Raw = st.RawN / st.Den;
            st.Bc = st.BcN / st.Den;
        }
    }

    // Keep the store small: a recorded forecast is kept until its valid hour has been scored (2 days of grace for late
    // reports); measurements are kept keepDays; the bias table itself is kept.
    public BiasState Prune(BiasState state, long now)
    {
        var cut = now - b.KeepDays * Day;
        state.Pending = state.Pending.Where(p => p.T >= now - 2 * Day).ToList();
        foreach (var h in state.Obs.Keys.ToArray())
            if (double.TryParse(h, System.Globalization.CultureInfo.InvariantCulture, out var hour) && hour < cut) state.Obs.Remove(h);
        return state;
    }

    // Apply the learned corrections to this refresh's sources at the user's spot, before fusion. `learn`: the spot's
    // learning stations, nearest first. Measurements (observed with a station position) are never corrected. Corrects
    // hourly temperatures, daily max/min (at local 14:00 / 05:00) and a model's "now". Each source gets
    // `bias: {status, value, n, station, distKm}` for the 数据源 panel; value is the correction subtracted from its
    // next-hour temperature.
    //
    // Local skill weights (backtest #2 question 6): each temperature value also gets `lw`, a factor on its fusion weight,
    //     lw = ½ + ½ · inv / mean(inv over the sources that have a score at that hour),  inv = 1 / max(MAE, 0.3)²
    // with MAE the decaying error after correction at the nearest learning station. A source without a score gets 1; a
    // stale score fades back towards 1 with the same freshness as the correction. Backtest #2 measured this rule after
    // 45 days of scores; with only a few, one lucky hour gave a source half the weight, so the step away from 1 is also
    // shrunk by the score's own sample count, n/(n+n0) (the same start-up shrinkage as the correction):
    //     lw = 1 + n/(n+n0) · freshness · (½ + ½ · inv/mean − 1)
    public IReadOnlyList<JsonElement> ApplyToSources(IReadOnlyList<JsonElement> sources, IReadOnlyList<BiasLearn>? learn,
        long now, double lon = 0, int tzOffset = 0)
    {
        learn ??= [];
        var near = learn.FirstOrDefault(l => l.K > 0);
        var scoreState = learn.Count > 0 ? learn[0].State : null;
        bool Corrected(JsonElement s) => Eligible(s) && !(s.Flag("observed") && s.Get("obs").Truthy());
        double HoursAhead(long t) => Math.Max(0, (t - now) / (double)Hour);
        long? LocalTime(string? date, int hh) =>
            DateTimeOffset.TryParseExact($"{date}T{hh:00}:00:00Z", "yyyy-MM-dd'T'HH:mm:ss'Z'",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at.ToUnixTimeMilliseconds() - tzOffset * 1000L : null;
        double? Inv(JsonElement s, long t)
        {
            if (scoreState == null) return null;
            var mae = StateMae(scoreState, s.Text("source") ?? "", "temp", LeadBin(HoursAhead(t)), Segment(t, lon));
            return mae is { } m ? 1 / Math.Pow(Math.Max(m, 0.3), 2) : null;
        }
        var eligible = sources.Where(Corrected).ToArray();
        var meanInv = new Dictionary<long, double?>();
        double? MeanAt(long t)
        {
            if (!meanInv.TryGetValue(t, out var mean))
            {
                var xs = eligible.Select(s => Inv(s, t)).OfType<double>().ToArray();
                meanInv[t] = mean = xs.Length > 0 ? xs.Average() : null;
            }
            return mean;
        }
        double Lw(JsonElement s, long? t)
        {
            if (t is not { } at) return 1;
            var v = Inv(s, at);
            var m = MeanAt(at);
            if (v is not { } x || !(m > 0)) return 1;
            var cell = scoreState!.Table[Key(s.Text("source") ?? "", "temp", LeadBin(HoursAhead(at)), Segment(at, lon))];
            var w = cell.N / (cell.N + b.N0) * Freshness(cell, now);
            return 1 + w * (0.5 + 0.5 * x / m.Value - 1);
        }

        return sources.Select(s =>
        {
            if (!Corrected(s)) return s;
            var id = s.Text("source") ?? "";
            BiasValue Corr(long t) => CorrectionFor(learn, id, "temp", t, HoursAhead(t), lon, now);
            // only a finite number is corrected; a missing field stays missing, anything else as it was
            (string, object?)[] Fix(JsonElement row, string field, long? t)
            {
                var value = row.Get(field);
                if (value.ValueKind == JsonValueKind.Undefined) return [];
                if (value.ValueKind != JsonValueKind.Number || t is not { } at || !double.IsFinite(value.GetDouble()))
                    return [(field, value)];
                return [(field, value.GetDouble() - Corr(at).Value)];
            }
            var head = Corr((long)Math.Floor(now / (double)Hour) * Hour + Hour);
            var result = s;
            var current = s.Get("current");
            if (current.Truthy())
                result = result.With(("current", current.With([.. Fix(current, "temp", now), ("lw", Lw(s, now))])));
            var hourly = s.Get("hourly").Rows().Select(h =>
            {
                var t = h.Num("t") is { } x ? (long?)x : null;
                return h.With([.. Fix(h, "temp", t), ("lw", Lw(s, t))]);
            }).ToArray();
            var daily = s.Get("daily").Rows().Select(d =>
            {
                var date = d.Text("date");
                var tMax = LocalTime(date, 14);
                var tMin = LocalTime(date, 5);
                return d.With([.. Fix(d, "max", tMax), .. Fix(d, "min", tMin), ("lwMax", Lw(s, tMax)), ("lwMin", Lw(s, tMin))]);
            }).ToArray();
            var bias = near == null
                ? WeatherJson.ToJson(new { status = head.Status, value = Round(head.Value * 100) / 100, n = head.N })
                : WeatherJson.ToJson(new
                {
                    status = head.Status, value = Round(head.Value * 100) / 100, n = head.N,
                    station = near.State.Station.Id, distKm = Round(near.DistKm * 10) / 10
                });
            return result.With(("hourly", hourly), ("daily", daily), ("bias", bias));
        }).ToArray();
    }

    // JS Number#toString for the integer-valued keys used here (hours in ms, leads)
    internal static string Js(double v) => v.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture);
}
