using System.Text.Json;
using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Fusion;

// ObsWeighting overrides priors current.obsWeighting ('vote' | 'variance') for one call (fuse.js `obsWeighting`).
public sealed record FusionOptions(long Now, int TzOffset = 0, JsonElement UserWeights = default, double? Elevation = null,
    string? ObsWeighting = null);

public sealed record FusedWeather(JsonElement Current, IReadOnlyList<FusedHour> Hourly, IReadOnlyList<JsonElement> Daily,
    int TzOffset, IReadOnlyList<SourceReport> Sources, bool TestWeights);

public sealed record FusedHour(long T, double? Temp, double? Pop, string? Cat, string? Detail, bool IsDay);
public sealed record ObservationReport(string? Station, double DistKm, double Dz, double AgeMin);
public sealed record ForecastShares(double H48, double D37);
public sealed record SourceReport(string Source, string? Label, string Status, bool Ok, string? Error, double? Temp,
    double? Weight, ObservationReport? Obs, double Share, ForecastShares Shares, double AgeMin, JsonElement Bias);
public sealed record NumberVote(double? V, double W, string? S = null);
public sealed record NumberResult(double? Value, double? Spread, int N, IReadOnlyList<string?> Kept, IReadOnlyList<string> Rejected);

public sealed class WeatherFusion(FusionPriors priors)
{
    private const long Hour = 3_600_000;
    private const long Minute = 60_000;
    private static readonly JsonElement NullJson = ToJson<object?>(null);

    // physically plausible ranges (fuse.js SANE) and outlier tolerances; also used by BiasCorrection.AddObs
    internal static readonly Dictionary<string, (double Min, double Max, double Tolerance)> Limits = new()
    {
        ["temp"] = (-90, 60, 3), ["feels"] = (-100, 70, 4), ["max"] = (-90, 60, 3), ["min"] = (-90, 60, 3),
        ["humidity"] = (0, 100, 15), ["wind"] = (0, 400, 10), ["pressure"] = (850, 1100, 5),
        ["pop"] = (0, 100, 40), ["uv"] = (0, 20, 3), ["windDeg"] = (0, 360, double.PositiveInfinity)
    };

    public static double StaleFactor(double? ageMs, bool current) =>
        ageMs > 0 ? Math.Max(0, 1 - ageMs.Value / (current ? 90 * Minute : 6 * Hour)) : 1;

    internal static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 != 0 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    public static NumberResult FuseNumber(IEnumerable<NumberVote> items, string field)
    {
        var rejected = new List<string>();
        var (min, max, tolerance) = Limits.GetValueOrDefault(field, (double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity));
        var votes = new List<NumberVote>();
        foreach (var vote in items)
        {
            if (vote.V is not { } value || !double.IsFinite(value) || !(vote.W > 0)) continue;
            if (value < min || value > max)
            {
                if (!string.IsNullOrEmpty(vote.S)) rejected.Add(vote.S);
            }
            else votes.Add(vote);
        }

        if (votes.Count == 0) return new(null, null, 0, [], rejected);
        if (votes.Count >= 3)
        {
            // An isolated value is suspect. Two sources in agreement can represent a real second forecast.
            var median = Median(votes.Select(v => v.V!.Value));
            var mad = Median(votes.Select(v => Math.Abs(v.V!.Value - median))) * 1.4826;
            var limit = Math.Max(3 * mad, tolerance);
            var support = Math.Max(tolerance / 2, mad);
            var kept = votes.Where((vote, i) => Math.Abs(vote.V!.Value - median) <= limit ||
                votes.Where((_, j) => i != j).Any(peer => Math.Abs(peer.V!.Value - vote.V!.Value) <= support)).ToList();
            if (kept.Count > 0)
            {
                rejected.AddRange(votes.Except(kept).Where(v => !string.IsNullOrEmpty(v.S)).Select(v => v.S!));
                votes = kept;
            }
        }
        var weight = votes.Sum(v => v.W);
        var mean = votes.Sum(v => v.V!.Value * v.W) / weight;
        var variance = votes.Sum(v => v.W * Math.Pow(v.V!.Value - mean, 2)) / weight;
        return new(mean, Math.Sqrt(variance), votes.Count, votes.Select(v => v.S).ToArray(), rejected);
    }

    private static double? FuseAngle(IEnumerable<NumberVote> items)
    {
        double x = 0, y = 0;
        foreach (var item in items)
        {
            if (item.V is not { } v || !double.IsFinite(v) || !(item.W > 0)) continue;
            var radians = v * Math.PI / 180;
            x += Math.Sin(radians) * item.W;
            y += Math.Cos(radians) * item.W;
        }
        return x == 0 && y == 0 ? null : (Math.Atan2(x, y) * 180 / Math.PI + 360) % 360;
    }

    // fuse.js fuseCategory: wetShare = the weight share that must say precipitation before it is shown (backtest #5:
    // 0.5 for hours, 0.7 for days; current conditions keep the untested 0.4). The margin keeps 3 of 6 at exactly 50 %.
    public static string? FuseCategory(IEnumerable<(string? Cat, double W)> items, double wetShare = 0.4)
    {
        var valid = items.Where(v => v.Cat != null && Categories.ContainsKey(v.Cat) && v.W > 0).ToArray();
        if (valid.Length == 0) return null;
        var wet = valid.Where(v => Categories[v.Cat!].Precipitation).Sum(v => v.W) / valid.Sum(v => v.W) >= wetShare - 1e-9;
        return valid.Where(v => Categories[v.Cat!].Precipitation == wet).GroupBy(v => v.Cat!)
            .OrderByDescending(g => g.Sum(v => v.W)).ThenByDescending(g => Categories[g.Key].Severity).First().Key;
    }

    // fuse.js fuseDetail: the finer word only when most of the weight that voted for `cat` also gives it; sources
    // without one count as plain, plain wins ties (one source alone never adds 大暴雨), detail ties go to the more severe.
    public static string? FuseDetail(IEnumerable<(string? Cat, string? Detail, double W)> items, string? cat)
    {
        if (cat == null) return null;
        var plain = 0.0;
        var score = new Dictionary<string, double>();
        foreach (var (c, d, w) in items)
        {
            if (c != cat || !(w > 0)) continue;
            if (string.IsNullOrEmpty(d)) plain += w;
            else score[d] = score.GetValueOrDefault(d) + w;
        }
        string? best = null;
        foreach (var (d, w) in score)
        {
            var b = best == null ? plain : score[best];
            if (w > b + 1e-9 || (best != null && Math.Abs(w - b) <= 1e-9 && Rank(d) > Rank(best))) best = d;
        }
        return best;
        static int Rank(string d) => DetailOrder.ToList().IndexOf(d);
    }

    private static (string? Cat, string? Detail) CatAndDetail(IEnumerable<(string? Cat, string? Detail, double W)> items, double wetShare)
    {
        var list = items.ToArray();
        var cat = FuseCategory(list.Select(v => (v.Cat, v.W)), wetShare);
        return (cat, FuseDetail(list, cat));
    }

    private sealed class Source(JsonElement data)
    {
        public JsonElement Current { get; } = data.Get("current");
        public IReadOnlyList<JsonElement> Hours { get; } = data.Get("hourly").Rows().ToArray();
        public IReadOnlyList<JsonElement> Days { get; } = data.Get("daily").Rows().ToArray();
        public JsonElement Observation { get; } = data.Get("obs");
        public bool Observed { get; } = data.Flag("observed");
        public bool Na { get; } = data.Flag("na");
        public string? Reason { get; } = data.NonEmpty("reason");
        public string? Error { get; } = data.NonEmpty("error");
        public string? StaleError { get; } = data.NonEmpty("staleError");
        public double? Age { get; } = data.Num("staleAgeMs");
        public string Id { get; } = data.Text("source") ?? "";
        public string? Label { get; } = data.Text("label");
        public string Family => data.NonEmpty("upstream") ?? Id;
        // local bias correction applied before fusion (BiasCorrection.ApplyToSources); null when absent
        public JsonElement Bias { get; } = data.Get("bias").Truthy() ? data.Get("bias") : NullJson;
        public bool Usable => !Na && Error == null;
    }

    private static string? StationKey(string? station) =>
        string.IsNullOrEmpty(station) ? null : Regex.Replace(station.ToUpperInvariant(), "^K(?=[A-Z0-9]{3}$)", "");

    public FusedWeather Fuse(IEnumerable<JsonElement> input, FusionOptions options)
    {
        var all = input.Where(s => s.Truthy()).Select(s => new Source(s)).ToArray();
        var usable = all.Where(s => s.Usable).ToArray();
        var families = usable.GroupBy(s => s.Family).ToDictionary(g => g.Key, g => g.Count());
        double UserWeight(Source s) => options.UserWeights.Get(s.Id) is var weight && weight.HasValue()
            ? weight.Num(allowEmpty: true) ?? double.NaN : 1;
        double BaseWeight(Source s, bool current) =>
            priors.ForecastWeight(s.Id) * UserWeight(s) * (1.0 / families[s.Family]) * StaleFactor(s.Age, current);

        var today = LocalDate(options.Now, options.TzOffset);
        var daily = usable.SelectMany(s => s.Days.Select(d => (Source: s, Data: d)))
            .GroupBy(v => v.Data.Text("date") ?? "").Where(g => string.CompareOrdinal(g.Key, today) >= 0)
            .OrderBy(g => g.Key, StringComparer.Ordinal).Take(7).Select(group =>
            {
                // lwMax / lwMin: local skill factors on the temperature weights (bias correction), 1 when absent
                double Skill(JsonElement d, string field) =>
                    (field == "max" ? d.Num("lwMax") : field == "min" ? d.Num("lwMin") : null) ?? 1;
                double? Pick(string field) => FuseNumber(group.Select(v =>
                    new NumberVote(v.Data.Num(field), BaseWeight(v.Source, false) * Skill(v.Data, field), v.Source.Id)), field).Value;

                var om = group.FirstOrDefault(v => v.Source.Id == "om_best").Data;
                if (!om.HasValue()) om = group.First().Data;
                var qw = group.FirstOrDefault(v => v.Source.Id == "qw").Data;
                var (cat, detail) = CatAndDetail(group.Select(v => (v.Data.Text("cat"), v.Data.NonEmpty("detail"),
                    BaseWeight(v.Source, false))), priors.PrecipCall.DailyWetShare);
                var day = ToJson(new
                {
                    date = group.Key, max = Pick("max"), min = Pick("min"), pop = Pick("pop"), cat, detail,
                    uv = Pick("uv")
                });
                foreach (var field in new[] { "sunrise", "sunset" })
                {
                    var time = qw.Get(field).Truthy() ? qw.Get(field) : om.Get(field);
                    if (time.ValueKind != JsonValueKind.Undefined) day = day.With((field, time));
                }
                return day;
            }).ToArray();

        bool IsDay(long time)
        {
            var day = daily.FirstOrDefault(d => d.Text("date") == LocalDate(time, options.TzOffset));
            var rise = day.Epoch("sunrise");
            var set = day.Epoch("sunset");
            if (rise is not (null or 0) && set is not (null or 0)) return time >= rise && time < set;
            return DateTimeOffset.FromUnixTimeMilliseconds(time + options.TzOffset * 1000L).Hour is >= 6 and < 18;
        }

        var startHour = (long)Math.Floor(options.Now / (double)Hour) * Hour;
        var hourly = usable.SelectMany(s => s.Hours.Where(h => h.Epoch("t") != null)
                .Select(h => (Source: s, Data: h, Time: (long)Round(h.Epoch("t")!.Value / (double)Hour) * Hour)))
            .Where(v => v.Time >= startHour && v.Time < startHour + 25 * Hour)
            .GroupBy(v => v.Time).OrderBy(g => g.Key).Select(group =>
            {
                double? Pick(string field) => FuseNumber(group.Select(v =>
                    new NumberVote(v.Data.Num(field), BaseWeight(v.Source, false) *
                        (field == "temp" ? v.Data.Num("lw") ?? 1 : 1), v.Source.Id)), field).Value;
                var (cat, detail) = CatAndDetail(group.Select(v => (v.Data.Text("cat"), v.Data.NonEmpty("detail"),
                    BaseWeight(v.Source, false))), priors.PrecipCall.HourlyWetShare);
                return new FusedHour(group.Key, Pick("temp"), Pick("pop"), cat, detail, IsDay(group.Key));
            }).ToArray();

        // only a source that carries its own station position is an observation; every other "now" is one model-like vote
        var currentSources = usable.Where(s => s.Current.HasValue()).ToArray();
        var observations = new Dictionary<Source, ObservationReport>();
        foreach (var s in currentSources.Where(s => s.Observed && s.Observation.Truthy()))
        {
            var metadata = s.Observation;
            var dz = metadata.Num("elev") is { } elev && options.Elevation is { } locationElevation ? elev - locationElevation : 0;
            var time = s.Current.Epoch("time");
            var age = Math.Max(0, (options.Now - (time is null or 0 ? options.Now : time.Value)) / (double)Minute);
            observations.Add(s, new(metadata.NonEmpty("station"), metadata.Num("distKm") ?? 0, dz, age));
        }

        var models = currentSources.Where(s => !observations.ContainsKey(s) && BaseWeight(s, true) > 0).ToArray();
        var totalModelWeight = models.Sum(s => BaseWeight(s, true));
        var modelFamilies = models.Select(s => s.Family).Distinct().Count();
        var perStation = observations.Values.Select(o => StationKey(o.Station)).OfType<string>()
            .GroupBy(key => key).ToDictionary(g => g.Key, g => g.Count());

        var weighting = options.ObsWeighting ?? priors.ObservationWeighting;
        double Weight(Source s, string field = "temp")
        {
            var errorField = field switch
            {
                "humidity" or "wind" or "pressure" => field,
                "windDeg" => "wind",
                _ => "temp"
            };
            // lw: local skill factor on a model's temperature weight (bias correction)
            if (!observations.TryGetValue(s, out var obs))
                return BaseWeight(s, true) * (errorField == "temp" ? s.Current.Num("lw") ?? 1 : 1);
            if (obs.AgeMin > priors.MaxObservationAge) return 0;
            var station = StationKey(obs.Station);
            var duplicates = station == null ? 1 : perStation[station];
            // 'vote' (backtest #2): a measurement counts like one more forecast. 'variance': weighed against the
            // models' mean (priors.js header). No models: inverse variance alone.
            var w = weighting == "vote" ? priors.DefaultForecastWeight
                : totalModelWeight > 0 ? totalModelWeight * priors.ObservationToModelRatio(errorField,
                    priors.ModelMeanVariance(errorField, modelFamilies),
                    priors.ObservationVariance(errorField, obs.DistKm, obs.Dz, obs.AgeMin))
                : 1 / priors.ObservationVariance(errorField, obs.DistKm, obs.Dz, obs.AgeMin);
            return UserWeight(s) * w / duplicates;
        }

        double? ValueAt(Source s, string field) =>
            s.Current.Num(field) + (field == "temp" && observations.TryGetValue(s, out var obs) ? priors.Lapse * obs.Dz : 0);

        IEnumerable<NumberVote> Field(string field) =>
            currentSources.Select(s => new NumberVote(ValueAt(s, field), Weight(s, field), s.Id));

        var temp = FuseNumber(Field("temp"), "temp");
        var rejected = temp.Rejected.ToHashSet();
        var kept = temp.Kept.ToHashSet();
        var votes = currentSources.Where(s => !rejected.Contains(s.Id))
            .Select(s => (s.Current.Text("cat"), s.Current.NonEmpty("detail"), Weight(s))).ToArray();
        var cat = FuseCategory(votes.Select(v => (v.Item1, v.Item3)));
        var detail = FuseDetail(votes, cat);
        var qwc = currentSources.FirstOrDefault(s => s.Id == "qw" && s.Age is null or 0)?.Current ?? default;
        var wind = FuseNumber(Field("wind"), "wind").Value;
        var windDeg = FuseAngle(Field("windDeg"));
        var current = currentSources.Length == 0 ? ToJson<object?>(null) : ToJson(new
        {
            temp = temp.Value, spread = temp.N > 1 ? temp.Spread : null, n = temp.N,
            feels = FuseNumber(Field("feels"), "feels").Value,
            humidity = FuseNumber(Field("humidity"), "humidity").Value,
            pressure = FuseNumber(Field("pressure"), "pressure").Value,
            wind, windDeg, windDir = WindDirection(windDeg), windScale = Beaufort(wind), cat, detail,
            catZh = cat == null ? "" : (qwc.Text("cat") == cat ? qwc.NonEmpty("text") : null) ?? Categories[cat].Zh,
            uv = qwc.Num("uv") ?? daily.FirstOrDefault().Num("uv"), visibility = qwc.Num("visibility"),
            isDay = IsDay(options.Now)
        });

        var keptWeight = currentSources.Where(s => kept.Contains(s.Id)).Sum(s => Weight(s));
        // shares per forecast horizon (fuse.js meanShares): the mean share each source really has in the fused temperatures,
        // with its local skill factor and after outlier rejection: over the next 48 hours, and over the max and min of
        // days 3–7. A source that stops early (regional models after 2–3 days) has 0 in the hours and days it does not reach.
        static Func<Source, double> MeanShares(IEnumerable<(string Field, NumberVote[] Items)> groups)
        {
            var sum = new Dictionary<string, double>();
            var n = 0;
            foreach (var (field, items) in groups)
            {
                var accepted = FuseNumber(items, field).Kept;
                var votes = items.Where(i => i.V is { } v && double.IsFinite(v) && i.W > 0 && accepted.Contains(i.S)).ToArray();
                var total = votes.Sum(i => i.W);
                if (!(total > 0)) continue;
                n++;
                foreach (var i in votes) sum[i.S ?? ""] = sum.GetValueOrDefault(i.S ?? "") + i.W / total;
            }
            return s => n > 0 ? sum.GetValueOrDefault(s.Id) / n : 0;
        }
        var shareHours = MeanShares(usable.SelectMany(s => s.Hours.Where(h => h.Epoch("t") != null)
                .Select(h => (Source: s, Data: h, Time: (long)Round(h.Epoch("t")!.Value / (double)Hour) * Hour)))
            .Where(v => v.Time >= startHour && v.Time < startHour + 48 * Hour)
            .GroupBy(v => v.Time).OrderBy(g => g.Key)
            .Select(g => ("temp", g.Select(v => new NumberVote(v.Data.Num("temp"),
                BaseWeight(v.Source, false) * (v.Data.Num("lw") ?? 1), v.Source.Id)).ToArray())));
        var shareDays = MeanShares(daily.Skip(2).Select(d => d.Text("date")).SelectMany(date =>
            new[] { ("max", "lwMax"), ("min", "lwMin") }.Select(f => (f.Item1, usable
                .SelectMany(s => s.Days.Where(d => d.Text("date") == date).Select(d => new NumberVote(d.Num(f.Item1),
                    BaseWeight(s, false) * (d.Num(f.Item2) ?? 1), s.Id))).ToArray()))));

        var reports = all.Select(s =>
        {
            var hasCurrent = s.Usable && s.Current.HasValue();
            var weight = hasCurrent ? Weight(s) : 0;
            var status = s.Na ? "na" : !s.Usable ? "failed" : rejected.Contains(s.Id) ? "rejected" :
                s.Age is null or 0 ? "ok" : "stale";
            var obs = observations.TryGetValue(s, out var o) ? o with
            {
                DistKm = Round(o.DistKm * 10) / 10, Dz = Round(o.Dz), AgeMin = Round(o.AgeMin)
            } : null;
            return new SourceReport(s.Id, s.Label, status, s.Usable,
                s.Error ?? (s.Na ? s.Reason ?? "此地点不适用" : null) ?? s.StaleError,
                hasCurrent ? ValueAt(s, "temp") : null, s.Usable && double.IsFinite(weight) ? Round(weight * 100) / 100 : null, obs,
                s.Usable && keptWeight > 0 && kept.Contains(s.Id) ? weight / keptWeight : 0,
                new(s.Usable ? shareHours(s) : 0, s.Usable ? shareDays(s) : 0),
                Round((s.Age ?? 0) / Minute), s.Bias);
        }).OrderByDescending(s => s.Share).ThenByDescending(s => s.Weight ?? -1).ToArray();

        return new(current, hourly, daily, options.TzOffset, reports, priors.IsTest);
    }
}
