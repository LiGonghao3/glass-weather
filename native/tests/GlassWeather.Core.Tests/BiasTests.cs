using System.Globalization;
using System.Text.Json;
using GlassWeather.Core.Fusion;
using Xunit;

namespace GlassWeather.Core.Tests;

// Port of bias.test.js: local bias correction — bins, shrink, learning, gate, dedup, prune, apply (no network).
public sealed class BiasTests
{
    private const long H = 3_600_000;
    private const long Day = 24 * H;
    private const double Truth = 10;
    private const string Src = "om_test";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly FusionPriors Priors = FusionPriors.LoadDefault();
    private static readonly BiasCorrection Bias = new(Priors);
    private static readonly BiasParameters B = Priors.Bias!;
    private static readonly int MaxLead = B.LeadHours.Max();
    private static readonly BiasStation Station = new() { Id = "TEST", Lat = 0, Lon = 0, Elev = 0 };

    private static long Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new DateTimeOffset(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string LeadKey(int lead) => lead.ToString(CultureInfo.InvariantCulture);

    private static string HourKey(long t) => t.ToString(CultureInfo.InvariantCulture);

    private static JsonElement Model(object[] hourly, string source = Src) =>
        JsonSerializer.SerializeToElement(new
        {
            source,
            label = source,
            current = (object?)null,
            hourly,
            daily = Array.Empty<object>(),
        }, Web);

    // a station-position forecast series at a constant error, covering every configured lead
    private static JsonElement Series(long now, double error, string source = Src)
    {
        var hourly = new List<object>();
        for (var h = 0; h <= MaxLead + 1; h++) hourly.Add(new { t = now + h * H, temp = Truth + error });
        return Model(hourly.ToArray(), source);
    }

    private static BiasState LearnedState(double bias, int n = 1000, string source = Src)
    {
        var state = BiasCorrection.CreateState(Station);
        var segs = (int)(24 / B.SegmentHours);
        foreach (var lead in B.LeadHours)
        {
            for (var seg = 0; seg < segs; seg++)
                state.Table[$"{source}|temp|{lead}|{seg}"] = new BiasCell { Num = bias, Den = 1, N = n };
            state.Gate[LeadKey(lead)] = new BiasGate
            {
                RawN = 1, BcN = 0, Den = 1, N = (int)Math.Max(n, B.GateMinSamples), Raw = 1, Bc = 0,
            };
        }
        return state;
    }

    // deterministic pseudo-random +/-3 with a fixed seed (mean 0)
    private static Func<double> Mulberry32(uint seed)
    {
        var a = seed;
        return () =>
        {
            a = unchecked(a + 0x6D2B79F5u);
            var x = a;
            x = Imul(x ^ (x >> 15), x | 1);
            x = unchecked(x ^ (x + Imul(x ^ (x >> 7), x | 61)));
            return (x ^ (x >> 14)) / 4294967296.0;
        };
    }

    // Math.imul: 32-bit signed multiply, wrapped
    private static uint Imul(uint a, uint b) => unchecked((uint)((int)a * (int)b));

    // 40/30 days hour by hour, with a chosen forecast error per valid hour; returns the store and the last hour
    private static (BiasState State, long Now) Simulate(int days, Func<long, double> errorAt)
    {
        var state = BiasCorrection.CreateState(Station);
        var start = Utc(2026, 1, 1);
        var now = start;
        for (var i = 0; i < days * 24; i++, now += H)
        {
            var hourly = new List<object>();
            for (var h = 0; h <= MaxLead + 1; h++)
            {
                var t = now + h * H;
                hourly.Add(new { t, temp = Truth + errorAt(t) });
            }
            Bias.Record(state, new[] { Model(hourly.ToArray()) }, now);
            Bias.AddObs(state, now, Truth);
            Bias.Update(state);
            Bias.Prune(state, now);
        }
        return (state, now);
    }

    // ------------------------------------------------------------------ 1
    [Fact]
    public void LeadBinLargestConfiguredLeadNotAboveTheHoursAhead()
    {
        var L = B.LeadHours;
        Assert.Equal(L[0], Bias.LeadBin(-100));                    // below the first lead -> first
        Assert.Equal(L[0], Bias.LeadBin(L[0] - 1e-6));
        Assert.Equal(L[0], Bias.LeadBin(L[0]));
        for (var i = 0; i < L.Count - 1; i++)
        {
            var mid = (L[i] + L[i + 1]) / 2.0;
            Assert.Equal(L[i], Bias.LeadBin(mid));                 // between L[i] and L[i + 1]
            Assert.Equal(L[i + 1], Bias.LeadBin(L[i + 1]));
        }
        Assert.Equal(L[L.Count - 1], Bias.LeadBin(L[L.Count - 1] + 100));   // above the last -> last
    }

    // ------------------------------------------------------------------ 2
    [Fact]
    public void SegmentFourSolarTimeSegments()
    {
        var day = Utc(2026, 1, 1);
        long At(int h, int m) => day + h * H + m * 60_000L;
        int Seg(double hours) => (int)Math.Floor(hours / B.SegmentHours);
        Assert.Equal(Seg(0), Bias.Segment(At(0, 0), 0));
        Assert.Equal(Seg(5 + 59 / 60.0), Bias.Segment(At(5, 59), 0));
        Assert.Equal(Seg(6), Bias.Segment(At(6, 0), 0));
        Assert.Equal(Seg(23 + 59 / 60.0), Bias.Segment(At(23, 59), 0));
        Assert.Equal(Seg(6), Bias.Segment(At(0, 0), 90));          // lon 90 -> 06:00 solar
    }

    // ------------------------------------------------------------------ 3
    [Fact]
    public void ShrinkK0FactorNoDistanceTermHeightDecayAndMaxStation()
    {
        Assert.Null(B.DistanceKm);                                  // this priors file has no distance decay
        var hm = B.HeightM!.Value;
        Assert.Equal(B.K0, Bias.Shrink(0, 0));
        // distanceKm null: the value does not change with distance for an equal height difference
        Assert.Equal(Bias.Shrink(1, 100), Bias.Shrink(199, 100));
        Assert.Equal(Bias.Shrink(0, 0), Bias.Shrink(B.MaxStationKm, 0));
        // k0*exp(-|dz|/heightM), independent of distance within maxStationKm
        foreach (var d in new[] { 0.0, 10.0, B.MaxStationKm / 2, B.MaxStationKm })
        {
            foreach (var dz in new[] { 0.0, 100.0, -250.0, 500.0 })
            {
                var expected = B.K0 * Math.Exp(-Math.Abs(dz) / hm);
                Assert.True(Math.Abs(Bias.Shrink(d, dz) - expected) < 1e-12, $"shrink({d}, {dz})");
            }
        }
        // the height term always decays, with or without a distance term
        for (var i = 1; i < 4; i++)
            Assert.True(Bias.Shrink(1, i * hm / 4) < Bias.Shrink(1, (i - 1) * hm / 4), $"dz {i}");
        Assert.Equal(0.0, Bias.Shrink(10, null));                 // an unknown height difference is not 0 m
        Assert.Equal(0.0, Bias.Shrink(10, double.NaN));
        Assert.Equal(0.0, Bias.Shrink(B.MaxStationKm * 2, 0));
        Assert.Equal(0.0, Bias.Shrink(B.MaxStationKm + 0.001, 0));
        // optional distance term: use a separately configured correction instead of mutating the loaded priors
        var withDistance = new BiasCorrection(B with { DistanceKm = 100 }, _ => 1);
        Assert.Equal(B.K0, withDistance.Shrink(0, 0));
        Assert.True(Math.Abs(withDistance.Shrink(100, 0) - B.K0 * Math.Exp(-1)) < 1e-12);
        for (var i = 1; i < 4; i++)
            Assert.True(withDistance.Shrink(i * 10, 0) < withDistance.Shrink((i - 1) * 10, 0), $"distance {i}");
        Assert.Null(B.DistanceKm);
    }

    // ------------------------------------------------------------------ 4
    [Fact]
    public void ConvergenceConstantErrorLearnedForEveryLeadAndSegment()
    {
        var (state, now) = Simulate(40, _ => 2);
        var segs = (int)(24 / B.SegmentHours);
        foreach (var lead in B.LeadHours)
        {
            for (var seg = 0; seg < segs; seg++)
            {
                var got = Bias.StateBias(state, Src, "temp", lead, seg);
                var expected = 2 * got.N / (got.N + B.N0);
                Assert.True(got.N > 100, $"lead {lead} seg {seg} n={got.N}");
                Assert.True(Math.Abs(got.Bias - expected) < 0.05, $"lead {lead} seg {seg}: {got.Bias} vs {expected}");
            }
        }
        var at = now + 6 * H;
        var c = Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp", at, 6, 0);
        var sb = Bias.StateBias(state, Src, "temp", 6, Bias.Segment(at, 0));
        Assert.Equal("active", c.Status);
        Assert.True(Math.Abs(c.Value - 2 * sb.N / (sb.N + B.N0)) < 1e-12, $"correction {c.Value}");
        Assert.True(Math.Abs(c.Value - 2) < 0.1, $"correction {c.Value}");
    }

    // ------------------------------------------------------------------ 5
    [Fact]
    public void StartUpShrinkageFirstScoredSample()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var lead = B.LeadHours[0];
        var at = now + lead * H;
        const double e = 3;
        Bias.Record(state, new[] { Model(new object[] { new { t = at, temp = Truth + e } }) }, now);
        Bias.AddObs(state, at, Truth);
        Bias.Update(state);
        var got = Bias.StateBias(state, Src, "temp", lead, Bias.Segment(at, 0));
        Assert.Equal(1, got.N);
        Assert.True(Math.Abs(got.Bias - e / (1 + B.N0)) < 1e-12, $"bias {got.Bias}");
        // the gate still holds it back until gate.minSamples; with the gate open it is the applied correction
        Assert.Equal("learning", Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp", at, lead, 0).Status);
        state.Gate[LeadKey(lead)] = new BiasGate
        {
            RawN = 1, BcN = 0, Den = 1, N = (int)B.GateMinSamples, Raw = 1, Bc = 0,
        };
        var c = Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp", at, lead, 0);
        Assert.Equal("active", c.Status);
        Assert.True(Math.Abs(c.Value - e / (1 + B.N0)) < 1e-12, $"applied {c.Value}");
    }

    // ------------------------------------------------------------------ 6
    [Fact]
    public void StateMaeNullBeforeSampleThenZeroAndOne()
    {
        var empty = BiasCorrection.CreateState(Station);
        Assert.Null(Bias.StateMae(empty, Src, "temp", B.LeadHours[0], 0));

        // constant +2: the learned bias removes the error, so the error after correction goes to 0
        var constant = Simulate(40, _ => 2).State;
        var learned = Bias.StateMae(constant, Src, "temp", 1, 0);
        Assert.True(learned != null && Math.Abs(learned.Value) < 0.01, $"constant +2 MAE {learned}");

        // errors alternating +/-1 day by day in the same key: the bias stays near 0 and the MAE stays near 1
        var start = Utc(2026, 1, 1);
        var alternating = Simulate(40, t => Math.Floor((t - start) / (double)Day) % 2 != 0 ? 1 : -1).State;
        var alt = Bias.StateMae(alternating, Src, "temp", 1, 0);
        Assert.True(alt != null && Math.Abs(alt.Value - 1) < 0.05, $"alternating +/-1 MAE {alt}");
    }

    // ------------------------------------------------------------------ 7
    [Fact]
    public void DistanceShrinkInCorrectionFor()
    {
        var state = LearnedState(2, 1000);
        var now = Utc(2026, 1, 10, 6);
        var at = now + 6 * H;
        var full = Bias.CorrectionFor(new[] { new BiasLearn(state, 1, 30) }, Src, "temp", at, 6, 0);
        var half = Bias.CorrectionFor(new[] { new BiasLearn(state, 0.5, 30) }, Src, "temp", at, 6, 0);
        Assert.Equal("active", full.Status);
        Assert.Equal("active", half.Status);
        Assert.True(Math.Abs(half.Value - full.Value / 2) < 1e-12, $"{half.Value} vs {full.Value / 2}");
        var zero = Bias.CorrectionFor(new[] { new BiasLearn(state, 0, 30) }, Src, "temp", at, 6, 0);
        Assert.Equal(new BiasValue(0, 0, "none"), zero);
        Assert.Equal(new BiasValue(0, 0, "none"),
            Bias.CorrectionFor(Array.Empty<BiasLearn>(), Src, "temp", at, 6, 0));
    }

    // ------------------------------------------------------------------ 8
    [Fact]
    public void CorrectionForBeyondMaxLeadHoursIsOff()
    {
        var state = LearnedState(2, 1000);
        var now = Utc(2026, 1, 10, 6);
        var ahead = B.MaxLeadHours + 1;
        Assert.Equal(new BiasValue(0, 0, "off"),
            Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp", now + (long)(ahead * H), ahead, 0));
        // exactly at the limit the same learned state still corrects
        var inside = Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp",
            now + (long)(B.MaxLeadHours * H), B.MaxLeadHours, 0);
        Assert.Equal("active", inside.Status);
    }

    // ------------------------------------------------------------------ 9
    [Fact]
    public void TwoStationsCombineWeighted()
    {
        var s1 = LearnedState(1.5, 1000);
        var s2 = LearnedState(-0.5, 1000);
        var now = Utc(2026, 1, 10, 6);
        var at = now + 6 * H;
        double k1 = 0.8, k2 = 0.3;
        var b1 = Bias.StateBias(s1, Src, "temp", 6, Bias.Segment(at, 0)).Bias;
        var b2 = Bias.StateBias(s2, Src, "temp", 6, Bias.Segment(at, 0)).Bias;
        var expected = ((k1 * b1 + k2 * b2) / (k1 + k2)) * ((k1 * k1 + k2 * k2) / (k1 + k2));
        var got = Bias.CorrectionFor(new[] { new BiasLearn(s1, k1), new BiasLearn(s2, k2) },
            Src, "temp", at, 6, 0);
        Assert.Equal("active", got.Status);
        Assert.True(Math.Abs(got.Value - expected) < 1e-12, $"{got.Value} vs {expected}");
    }

    // ------------------------------------------------------------------ 10
    [Fact]
    public void GateStaysClosedWhenCorrectingDoesNotHelp()
    {
        // errors are random +3/-3 (fixed seed, mean 0): there is no bias to learn, so the correction is noise
        var start = Utc(2026, 1, 1);
        var rnd = Mulberry32(1);
        var sign = new Dictionary<long, double>();
        double ErrorAt(long t)
        {
            var h = (long)Math.Floor((t - start) / (double)H);
            if (!sign.TryGetValue(h, out var value)) sign[h] = value = rnd() < 0.5 ? -3 : 3;
            return value;
        }
        var (state, _) = Simulate(30, ErrorAt);
        var min = B.GateMinSamples;
        foreach (var lead in B.LeadHours)
        {
            Assert.True(state.Gate.TryGetValue(LeadKey(lead), out var gate), $"no gate for lead {lead}");
            Assert.True((gate!.N >= min && gate.Bc < gate.Raw) == Bias.GateOpen(state, lead),
                $"rule lead {lead}");
        }
        var longLeads = B.LeadHours.Where(L => L >= MaxLead / 2.0).ToArray();
        var closed = longLeads.All(L => !Bias.GateOpen(state, L));
        var notLower = longLeads.All(L => state.Gate[LeadKey(L)].Bc >= state.Gate[LeadKey(L)].Raw);
        Assert.True(closed || notLower, "gate must stay closed or corrected MAE must not be lower");
    }

    // ------------------------------------------------------------------ 11
    [Fact]
    public void GateOpensWhenCorrectingHelps()
    {
        var (state, _) = Simulate(30, _ => 2);
        foreach (var lead in B.LeadHours)
        {
            var g = state.Gate[LeadKey(lead)];
            Assert.True(g.N >= B.GateMinSamples, $"lead {lead} n={g.N}");
            Assert.True(g.Bc < g.Raw, $"lead {lead} raw={g.Raw} bc={g.Bc}");
            Assert.True(Bias.GateOpen(state, lead), $"lead {lead}");
        }
    }

    // ------------------------------------------------------------------ 12
    [Fact]
    public void RecordEveryHourOfEveryLeadBinOnce()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var sources = new[] { Series(now, 2), Series(now, -1, "om_other") };
        for (var i = 0; i < 4; i++) Bias.Record(state, sources, now + i * 15 * 60_000L);
        Assert.Equal(sources.Length * (MaxLead + 1), state.Pending.Count);   // the series reaches MaxLead + 1 hours ahead
        Assert.All(state.Pending, p => Assert.Equal(Bias.LeadBin((p.T - now) / (double)H), p.Lead));
        var ids = state.Pending.Select(p => $"{p.S}|{p.Lead}|{p.T}").ToHashSet();
        Assert.Equal(state.Pending.Count, ids.Count);
    }

    // ------------------------------------------------------------------ 23 (bias.test.js numbering)
    [Fact]
    public void RecordTheLatestForecastInsideABinWins()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var at = now + 30 * H;                                     // bin 24 (24–47 h ahead) at now and 3 h later
        JsonElement[] One(double temp) => [Model([new { t = at, temp }])];
        (int, double)[] Stored() => state.Pending.Select(p => (p.Lead, p.V!["temp"])).ToArray();
        Bias.Record(state, One(11), now);
        Bias.Record(state, One(12), now + 3 * H);
        Assert.Equal([(24, 12.0)], Stored());
        Bias.Record(state, One(13), now + 7 * H);                  // 23 h ahead: the next bin, a new entry
        Assert.Equal([(24, 12.0), (12, 13.0)], Stored());
        state.Pending[1].Done = true;
        Bias.Record(state, One(14), now + 8 * H);
        Assert.Equal(13.0, state.Pending[1].V!["temp"]);           // a scored entry is not replaced
        var far = BiasCorrection.CreateState(Station);
        var last = now + (long)(B.MaxLeadHours - 1) * H;
        Bias.Record(far, [Model([new { t = last, temp = 1 }, new { t = last + H, temp = 1 }])], now);
        Assert.Equal([last], far.Pending.Select(p => p.T));
    }

    // ------------------------------------------------------------------ 24
    [Fact]
    public void APcOnForPartOfTheDayLearnsEveryTimeOfDay()
    {
        var state = BiasCorrection.CreateState(Station);
        var start = Utc(2026, 1, 1);
        for (var i = 0; i < 20 * 24; i++)
        {
            var now = start + i * H;
            Bias.AddObs(state, now, Truth);
            if (DateTimeOffset.FromUnixTimeMilliseconds(now).Hour is 15 or 18 or 21 or 0 or 3) Bias.Record(state, [Series(now, 2)], now);
            Bias.Update(state);
            Bias.Prune(state, now);
        }
        foreach (var lead in B.LeadHours.Where(l => l >= 24 && l < MaxLead))
            for (var seg = 0; seg < 4; seg++)
                Assert.True(Bias.StateBias(state, Src, "temp", lead, seg).N >= 80, $"lead {lead} seg {seg}");
        Assert.True(Bias.GateOpen(state, 24));
    }

    // ------------------------------------------------------------------ 25
    [Fact]
    public void MemoryCountsSegmentHoursSamplesADay()
    {
        var state = BiasCorrection.CreateState(Station);
        var lead = B.LeadHours[0];
        var at = Utc(2026, 1, 1, 6);
        Bias.Record(state, [Model([new { t = at, temp = Truth + 1 }])], at - lead * H);
        Bias.AddObs(state, at, Truth);
        Assert.True(Bias.Update(state));
        Assert.False(Bias.Update(state));
        Assert.Equal(1 / (B.MemoryDays * B.SegmentHours), state.Table[$"{Src}|temp|{lead}|{Bias.Segment(at, 0)}"].Den, 15);
    }

    // ------------------------------------------------------------------ 26
    [Fact]
    public void GateAndSkillMeanOnlyCountSourcesWithAWeight()
    {
        Assert.False(Bias.Used("om_cma"));
        Assert.False(Bias.Used("om_best"));
        var state = BiasCorrection.CreateState(Station);
        var lead = B.LeadHours[0];
        var now = Utc(2026, 1, 1, 5);
        var at = now + lead * H;
        Bias.Record(state, [Model([new { t = at, temp = Truth + 1 }]), Model([new { t = at, temp = Truth - 9 }], "om_cma")], now);
        Bias.AddObs(state, at, Truth);
        Bias.Update(state);
        Assert.Equal(1, state.Gate[LeadKey(lead)].Raw, 12);
        Assert.Equal(1, Bias.StateBias(state, "om_cma", "temp", lead, Bias.Segment(at, 0)).N);   // still learned
        var none = BiasCorrection.CreateState(Station);
        Bias.Record(none, [Model([new { t = at, temp = Truth }], "om_best")], now);
        Bias.AddObs(none, at, Truth);
        Bias.Update(none);
        Assert.Empty(none.Gate);

        var s = BiasCorrection.CreateState(Station);
        foreach (var (source, mae) in new[] { ("a", 0.5), ("b", 1.0), ("om_best", 0.3) })
            foreach (var l in B.LeadHours)
                for (var seg = 0; seg < 4; seg++) s.Table[$"{source}|temp|{l}|{seg}"] = new() { Den = 1, N = 100, Ad = mae };
        JsonElement Mk(string source) => JsonSerializer.SerializeToElement(new
        {
            source, current = new { time = now, temp = 10 }, hourly = Array.Empty<object>(), daily = Array.Empty<object>(),
        }, Web);
        var a = Bias.ApplyToSources([Mk("a"), Mk("b"), Mk("om_best")], [new(s, 1, 5)], now)[0];
        Assert.Equal(1 + 100 / (100 + B.N0) * 0.3, a.GetProperty("current").GetProperty("lw").GetDouble(), 12);   // as without om_best
    }

    [Fact]
    public void AStationThatCannotBeUsedReportsStatusHeight()
    {
        var now = Utc(2026, 1, 10, 6);
        var source = Model([new { t = now, temp = 10 }]);
        var result = Bias.ApplyToSources([source], [new(LearnedState(1.5), 0, 12.3)], now)[0];
        Assert.Equal("height", result.GetProperty("bias").GetProperty("status").GetString());
        Assert.Equal(10, result.GetProperty("hourly")[0].GetProperty("temp").GetDouble());
        Assert.Equal("none", Bias.ApplyToSources([source], [], now)[0].GetProperty("bias").GetProperty("status").GetString());
    }

    // ------------------------------------------------------------------ 27
    [Fact]
    public void AnOldStoreKeepsItsTableAndItsGatesStartOver()
    {
        var state = LearnedState(2);
        state.V = 1;
        state.PopGate["1"] = new() { N = 99 };
        Bias.AddObs(state, Utc(2026, 1, 1), 1);
        var loaded = BiasState.FromJson(state.ToJson())!;
        Assert.Equal(2, loaded.V);
        Assert.Empty(loaded.Gate);
        Assert.Empty(loaded.PopGate);
        Assert.Equal(state.Table.Count, loaded.Table.Count);
        Assert.Single(loaded.Obs);
        loaded.Gate["1"] = new() { N = 5 };
        Assert.Equal(5, BiasState.FromJson(loaded.ToJson())!.Gate["1"].N);   // a v2 store is left alone
        Assert.Equal(2, BiasCorrection.CreateState(Station).V);
    }

    // ------------------------------------------------------------------ 13
    [Fact]
    public void AddObsIgnoresFarAndKeepsClosest()
    {
        var hour = Utc(2026, 1, 1, 5);
        var a = BiasCorrection.CreateState(Station);
        Bias.AddObs(a, hour + 25 * 60_000L, 20);
        Assert.Empty(a.Obs);                                        // too far from the hour

        var late = hour - 5 * 60_000L;                              // :55 of the previous hour, 5 min from this one
        var near = hour + 2 * 60_000L;                              // :02, 2 min from this one
        var b = BiasCorrection.CreateState(Station);
        Bias.AddObs(b, late, 11);
        Bias.AddObs(b, near, 12);
        Assert.Equal(12.0, b.Obs[HourKey(hour)]["temp"]);
        var c = BiasCorrection.CreateState(Station);
        Bias.AddObs(c, near, 12);
        Bias.AddObs(c, late, 11);
        Assert.Equal(12.0, c.Obs[HourKey(hour)]["temp"]);
    }

    // ------------------------------------------------------------------ 14
    [Fact]
    public void PruneOldPendingAndObservationsKeepsTable()
    {
        var now = Utc(2026, 3, 1);
        var state = BiasCorrection.CreateState(Station);
        state.Pending = new List<BiasPending>
        {
            new() { T = now - 2 * Day - 1 },
            new() { T = now - 2 * Day },
            new() { T = now - Day },
            new() { T = now - H, Done = true },
            new() { T = now + H },
        };
        state.Obs = new Dictionary<string, Dictionary<string, double>>
        {
            [HourKey(now - (long)((B.KeepDays + 1) * Day))] = new() { ["temp"] = 1 },
            [HourKey(now - (long)((B.KeepDays - 1) * Day))] = new() { ["temp"] = 2 },
        };
        state.Table["om_test|temp|1|0"] = new BiasCell { Num = 1, Den = 1, N = 5 };
        var output = Bias.Prune(state, now);
        Assert.Same(state, output);
        Assert.Equal(new[] { now - 2 * Day, now - Day, now + H }, state.Pending.Select(p => p.T).ToArray());
        Assert.Equal(new[] { now - (long)((B.KeepDays - 1) * Day) },
            state.Obs.Keys.Select(k => long.Parse(k, CultureInfo.InvariantCulture)).ToArray());
        var kept = state.Table["om_test|temp|1|0"];
        Assert.Equal(1.0, kept.Num);
        Assert.Equal(1.0, kept.Den);
        Assert.Equal(5, kept.N);
    }

    // ------------------------------------------------------------------ 15
    [Fact]
    public void ApplyToSourcesCorrectsModelsAndLeavesOthersUntouched()
    {
        var state = LearnedState(1.5, 1000);
        var now = Utc(2026, 1, 10, 6);
        double k = 1;
        var b = Bias.StateBias(state, Src, "temp", B.LeadHours[0], Bias.Segment(now, 0)).Bias * k;
        var source = JsonSerializer.SerializeToElement(new
        {
            source = Src,
            label = Src,
            current = new { time = now, temp = 10, humidity = 50 },
            hourly = new object[]
            {
                new { t = now, temp = 10 },
                new { t = now + B.LeadHours[0] * H, temp = 11 },
                new { t = now + B.LeadHours[1] * H, temp = 12 },
            },
            daily = new object[] { new { date = "2026-01-10", max = 15, min = 5 } },
        }, Web);
        var learn = new[] { new BiasLearn(state, k, 12.34) };
        var output = Bias.ApplyToSources(new[] { source }, learn, now, 0, 0)[0];
        Assert.True(Math.Abs(output.GetProperty("current").GetProperty("temp").GetDouble() - (10 - b)) < 1e-9,
            $"current {output.GetProperty("current").GetProperty("temp").GetDouble()}");
        var outputHourly = output.GetProperty("hourly");
        var sourceHourly = source.GetProperty("hourly");
        for (var i = 0; i < sourceHourly.GetArrayLength(); i++)
        {
            var got = outputHourly[i].GetProperty("temp").GetDouble();
            var expected = sourceHourly[i].GetProperty("temp").GetDouble() - b;
            Assert.True(Math.Abs(got - expected) < 1e-9, $"hourly {i}");
        }
        var outputDaily = output.GetProperty("daily");
        Assert.True(Math.Abs(outputDaily[0].GetProperty("max").GetDouble() - (15 - b)) < 1e-9,
            $"max {outputDaily[0].GetProperty("max").GetDouble()}");
        Assert.True(Math.Abs(outputDaily[0].GetProperty("min").GetDouble() - (5 - b)) < 1e-9,
            $"min {outputDaily[0].GetProperty("min").GetDouble()}");
        var outputBias = output.GetProperty("bias");
        Assert.Equal("active", outputBias.GetProperty("status").GetString());
        Assert.Equal(Math.Floor(b * 100 + 0.5) / 100, outputBias.GetProperty("value").GetDouble());
        Assert.Equal(1000, outputBias.GetProperty("n").GetInt32());
        Assert.Equal(Station.Id, outputBias.GetProperty("station").GetString());
        Assert.Equal(12.3, outputBias.GetProperty("distKm").GetDouble());

        var plain = Bias.ApplyToSources(new[] { source }, Array.Empty<BiasLearn>(), now, 0, 0)[0];
        // no learning station -> no correction, but the local-skill factor defaults to 1 everywhere
        var plainCurrent = plain.GetProperty("current");
        var sourceCurrent = source.GetProperty("current");
        Assert.Equal(sourceCurrent.GetProperty("time").GetInt64(), plainCurrent.GetProperty("time").GetInt64());
        Assert.Equal(10.0, plainCurrent.GetProperty("temp").GetDouble());
        Assert.Equal(50.0, plainCurrent.GetProperty("humidity").GetDouble());
        Assert.Equal(1.0, plainCurrent.GetProperty("lw").GetDouble());
        var plainHourly = plain.GetProperty("hourly");
        Assert.Equal(sourceHourly.GetArrayLength(), plainHourly.GetArrayLength());
        for (var i = 0; i < sourceHourly.GetArrayLength(); i++)
        {
            Assert.Equal(sourceHourly[i].GetProperty("t").GetInt64(), plainHourly[i].GetProperty("t").GetInt64());
            Assert.Equal(sourceHourly[i].GetProperty("temp").GetDouble(),
                plainHourly[i].GetProperty("temp").GetDouble());
            Assert.Equal(1.0, plainHourly[i].GetProperty("lw").GetDouble());
        }
        var plainDaily = plain.GetProperty("daily");
        var sourceDaily = source.GetProperty("daily");
        Assert.Equal(sourceDaily[0].GetProperty("date").GetString(), plainDaily[0].GetProperty("date").GetString());
        Assert.Equal(15.0, plainDaily[0].GetProperty("max").GetDouble());
        Assert.Equal(5.0, plainDaily[0].GetProperty("min").GetDouble());
        Assert.Equal(1.0, plainDaily[0].GetProperty("lwMax").GetDouble());
        Assert.Equal(1.0, plainDaily[0].GetProperty("lwMin").GetDouble());
        var plainBias = plain.GetProperty("bias");
        Assert.Equal("none", plainBias.GetProperty("status").GetString());
        Assert.Equal(0.0, plainBias.GetProperty("value").GetDouble());
        Assert.Equal(0, plainBias.GetProperty("n").GetInt32());

        var observed = JsonSerializer.SerializeToElement(new
        {
            source = "metar",
            observed = true,
            obs = new { station = "X" },
            current = new { temp = 5 },
            hourly = new object[] { new { t = now, temp = 5 } },
            daily = Array.Empty<object>(),
        }, Web);
        Assert.Equal(observed.GetRawText(), Bias.ApplyToSources(new[] { observed }, learn, now, 0, 0)[0].GetRawText());
        var failed = JsonSerializer.SerializeToElement(new { source = "x", error = "boom" }, Web);
        var na = JsonSerializer.SerializeToElement(new { source = "y", na = true }, Web);
        var untouched = Bias.ApplyToSources(new[] { failed, na }, learn, now, 0, 0);
        Assert.Equal(failed.GetRawText(), untouched[0].GetRawText());
        Assert.Equal(na.GetRawText(), untouched[1].GetRawText());
    }

    // ------------------------------------------------------------------ 16
    [Fact]
    public void ApplyToSourcesLocalSkillFactors()
    {
        var now = Utc(2026, 1, 10, 6);
        var state = BiasCorrection.CreateState(Station);
        var segs = (int)(24 / B.SegmentHours);
        void LearnMae(string source, double mae)
        {
            foreach (var lead in B.LeadHours)
            {
                for (var seg = 0; seg < segs; seg++)
                    // ad/den = MAE
                    state.Table[$"{source}|temp|{lead}|{seg}"] =
                        new BiasCell { Num = 0, Den = 1, N = 100, Ad = mae };
            }
        }
        LearnMae("a", 0.5);
        LearnMae("b", 1.0);
        JsonElement Mk(string source, double temp) => JsonSerializer.SerializeToElement(new
        {
            source,
            label = source,
            current = new { time = now, temp },
            hourly = new object[] { new { t = now, temp } },
            daily = new object[] { new { date = "2026-01-10", max = temp, min = temp } },
        }, Web);
        var observed = JsonSerializer.SerializeToElement(new
        {
            source = "metar",
            observed = true,
            obs = new { station = "X" },
            current = new { temp = 5 },
            hourly = Array.Empty<object>(),
            daily = Array.Empty<object>(),
        }, Web);
        var result = Bias.ApplyToSources(
            new[] { Mk("a", 10), Mk("b", 11), Mk("c", 12), observed },
            new[] { new BiasLearn(state, 1, 5) }, now, 0, 0);
        var a = result[0];
        var b = result[1];
        var c = result[2];
        // inv = 1/max(MAE, 0.3)^2: inv(a) = 4, inv(b) = 1, mean = 2.5
        // full step lw(a) = 1.3, lw(b) = 0.7; with n = 100 samples only n/(n+n0) of the step
        var ramp = 100 / (100 + B.N0);
        double la = 1 + ramp * 0.3, lb = 1 - ramp * 0.3;
        Assert.True(Math.Abs(a.GetProperty("current").GetProperty("lw").GetDouble() - la) < 1e-12,
            $"a current lw {a.GetProperty("current").GetProperty("lw").GetDouble()}");
        Assert.True(Math.Abs(a.GetProperty("hourly")[0].GetProperty("lw").GetDouble() - la) < 1e-12,
            $"a hourly lw {a.GetProperty("hourly")[0].GetProperty("lw").GetDouble()}");
        Assert.True(Math.Abs(a.GetProperty("daily")[0].GetProperty("lwMax").GetDouble() - la) < 1e-12,
            $"a lwMax {a.GetProperty("daily")[0].GetProperty("lwMax").GetDouble()}");
        Assert.True(Math.Abs(a.GetProperty("daily")[0].GetProperty("lwMin").GetDouble() - la) < 1e-12,
            $"a lwMin {a.GetProperty("daily")[0].GetProperty("lwMin").GetDouble()}");
        Assert.True(Math.Abs(b.GetProperty("current").GetProperty("lw").GetDouble() - lb) < 1e-12,
            $"b current lw {b.GetProperty("current").GetProperty("lw").GetDouble()}");
        Assert.True(Math.Abs(b.GetProperty("hourly")[0].GetProperty("lw").GetDouble() - lb) < 1e-12,
            $"b hourly lw {b.GetProperty("hourly")[0].GetProperty("lw").GetDouble()}");
        Assert.True(Math.Abs(b.GetProperty("daily")[0].GetProperty("lwMax").GetDouble() - lb) < 1e-12,
            $"b lwMax {b.GetProperty("daily")[0].GetProperty("lwMax").GetDouble()}");
        Assert.True(Math.Abs(b.GetProperty("daily")[0].GetProperty("lwMin").GetDouble() - lb) < 1e-12,
            $"b lwMin {b.GetProperty("daily")[0].GetProperty("lwMin").GetDouble()}");
        // a source without a score at that instant gets 1
        Assert.Equal(1.0, c.GetProperty("current").GetProperty("lw").GetDouble());
        Assert.Equal(1.0, c.GetProperty("hourly")[0].GetProperty("lw").GetDouble());
        Assert.Equal(1.0, c.GetProperty("daily")[0].GetProperty("lwMax").GetDouble());
        Assert.Equal(1.0, c.GetProperty("daily")[0].GetProperty("lwMin").GetDouble());
        // observed sources are untouched
        Assert.Equal(observed.GetRawText(), result[3].GetRawText());
    }

    // ------------------------------------------------------------------ 17
    [Fact]
    public void JsonRoundTripParsedStateBehavesIdentically()
    {
        var state = LearnedState(1.7, 500);
        var copy = BiasState.FromJson(state.ToJson());
        Assert.NotNull(copy);
        var now = Utc(2026, 1, 10, 6);
        foreach (var lead in B.LeadHours)
        {
            var at = now + lead * H;
            var a = Bias.CorrectionFor(new[] { new BiasLearn(state, 0.7) }, Src, "temp", at, lead, 0);
            var b = Bias.CorrectionFor(new[] { new BiasLearn(copy!, 0.7) }, Src, "temp", at, lead, 0);
            Assert.Equal(a, b);
        }
    }

    // ------------------------------------------------------------------ 18
    [Fact]
    public void FreshnessFullForStaleDaysThenEFoldingOverMemoryDays()
    {
        var now = Utc(2026, 1, 30, 6);
        var at = now + 6 * H;
        var stale = B.StaleDays!.Value;
        BiasValue Aged(double days)
        {
            var state = LearnedState(2, 1000);
            foreach (var c in state.Table.Values) c.T = now - (long)(days * Day);
            return Bias.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, "temp", at, 6, 0, now);
        }
        var full = Bias.StateBias(LearnedState(2, 1000), Src, "temp", 6, Bias.Segment(at, 0)).Bias;
        Assert.True(Math.Abs(Aged(0).Value - full) < 1e-12, "fresh");
        Assert.True(Math.Abs(Aged(stale).Value - full) < 1e-12, "exactly staleDays old");
        Assert.True(Math.Abs(Aged(stale + B.MemoryDays).Value - full * Math.Exp(-1)) < 1e-12, "one memory later: 1/e");
        Assert.True(Aged(stale + 5 * B.MemoryDays).Value < full * 0.01, "long gone");
        Assert.Equal("active", Aged(stale + B.MemoryDays).Status);
        // a key without T (store from before) and a call without now count as fresh
        Assert.Equal(1.0, Bias.Freshness(new BiasCell { Num = 1, Den = 1, N = 1 }, now));
        Assert.Equal(1.0, Bias.Freshness(new BiasCell { T = now - 100 * Day }, null));
        // Update() stamps the newest scored valid time, and it survives a JSON round trip
        var (learned, last) = Simulate(2, _ => 2);
        Assert.All(learned.Table.Values, c => Assert.True(c.T is { } t && t <= last));
        Assert.Equal(learned.Table.Values.Select(c => c.T), BiasState.FromJson(learned.ToJson())!.Table.Values.Select(c => c.T));
    }

    // ------------------------------------------------------------------ 19
    [Fact]
    public void FreshnessStaleSkillFactorFadesBackTowardsOne()
    {
        var now = Utc(2026, 1, 30, 6);
        var state = BiasCorrection.CreateState(Station);
        var old = now - (long)((B.StaleDays!.Value + B.MemoryDays) * Day);
        foreach (var (source, mae) in new[] { ("a", 0.5), ("b", 1.0) })
            foreach (var lead in B.LeadHours)
                for (var seg = 0; seg < (int)(24 / B.SegmentHours); seg++)
                    state.Table[$"{source}|temp|{lead}|{seg}"] = new BiasCell { Num = 0, Den = 1, N = 100, Ad = mae, T = old };
        JsonElement Mk(string source) => JsonSerializer.SerializeToElement(new
        {
            source, label = source, current = new { time = now, temp = 10 }, hourly = Array.Empty<object>(), daily = Array.Empty<object>()
        }, Web);
        var result = Bias.ApplyToSources(new[] { Mk("a"), Mk("b") }, new[] { new BiasLearn(state, 1, 5) }, now, 0, 0);
        // fresh they would be 1 ± ramp·0.3; one memory past staleDays only 1/e of that step is left
        var ramp = 100 / (100 + B.N0);
        var a = result[0].GetProperty("current").GetProperty("lw").GetDouble();
        var b = result[1].GetProperty("current").GetProperty("lw").GetDouble();
        Assert.True(Math.Abs(a - (1 + ramp * 0.3 * Math.Exp(-1))) < 1e-12, $"a {a}");
        Assert.True(Math.Abs(b - (1 - ramp * 0.3 * Math.Exp(-1))) < 1e-12, $"b {b}");
    }

    // ------------------------------------------------------------------ 20
    [Fact]
    public void BadDataImplausibleMeasurementsAreNotStoredAndCannotBlockAGoodReport()
    {
        var hour = Utc(2026, 1, 1, 5);
        var state = BiasCorrection.CreateState(Station);
        Bias.AddObs(state, hour, 99);                      // broken report exactly on the hour
        Assert.Empty(state.Obs);
        Bias.AddObs(state, hour + 5 * 60_000L, 12);        // the good one 5 min later still gets in
        Assert.Equal(12.0, state.Obs[HourKey(hour)]["temp"]);
        Bias.AddObs(state, hour + 2 * 60_000L, -120);
        Assert.Equal(12.0, state.Obs[HourKey(hour)]["temp"]);
    }

    // ------------------------------------------------------------------ 21
    [Fact]
    public void BadDataAForecastErrorAboveMaxErrorIsNotLearned()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var lead = B.LeadHours[0];
        var at = now + lead * H;
        Bias.Record(state, new[]
        {
            Model(new object[] { new { t = at, temp = Truth + B.MaxErrorC!.Value + 1 } }),
            Model(new object[] { new { t = at, temp = Truth + 1 } }, "ok")
        }, now);
        Bias.AddObs(state, at, Truth);
        Bias.Update(state);
        var seg = Bias.Segment(at, 0);
        Assert.Equal(0, Bias.StateBias(state, Src, "temp", lead, seg).N);
        Assert.Equal(1, Bias.StateBias(state, "ok", "temp", lead, seg).N);
        Assert.All(state.Pending, p => Assert.True(p.Done));
        Assert.True(Math.Abs(state.Gate[LeadKey(lead)].Raw - 1) < 1e-12);
    }

    // ------------------------------------------------------------------ 22
    [Fact]
    public void SkillFactorsStartNearOneOneLuckySampleDoesNotTakeTheWeight()
    {
        var now = Utc(2026, 1, 10, 6);
        var state = BiasCorrection.CreateState(Station);
        foreach (var (source, mae) in new[] { ("a", 0.1), ("b", 1.5), ("c", 1.5) })
            foreach (var lead in B.LeadHours)
                for (var seg = 0; seg < (int)(24 / B.SegmentHours); seg++)
                    state.Table[$"{source}|temp|{lead}|{seg}"] = new BiasCell { Num = 0, Den = 1, N = 1, Ad = mae };
        JsonElement Mk(string source) => JsonSerializer.SerializeToElement(new
        {
            source, label = source, current = new { time = now, temp = 10 }, hourly = Array.Empty<object>(), daily = Array.Empty<object>()
        }, Web);
        var result = Bias.ApplyToSources(new[] { Mk("a"), Mk("b"), Mk("c") }, new[] { new BiasLearn(state, 1, 5) }, now, 0, 0);
        // full step: lw(a) ≈ 1.89, lw(b) ≈ 0.56; after one sample only 1/(1+n0) of that step
        double invA = 1 / 0.09, invB = 1 / 2.25, mean = (invA + 2 * invB) / 3, ramp = 1 / (1 + B.N0);
        var a = result[0].GetProperty("current").GetProperty("lw").GetDouble();
        var b = result[1].GetProperty("current").GetProperty("lw").GetDouble();
        Assert.True(Math.Abs(a - (1 + ramp * (0.5 * invA / mean - 0.5))) < 1e-12, $"a {a}");
        Assert.True(Math.Abs(b - (1 + ramp * (0.5 * invB / mean - 0.5))) < 1e-12, $"b {b}");
        Assert.True(a < 1.1 && b > 0.95, $"still close to equal: a {a}, b {b}");
    }
}
