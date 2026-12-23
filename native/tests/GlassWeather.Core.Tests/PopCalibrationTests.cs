using System.Globalization;
using System.Text.Json;
using GlassWeather.Core.Fusion;
using Xunit;

namespace GlassWeather.Core.Tests;

// Port of popcal.test.js: local precipitation-probability calibration — bins, shrink, reports, learning,
// time decay (not sample decay), convergence, gate, correctionFor, freshness, apply, prune, JSON (no network).
public sealed class PopCalibrationTests
{
    private const long H = 3_600_000;
    private const long Day = 24 * H;
    private const string Src = "om_test";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly FusionPriors Priors = FusionPriors.LoadDefault();
    private static readonly BiasCorrection Bias = new(Priors);
    private static readonly PopCalibration Pop = new(Priors);
    private static readonly BiasParameters B = Priors.Bias!;
    private static readonly PopCalParameters C = Priors.PopCal!;
    private static readonly double Alpha = 1 / (C.MemoryDays * 24);
    private static readonly int MaxLead = B.LeadHours.Max();
    private static readonly BiasStation Station = new() { Id = "TEST", Lat = 0, Lon = 0, Elev = 0 };

    // test 8's run, reused by tests 9(a) and 15; lazy, so it does not depend on the test order
    private static readonly Lazy<(BiasState State, long Now)> ConvRun =
        new Lazy<(BiasState State, long Now)>(() => Simulate(60));

    private static long Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new DateTimeOffset(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string LeadKey(int lead) => lead.ToString(CultureInfo.InvariantCulture);

    private static string HourKey(long t) => t.ToString(CultureInfo.InvariantCulture);

    private static string Key(string src, int lead, int bin) => $"{src}|pop|{lead}|{bin}";

    private static JsonElement Model(object[] hourly, string source = Src) =>
        JsonSerializer.SerializeToElement(new
        {
            source,
            label = source,
            current = (object?)null,
            hourly,
            daily = Array.Empty<object>(),
        }, Web);

    private static object[] Hourly(long now, double pop, int hours = 6 * 24)
    {
        var hourly = new List<object>();
        for (var h = 0; h <= hours; h++) hourly.Add(new { t = now + h * H, pop });
        return hourly.ToArray();
    }

    // a station-position forecast series with the same pop at every hour
    private static JsonElement Series(long now, double pop, string source = Src, int hours = 6 * 24) =>
        Model(Hourly(now, pop, hours), source);

    // one learned cell: bias b = num/den from n samples at valid time `at`
    private static void Put(BiasState state, int lead, int bin, double b, double n, long at)
    {
        var den = n * Alpha;
        state.PopTable[Key(Src, lead, bin)] = new PopCell { Num = b * den, Den = den, T = at };
    }

    private static void OpenGate(BiasState state, int lead) => OpenGate(state, lead, C.GateMinSamples);

    private static void OpenGate(BiasState state, int lead, double n) =>
        state.PopGate[LeadKey(lead)] = new BiasGate { RawN = 1, BcN = 0, Den = 1, N = (int)n, Raw = 1, Bc = 0 };

    // 40 days hour by hour, like bias.test.js: one source with a constant pop, truth 1 hour in 4
    private static (BiasState State, long Now) Simulate(double pop, int days = 40, Func<int, bool>? wetAt = null)
    {
        var wet = wetAt ?? new Func<int, bool>(i => i % 4 == 0);
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1);
        var last = now;
        for (var i = 0; i < days * 24; i++, now += H)
        {
            var hourly = new List<object>();
            for (var h = 0; h <= MaxLead + 1; h++) hourly.Add(new { t = now + h * H, pop });
            Pop.Record(state, new[] { Model(hourly.ToArray()) }, now);
            Pop.AddReports(state, new[] { (T: now, Wet: wet(i)) });
            Pop.Update(state);
            Pop.Prune(state, now);
            last = now;
        }
        return (state, last);
    }

    // ------------------------------------------------------------------ 1
    [Fact]
    public void PopBinEdgesInclusiveOnTheUpperSideHundredIsTheLastBin()
    {
        Assert.Equal(0, Pop.PopBin(0));
        Assert.Equal(0, Pop.PopBin(0.3));          // not above the first edge
        Assert.Equal(1, Pop.PopBin(0.6));          // just above the first edge
        Assert.Equal(1, Pop.PopBin(10));           // exactly on an edge stays in the lower bin
        Assert.Equal(2, Pop.PopBin(10.01));
        Assert.Equal(5, Pop.PopBin(50));
        Assert.Equal(9, Pop.PopBin(90));
        Assert.Equal(10, Pop.PopBin(90.5));
        Assert.Equal(10, Pop.PopBin(100));
    }

    // ------------------------------------------------------------------ 2
    [Fact]
    public void ShrinkK0WithinMaxStationZeroBeyond()
    {
        // popcal.shrink.length === 1 and shrink(0, 500) have no C# equivalent (Shrink takes only a distance)
        Assert.Equal(C.K0, Pop.Shrink(0));
        Assert.Equal(C.K0, Pop.Shrink(C.MaxStationKm));                 // at the edge still k0
        Assert.Equal(0.0, Pop.Shrink(C.MaxStationKm + 0.001));          // just beyond the edge is 0
    }

    // ------------------------------------------------------------------ 3
    [Fact]
    public void AddReportsHourWindowsWetWinsInEitherOrderAndDryNeverClearsWet()
    {
        var hour = Utc(2026, 1, 1, 5);
        long At(int min, long ms = 0) => hour + min * 60_000L + ms;
        long ExpectedHour(int min, long ms = 0) =>
            (long)(Math.Ceiling((At(min, ms) - 5 * 60_000L) / (double)H) * H);
        BiasState Fresh() => BiasCorrection.CreateState(Station);

        var s = Fresh();
        Pop.AddReports(s, new[] { (T: At(-54), Wet: true) });
        Assert.Equal(hour, ExpectedHour(-54));
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // hour−54 min belongs to the hour
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(0), Wet: true) });
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // the hour itself
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(5), Wet: true) });
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // hour+5 min exactly is still this hour

        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(-55), Wet: true) });
        Assert.Equal(hour - H, ExpectedHour(-55));
        Assert.False(s.Obs.ContainsKey(HourKey(hour)));           // hour−55 min is not this hour
        Assert.Equal(1.0, s.Obs[HourKey(hour - H)]["wet"]);       // ... it belongs to the PREVIOUS hour

        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(6), Wet: true) });
        Assert.Equal(hour + H, ExpectedHour(6));
        Assert.Equal(1.0, s.Obs[HourKey(hour + H)]["wet"]);       // hour+6 min belongs to the next hour
        Assert.False(s.Obs.ContainsKey(HourKey(hour)));

        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(5, 1), Wet: true) });
        Assert.Equal(hour + H, ExpectedHour(5, 1));
        Assert.Equal(1.0, s.Obs[HourKey(hour + H)]["wet"]);       // hour+5 min + 1 ms belongs to the next hour

        // any wet report in the window makes the hour wet, in either order
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(1), Wet: false), (T: At(2), Wet: true) });
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // dry then wet
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(2), Wet: true), (T: At(1), Wet: false) });
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // wet then dry
        // only dry reports -> 0
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(1), Wet: false), (T: At(3), Wet: false) });
        Assert.Equal(0.0, s.Obs[HourKey(hour)]["wet"]);           // only dry reports
        // a later dry report never turns a wet hour dry
        s = Fresh();
        Pop.AddReports(s, new[] { (T: At(1), Wet: true) });
        Pop.AddReports(s, new[] { (T: At(4), Wet: false) });
        Assert.Equal(1.0, s.Obs[HourKey(hour)]["wet"]);           // later dry does not clear wet
    }

    // ------------------------------------------------------------------ 4
    [Fact]
    public void AddReportsKeepsTemperatureAndAddObsKeepsWetEitherOrder()
    {
        var hour = Utc(2026, 1, 1, 5);
        var a = BiasCorrection.CreateState(Station);
        Bias.AddObs(a, hour, 12);
        Pop.AddReports(a, new[] { (T: hour, Wet: true) });
        Assert.Equal(12.0, a.Obs[HourKey(hour)]["temp"]);         // temperature kept
        Assert.Equal(1.0, a.Obs[HourKey(hour)]["wet"]);           // wet added

        var b = BiasCorrection.CreateState(Station);
        Pop.AddReports(b, new[] { (T: hour, Wet: true) });
        Bias.AddObs(b, hour, 12);
        Assert.Equal(12.0, b.Obs[HourKey(hour)]["temp"]);         // temperature added after wet
        Assert.Equal(1.0, b.Obs[HourKey(hour)]["wet"]);           // wet kept by AddObs
    }

    // ------------------------------------------------------------------ 5
    [Fact]
    public void RecordEveryHourOfEveryLeadBinSkipsNoPopErrorNaDedupsAndClamps()
    {
        var now = Utc(2026, 1, 1, 5);
        var state = BiasCorrection.CreateState(Station);
        Pop.Record(state, new[] { Series(now, 42) }, now);
        const int Hours = 6 * 24;                                  // the series reaches 6 days ahead
        Assert.Equal(Hours, state.PopPending.Count);               // one entry per hour ahead
        Assert.Equal(B.LeadHours.OrderBy(x => x).ToArray(),
            state.PopPending.Select(q => q.Lead).Distinct().OrderBy(x => x).ToArray());
        Assert.True(state.PopPending.All(q => q.P == 42 && q.S == Src));

        // four refreshes inside the same hour add nothing new
        for (var i = 1; i < 4; i++) Pop.Record(state, new[] { Series(now, 42) }, now + i * 10 * 60_000L);
        Assert.Equal(Hours, state.PopPending.Count);               // dedup in the same hour
        // a later fetch inside the same bin replaces the value (28 h ahead → 25 h ahead, bin 24)
        var late = BiasCorrection.CreateState(Station);
        Pop.Record(late, [Model([new { t = now + 28 * H, pop = 20 }])], now);
        Pop.Record(late, [Model([new { t = now + 28 * H, pop = 60 }])], now + 3 * H);
        var entry = Assert.Single(late.PopPending);
        Assert.Equal((24, 60.0), (entry.Lead, entry.P));

        // a source without pop, a failed source and an `na` source add nothing
        var empty = BiasCorrection.CreateState(Station);
        var noPop = JsonSerializer.SerializeToElement(new
        {
            source = "nopop",
            hourly = Enumerable.Range(0, 6 * 24 + 1).Select(h => (object)new { t = now + h * H }).ToArray(),
        }, Web);
        var failed = JsonSerializer.SerializeToElement(new { source = "bad", error = "boom", hourly = Hourly(now, 1) }, Web);
        var na = JsonSerializer.SerializeToElement(new { source = "na", na = true, hourly = Hourly(now, 1) }, Web);
        Pop.Record(empty, new[] { noPop, failed, na }, now);
        Assert.Empty(empty.PopPending);                            // nothing learned from those

        // values outside 0–100 are clamped when stored
        var hi = BiasCorrection.CreateState(Station);
        Pop.Record(hi, new[] { Series(now, 150, "over") }, now);
        Assert.Equal(Hours, hi.PopPending.Count);
        Assert.True(hi.PopPending.All(q => q.P == 100));           // 150 -> 100
        var lo = BiasCorrection.CreateState(Station);
        Pop.Record(lo, new[] { Series(now, -20, "under") }, now);
        Assert.Equal(Hours, lo.PopPending.Count);
        Assert.True(lo.PopPending.All(q => q.P == 0));             // -20 -> 0
    }

    // ------------------------------------------------------------------ 6
    [Fact]
    public void LearningOneSampleN1ShiftAndUpdateIsIdempotent()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var lead = B.LeadHours[0];
        var valid = now + lead * H;
        Pop.Record(state, new[] { Model(new object[] { new { t = valid, pop = 80 } }) }, now);
        Pop.AddReports(state, new[] { (T: valid, Wet: false) });
        Pop.Update(state);
        var got = Pop.StateShift(state, Src, lead, Pop.PopBin(80), valid);
        Assert.True(Math.Abs(got.N - 1) < 1e-9, $"n {got.N}");
        var expected = 100 * 0.8 * 1 / (1 + C.N0);
        Assert.True(Math.Abs(got.Shift - expected) < 1e-9, $"{got.Shift} vs {expected}");
        var pending = Assert.Single(state.PopPending);
        Assert.True(pending.Done, "pending entry scored");

        var snap = JsonSerializer.Serialize(new
        {
            table = state.PopTable, gate = state.PopGate, pending = state.PopPending,
        }, Web);
        Pop.Update(state);
        Assert.Equal(snap, JsonSerializer.Serialize(new
        {
            table = state.PopTable, gate = state.PopGate, pending = state.PopPending,
        }, Web));
    }

    // ------------------------------------------------------------------ 7
    [Fact]
    public void TimeDecayNotSampleDecayAnOldCellHasETimesLessNAndOldSamplesDoNotMoveT()
    {
        var now = Utc(2026, 4, 1);
        const int bin = 8;
        var state = BiasCorrection.CreateState(Station);
        Put(state, B.LeadHours[0], bin, 0.3, 1, now);                             // n = 1 now
        Put(state, B.LeadHours[1], bin, 0.3, 1, now - (long)(24 * C.MemoryDays * H));   // memoryDays days older
        var freshN = Pop.StateShift(state, Src, B.LeadHours[0], bin, now).N;
        var oldN = Pop.StateShift(state, Src, B.LeadHours[1], bin, now).N;
        Assert.True(Math.Abs(oldN / freshN - Math.Exp(-1)) < 0.01, $"n ratio {oldN / freshN}");   // within 1 %
        Assert.Equal(0.3, state.PopTable[Key(Src, B.LeadHours[0], bin)].Num /
                          state.PopTable[Key(Src, B.LeadHours[0], bin)].Den);
        Assert.Equal(0.3, state.PopTable[Key(Src, B.LeadHours[1], bin)].Num /
                          state.PopTable[Key(Src, B.LeadHours[1], bin)].Den);    // bias unchanged

        // a sample older than the cell clock does not move t
        var s = BiasCorrection.CreateState(Station);
        var lead = B.LeadHours[0];
        var newer = Utc(2026, 1, 2, 5) + lead * H;
        var older = newer - 12 * H;
        Pop.Record(s, new[] { Model(new object[] { new { t = newer, pop = 80 } }) }, newer - lead * H);
        Pop.AddReports(s, new[] { (T: newer, Wet: false) });
        Pop.Update(s);
        var cell = s.PopTable[Key(Src, lead, Pop.PopBin(80))];
        Assert.Equal(newer, cell.T);                              // clock at the newest sample
        s.PopPending.Add(new PopPending { S = Src, Lead = lead, T = older, P = 80, C = 0 });
        Pop.AddReports(s, new[] { (T: older, Wet: true) });
        Pop.Update(s);
        Assert.Equal(newer, cell.T);                              // adding an older sample leaves t alone
    }

    // ------------------------------------------------------------------ 8
    [Fact]
    public void ConvergenceFortyDaysOfSixtyPercentRainOneHourInFour()
    {
        var conv = ConvRun.Value;
        var lead = B.LeadHours[0];
        var bin = Pop.PopBin(60);
        var got = Pop.StateShift(conv.State, Src, lead, bin, conv.Now);
        var expected = 100 * (0.6 - 0.25) * got.N / (got.N + C.N0);
        Assert.True(got.N > 100, $"n {got.N}");
        Assert.True(Math.Abs(got.Shift - expected) < 2, $"{got.Shift} vs {expected} (n {got.N})");
    }

    // ------------------------------------------------------------------ 9
    [Fact]
    public void GateOpensWhenCalibrationHelpsStaysClosedWhenItDoesNot()
    {
        var conv = ConvRun.Value;
        // (a) the 60 % run: the correction helped, so the gate is open for every lead with enough samples
        foreach (var lead in B.LeadHours)
        {
            Assert.True(conv.State.PopGate.TryGetValue(LeadKey(lead), out var g), $"no gate for lead {lead}");
            if (g!.N >= C.GateMinSamples)
                Assert.True(Pop.GateOpen(conv.State, lead), $"open, lead {lead} (n {g.N})");
        }
        Assert.True(B.LeadHours.All(L => conv.State.PopGate[LeadKey(L)].N >= C.GateMinSamples),
            "all leads have enough samples");

        // (b) a perfectly calibrated 25 % forecast: the documented gate rule holds and the shift stays small
        var cal = Simulate(25);
        foreach (var lead in B.LeadHours)
        {
            Assert.True(cal.State.PopGate.TryGetValue(LeadKey(lead), out var g), $"no gate for lead {lead}");
            var gate = g!;
            Assert.True((gate.N >= C.GateMinSamples && gate.Bc < gate.Raw) == Pop.GateOpen(cal.State, lead),
                $"rule, lead {lead}");
            var got = Pop.StateShift(cal.State, Src, lead, Pop.PopBin(25), cal.Now);
            Assert.True(Math.Abs(got.Shift) < 5, $"small shift, lead {lead}: {got.Shift}");
        }
    }

    // ------------------------------------------------------------------ 10
    [Fact]
    public void CorrectionForNoneOffLearningActiveKShiftAndNeverBelowZero()
    {
        var now = Utc(2026, 1, 10, 6);
        const int lead = 6;
        var bin = Pop.PopBin(80);
        Assert.Equal(new PopValue(0, 0, "none"), Pop.CorrectionFor(null, Src, 80, lead, now));
        Assert.Equal(new PopValue(0, 0, "none"),
            Pop.CorrectionFor(Array.Empty<BiasLearn>(), Src, 80, lead, now));

        var state = BiasCorrection.CreateState(Station);
        Put(state, lead, bin, 0.3, 1080, now);
        // gate closed -> learning, n > 0, no value
        state.PopGate = new Dictionary<string, BiasGate>
        {
            [LeadKey(lead)] = new() { RawN = 1, BcN = 1, Den = 1, N = 0, Raw = 1, Bc = 1 },
        };
        var closed = Pop.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, 80, lead, now);
        Assert.Equal("learning", closed.Status);
        Assert.True(closed.N > 0, $"n {closed.N}");
        Assert.Equal(0.0, closed.Value);

        // beyond maxLeadHours -> off
        Assert.Equal(new PopValue(0, 0, "off"),
            Pop.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, 80, C.MaxLeadHours + 1, now));

        // gate open -> active, value = k·shift (one station)
        OpenGate(state, lead);
        var full = Pop.StateShift(state, Src, lead, bin, now);
        var one = Pop.CorrectionFor(new[] { new BiasLearn(state, 1) }, Src, 80, lead, now);
        Assert.Equal("active", one.Status);
        Assert.True(Math.Abs(one.Value - full.Shift) < 1e-12, $"{one.Value} vs {full.Shift}");
        var shrunk = Pop.CorrectionFor(new[] { new BiasLearn(state, C.K0) }, Src, 80, lead, now);
        Assert.Equal("active", shrunk.Status);
        Assert.True(Math.Abs(shrunk.Value - C.K0 * full.Shift) < 1e-12, $"{shrunk.Value} vs {C.K0 * full.Shift}");

        // a learned 20-point shift on p = 5 lowers it only to 0
        var lowState = BiasCorrection.CreateState(Station);
        Put(lowState, lead, Pop.PopBin(5), 0.8, 1, now);          // n = 1 -> 100·0.8·1/(1+3) = 20
        OpenGate(lowState, lead);
        var low = Pop.CorrectionFor(new[] { new BiasLearn(lowState, 1) }, Src, 5, lead, now);
        Assert.Equal("active", low.Status);
        Assert.True(Math.Abs(low.Value - 5) < 1e-9, $"value {low.Value}");
        Assert.True(Math.Abs(5 - low.Value) < 1e-9, "calibrated to 0, never below");
    }

    // ------------------------------------------------------------------ 11
    [Fact]
    public void TwoStationsCombineWeighted()
    {
        var now = Utc(2026, 1, 10, 6);
        const int lead = 6;
        var bin = Pop.PopBin(80);
        var s1 = BiasCorrection.CreateState(Station);
        var s2 = BiasCorrection.CreateState(Station);
        Put(s1, lead, bin, 0.4, 500, now);
        Put(s2, lead, bin, -0.2, 500, now);
        OpenGate(s1, lead);
        OpenGate(s2, lead);
        const double k1 = 0.8, k2 = 0.3;
        var b1 = Pop.StateShift(s1, Src, lead, bin, now).Shift;
        var b2 = Pop.StateShift(s2, Src, lead, bin, now).Shift;
        var expected = ((k1 * b1 + k2 * b2) / (k1 + k2)) * ((k1 * k1 + k2 * k2) / (k1 + k2));
        var got = Pop.CorrectionFor(new[] { new BiasLearn(s1, k1), new BiasLearn(s2, k2) }, Src, 80, lead, now);
        Assert.Equal("active", got.Status);
        Assert.True(Math.Abs(got.Value - expected) < 1e-12, $"{got.Value} vs {expected}");
    }

    // ------------------------------------------------------------------ 12
    [Fact]
    public void FreshnessFullAtStaleDaysThenEFoldingAndNDecaysWithTime()
    {
        var now = Utc(2026, 4, 1, 6);
        const int lead = 6;
        var bin = Pop.PopBin(80);
        const double b = 0.4;
        (BiasState State, PopCell Cell) AtAge(double ageDays)
        {
            var state = BiasCorrection.CreateState(Station);
            Put(state, lead, bin, b, 1, now - (long)(ageDays * Day));
            OpenGate(state, lead);
            return (state, state.PopTable[Key(Src, lead, bin)]);
        }
        double NOf(double ageDays) => Math.Pow(1 - Alpha, ageDays * 24);

        var stale = B.StaleDays!.Value;
        var freshAge = AtAge(stale);
        var n1 = NOf(stale);
        var expected1 = 100 * b * (n1 / (n1 + C.N0));
        var got1 = Pop.StateShift(freshAge.State, Src, lead, bin, now);
        Assert.True(Math.Abs(got1.Shift - expected1) < 1e-9, $"staleDays: {got1.Shift} vs {expected1}");
        Assert.Equal(1.0, Bias.Freshness(freshAge.Cell.T, now, C.MemoryDays));   // fresh at exactly staleDays

        var oldAge = stale + C.MemoryDays;
        var old = AtAge(oldAge);
        var n2 = NOf(oldAge);
        var expected2 = 100 * b * (n2 / (n2 + C.N0)) * Math.Exp(-1);
        var got2 = Pop.StateShift(old.State, Src, lead, bin, now);
        Assert.True(Math.Abs(got2.Shift - expected2) < 1e-9, $"stale+memory: {got2.Shift} vs {expected2}");
        Assert.True(Math.Abs(Bias.Freshness(old.Cell.T, now, C.MemoryDays) - Math.Exp(-1)) < 1e-12, "freshness = e^-1");
    }

    [Fact]
    public void ApplyToSourcesNeverAddsPrecipitationThatNoSourceMentions()
    {
        var now = Utc(2026, 12, 23, 5);
        var state = BiasCorrection.CreateState(Station);
        state.PopTable = [];
        foreach (var src in new[] { "om_gfs", "om_icon" })
            state.PopTable[Key(src, 3, 0)] = new() { Num = -0.4 * 0.26, Den = 0.26, T = now };
        OpenGate(state, 3);
        JsonElement At(string cat, double pop, string source) => Model([new { t = now + 3 * H, cat, pop }], source);
        double[] Pops(params JsonElement[] s) => Pop.ApplyToSources(s, [new BiasLearn(state, C.K0)], now)
            .Select(x => Math.Round(x.GetProperty("hourly")[0].GetProperty("pop").GetDouble())).ToArray();
        foreach (var (cat, info) in WeatherCodes.Categories)
        {
            var got = Pops(At(cat, 0, "om_gfs"), At("clear", 0, "om_icon"));
            if (info.Precipitation) Assert.All(got, p => Assert.True(p > 20, cat));
            else Assert.Equal([0d, 0d], got);
        }
        Assert.True(Pops(At("clear", 0, "om_gfs"), At("clear", 30, "om_icon"))[0] > 20);
        Assert.Equal(0, Pops(At("clear", 0, "om_gfs"), At("rain", 90, "om_cma"))[0]);   // a source without weight
    }

    // ------------------------------------------------------------------ 13
    [Fact]
    public void ApplyToSourcesCalibratedFutureAndPastPopsBiasPopAndUntouchedSources()
    {
        var now = Utc(2026, 1, 10, 6);
        var learnState = BiasCorrection.CreateState(Station);
        var bin80 = Pop.PopBin(80);
        var bin5 = Pop.PopBin(5);
        Put(learnState, 1, bin80, 0.25, 800, now);
        Put(learnState, 1, bin5, 0.8, 1, now);        // 20-point shift, clamps p = 5 to 0
        Put(learnState, 3, bin80, 0.15, 800, now);
        Put(learnState, 6, bin80, 0.35, 800, now);
        Put(learnState, 12, bin80, 0.45, 800, now);
        Put(learnState, 24, bin80, 0.05, 800, now);
        foreach (var L in new[] { 1, 3, 6, 12, 24 }) OpenGate(learnState, L);
        var learn = new[] { new BiasLearn(learnState, 1) };

        var hourlyRaw = new (long T, double Pop)[]
        {
            (now - 2 * H, 80),              // past: calibrated with lead 1
            (now - H, 80),
            (now, 80),                      // t <= now is calibrated too
            ((long)(now + 0.5 * H), 80),    // first future hour
            (now + H, 5),                   // clamped to 0
            (now + 3 * H, 80),
            (now + 6 * H, 80),
            ((long)(now + 23.5 * H), 80),   // inside the 24 h mean window
            (now + 25 * H, 80),             // outside it
        };
        var source = JsonSerializer.SerializeToElement(new
        {
            source = Src,
            label = Src,
            current = new { time = now, temp = 10 },
            hourly = hourlyRaw.Select(h => (object)new { t = h.T, pop = h.Pop }).ToArray(),
            daily = Array.Empty<object>(),
            bias = new { status = "active", value = 0.42, n = 7 },
        }, Web);
        PopValue Corr(long t, double pop) =>
            Pop.CorrectionFor(learn, Src, pop, Math.Max(0, (t - now) / (double)H), now);
        var output = Pop.ApplyToSources(new[] { source }, learn, now)[0];

        // (a) every value is lowered by the expected amount, never below 0; the past hours too
        var outputHourly = output.GetProperty("hourly");
        for (var i = 0; i < hourlyRaw.Length; i++)
        {
            var expected = hourlyRaw[i].Pop - Corr(hourlyRaw[i].T, hourlyRaw[i].Pop).Value;
            var got = outputHourly[i].GetProperty("pop").GetDouble();
            Assert.True(Math.Abs(got - expected) < 1e-9, $"hourly {i} ({hourlyRaw[i].T})");
            Assert.True(got >= 0, $"hourly {i} never below 0");
            Assert.True(got <= 100, $"hourly {i} never above 100");
        }
        for (var i = 0; i < 3; i++)
            Assert.True(outputHourly[i].GetProperty("pop").GetDouble() < hourlyRaw[i].Pop, $"past hour {i} calibrated");
        Assert.True(Math.Abs(outputHourly[4].GetProperty("pop").GetDouble()) < 1e-9,
            "p = 5 with a 20-point shift becomes 0");

        // (b) bias.pop = {status, value, n}: mean shift over (now, now+24 h], status of the first future hour
        var win = hourlyRaw.Where(h => h.T > now && h.T <= now + 24 * H).ToArray();
        var expMean = win.Average(h => Corr(h.T, h.Pop).Value);
        var firstFuture = win[0];
        var popSummary = output.GetProperty("bias").GetProperty("pop");
        Assert.Equal(Corr(firstFuture.T, firstFuture.Pop).Status, popSummary.GetProperty("status").GetString());
        Assert.Equal("active", popSummary.GetProperty("status").GetString());
        Assert.Equal(Math.Floor(expMean * 10 + 0.5) / 10, popSummary.GetProperty("value").GetDouble());
        Assert.Equal(Math.Floor(Corr(firstFuture.T, firstFuture.Pop).N + 0.5),
            popSummary.GetProperty("n").GetDouble());
        // the existing temperature bias is kept, pop is added next to it
        Assert.Equal("active", output.GetProperty("bias").GetProperty("status").GetString());
        Assert.Equal(0.42, output.GetProperty("bias").GetProperty("value").GetDouble());
        Assert.Equal(7, output.GetProperty("bias").GetProperty("n").GetInt32());

        // (c) observed, failed, na and no-pop sources are the same object
        var observed = JsonSerializer.SerializeToElement(new
        {
            source = "metar", observed = true, obs = new { station = "X" }, hourly = new object[] { new { t = now + H, pop = 80 } },
        }, Web);
        var failed = JsonSerializer.SerializeToElement(new { source = "x", error = "boom" }, Web);
        var na = JsonSerializer.SerializeToElement(new { source = "y", na = true }, Web);
        var noPop = JsonSerializer.SerializeToElement(new { source = "z", hourly = new object[] { new { t = now + H, temp = 10 } } }, Web);
        var same = Pop.ApplyToSources(new[] { observed, failed, na, noPop }, learn, now);
        Assert.Equal(observed.GetRawText(), same[0].GetRawText());   // observed source untouched
        Assert.Equal(failed.GetRawText(), same[1].GetRawText());     // failed source untouched
        Assert.Equal(na.GetRawText(), same[2].GetRawText());         // na source untouched
        Assert.Equal(noPop.GetRawText(), same[3].GetRawText());      // no-pop source untouched

        // (d) no learn: hourly values unchanged, bias.pop.status = none
        var plain = JsonSerializer.SerializeToElement(new
        {
            source = "plain",
            hourly = new object[] { new { t = now + H, pop = 80 }, new { t = now + 3 * H, pop = 42 } },
        }, Web);
        var flat = Pop.ApplyToSources(new[] { plain }, Array.Empty<BiasLearn>(), now)[0];
        var plainHourly = plain.GetProperty("hourly");
        var flatHourly = flat.GetProperty("hourly");
        Assert.Equal(plainHourly.GetArrayLength(), flatHourly.GetArrayLength());
        for (var i = 0; i < plainHourly.GetArrayLength(); i++)
        {
            Assert.Equal(plainHourly[i].GetProperty("t").GetInt64(), flatHourly[i].GetProperty("t").GetInt64());
            Assert.Equal(plainHourly[i].GetProperty("pop").GetDouble(), flatHourly[i].GetProperty("pop").GetDouble());
        }
        Assert.Equal("none", flat.GetProperty("bias").GetProperty("pop").GetProperty("status").GetString());
    }

    // ------------------------------------------------------------------ 14
    [Fact]
    public void PrunePendingOlderThanTwoDaysGoesTheTableAndGateStay()
    {
        var now = Utc(2026, 3, 1);
        var state = BiasCorrection.CreateState(Station);
        state.PopPending = new List<PopPending>
        {
            new() { T = now - 2 * Day - 1 },
            new() { T = now - 2 * Day },
            new() { T = now - Day },
            new() { T = now - H, Done = true },
            new() { T = now + H },
        };
        state.PopTable = new Dictionary<string, PopCell> { [Key(Src, 1, 8)] = new() { Num = 1, Den = 1, T = now } };
        state.PopGate = new Dictionary<string, BiasGate>
        {
            [LeadKey(1)] = new() { RawN = 1, BcN = 0, Den = 1, N = 60, Raw = 1, Bc = 0 },
        };
        var output = Pop.Prune(state, now);
        Assert.Same(state, output);
        Assert.Equal(new[] { now - 2 * Day, now - Day, now + H }, state.PopPending.Select(q => q.T).ToArray());
        var cell = state.PopTable[Key(Src, 1, 8)];
        Assert.Equal(1.0, cell.Num);
        Assert.Equal(1.0, cell.Den);
        Assert.Equal(now, cell.T);
        var gate = state.PopGate[LeadKey(1)];
        Assert.Equal(1.0, gate.RawN);
        Assert.Equal(0.0, gate.BcN);
        Assert.Equal(1.0, gate.Den);
        Assert.Equal(60, gate.N);
        Assert.Equal(1.0, gate.Raw);
        Assert.Equal(0.0, gate.Bc);
    }

    // ------------------------------------------------------------------ 16 (popcal.test.js numbering)
    [Fact]
    public void GateOnlyCountsSourcesWithAWeight()
    {
        var state = BiasCorrection.CreateState(Station);
        var now = Utc(2026, 1, 1, 5);
        var lead = B.LeadHours[0];
        var valid = now + lead * H;
        Pop.Record(state, [Model([new { t = valid, pop = 50 }]), Model([new { t = valid, pop = 100 }], "om_best")], now);
        Pop.AddReports(state, [(valid, false)]);
        Assert.True(Pop.Update(state));
        Assert.Equal(0.25, state.PopGate[LeadKey(lead)].Raw, 12);
        Assert.True(state.PopTable.ContainsKey(Key("om_best", lead, 10)));   // still learned
    }

    // ------------------------------------------------------------------ 15
    [Fact]
    public void JsonRoundTripParsedStoreGivesTheSameCorrectionForEveryLeadAndProbability()
    {
        var conv = ConvRun.Value;
        var copy = BiasState.FromJson(conv.State.ToJson());
        Assert.NotNull(copy);
        foreach (var lead in B.LeadHours)
        {
            foreach (var p in new[] { 0, 25, 60, 80, 95 })
            {
                var a = Pop.CorrectionFor(new[] { new BiasLearn(conv.State, 1) }, Src, p, lead, conv.Now);
                var b = Pop.CorrectionFor(new[] { new BiasLearn(copy!, 1) }, Src, p, lead, conv.Now);
                Assert.Equal(b, a);
            }
        }
    }
}
