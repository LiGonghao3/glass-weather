using System.Text.Json;

namespace GlassWeather.Core.Fusion;

/// <summary>priors.json `bias` section (src/core/fusion/priors.json, schema 2; docs/backtest-2.md).</summary>
public sealed record BiasParameters(IReadOnlyList<string> Fields, IReadOnlyList<int> LeadHours, double MaxLeadHours,
    double SegmentHours, double MemoryDays, double N0, double K0, double? DistanceKm, double? HeightM, double MaxStationKm,
    int MaxStations, double GateMemoryDays, double GateMinSamples, double KeepDays, double? StaleDays = null,
    double? MaxErrorC = null);

/// <summary>priors.json `popCal` section: hourly precipitation-probability calibration (docs/backtest-3.md section 9).</summary>
public sealed record PopCalParameters(IReadOnlyList<double> BinEdges, double MemoryDays, double N0, double MaxLeadHours,
    double K0, double MaxStationKm, double GateMemoryDays, double GateMinSamples);

/// <summary>priors.json `precipCall`: rain/no-rain on the card (docs/backtest-5.md section 7) and the 24-hour amounts (mm)
/// where a snow day becomes moderate, heavy and very heavy (docs/backtest-8.md); null = the most severe hour names it.</summary>
public sealed record PrecipCallParameters(double HourlyWetShare, double DailyWetShare, double? DailyWetMm, int DailyMinHours,
    IReadOnlyList<double>? SnowDayMm = null)
{
    // without the section: the rule before backtest #5 (40 % for hours and days, any precipitation hour makes a day wet)
    public static PrecipCallParameters Old { get; } = new(0.4, 0.4, null, 20);
}

public sealed class FusionPriors
{
    // an observation may outweigh the models at most 20:1 (share ≤ 95 %), priors.js MAX_OBS_RATIO
    private const double MaxObservationRatio = 20;
    private readonly JsonElement forecast;
    private readonly JsonElement current;
    private readonly JsonElement observationCorrelation;

    public FusionPriors(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        IsTest = root.Flag("isTest");
        forecast = root.GetProperty("forecast").Clone();
        current = root.GetProperty("current").Clone();
        observationCorrelation = current.Get("obsModelCorr");
        Lapse = current.GetProperty("lapseCPerM").GetDouble();
        MaxObservationAge = current.GetProperty("maxObsAgeMin").GetDouble();
        // priors.js OBS_WEIGHTING: 'vote' or 'variance' (the default when the file does not say)
        ObservationWeighting = current.NonEmpty("obsWeighting") ?? "variance";
        DefaultForecastWeight = forecast.GetProperty("default").GetDouble();
        var b = root.Get("bias");
        if (b.HasValue())
        {
            var gate = b.Get("gate");
            Bias = new(b.Get("fields").Rows().Select(f => f.GetString()!).ToArray(),
                b.Get("leadHours").Rows().Select(l => l.GetInt32()).ToArray(), b.GetProperty("maxLeadHours").GetDouble(),
                b.GetProperty("segmentHours").GetDouble(), b.GetProperty("memoryDays").GetDouble(), b.GetProperty("n0").GetDouble(),
                b.GetProperty("k0").GetDouble(), b.Num("distanceKm"), b.Num("heightM"), b.GetProperty("maxStationKm").GetDouble(),
                b.GetProperty("maxStations").GetInt32(), gate.GetProperty("memoryDays").GetDouble(),
                gate.GetProperty("minSamples").GetDouble(), b.GetProperty("keepDays").GetDouble(), b.Num("staleDays"),
                b.Num("maxErrorC"));
        }
        var rain = root.Get("precipCall");
        if (rain.HasValue())
            PrecipCall = new(rain.Num("hourlyWetShare") ?? 0.4, rain.Num("dailyWetShare") ?? 0.4, rain.Num("dailyWetMm"),
                (int)(rain.Num("dailyMinHours") ?? 20),
                rain.Get("snowDayMm").HasValue() ? rain.Get("snowDayMm").Rows().Select(e => e.GetDouble()).ToArray() : null);
        var pc = root.Get("popCal");
        if (pc.HasValue())
        {
            var gate = pc.Get("gate");
            PopCal = new(pc.Get("binEdges").Rows().Select(e => e.GetDouble()).ToArray(), pc.GetProperty("memoryDays").GetDouble(),
                pc.GetProperty("n0").GetDouble(), pc.GetProperty("maxLeadHours").GetDouble(), pc.GetProperty("k0").GetDouble(),
                pc.GetProperty("maxStationKm").GetDouble(), gate.GetProperty("memoryDays").GetDouble(),
                gate.GetProperty("minSamples").GetDouble());
        }
    }

    public bool IsTest { get; }
    public double Lapse { get; }
    public double MaxObservationAge { get; }
    public string ObservationWeighting { get; }
    public double DefaultForecastWeight { get; }
    public BiasParameters? Bias { get; }
    public PopCalParameters? PopCal { get; }
    public PrecipCallParameters PrecipCall { get; } = PrecipCallParameters.Old;

    public static FusionPriors LoadDefault() => new(Path.Combine(AppContext.BaseDirectory, "priors.json"));

    internal double ForecastWeight(string source) =>
        forecast.Get("perSource").Num(source) ?? DefaultForecastWeight;

    internal double ModelMeanVariance(string field, int families)
    {
        var models = current.GetProperty("modelError");
        var model = models.TryGetProperty(field, out var specific) ? specific : models.GetProperty("temp");
        var rho = model.GetProperty("rho").GetDouble();
        return model.GetProperty("var").GetDouble() * (rho + (1 - rho) / Math.Max(1, families));
    }

    internal double ObservationVariance(string field, double distance, double dz, double age)
    {
        var observations = current.GetProperty("obsError");
        var model = observations.TryGetProperty(field, out var specific) ? specific : observations.GetProperty("temp");
        var heightError = field == "temp" ? 0.5 * Lapse * dz : 0;
        return model.GetProperty("s0").GetDouble() + model.GetProperty("c").GetDouble() * Math.Sqrt(Math.Max(0, distance))
            + heightError * heightError + model.GetProperty("k").GetDouble() * Math.Max(0, age);
    }

    // priors.js obsToModelRatio: weight of one observation relative to the total model weight,
    // (σm² − c) / (σo² − c) with c = ρ·σm·σo; 0 when the observation adds nothing
    internal double ObservationToModelRatio(string field, double modelVariance, double observationVariance)
    {
        var rho = observationCorrelation.Num(field) ?? observationCorrelation.Num("temp") ?? 0;
        var c = rho * Math.Sqrt(modelVariance * observationVariance);
        var num = modelVariance - c;
        var den = observationVariance - c;
        if (!(num > 0)) return 0;
        if (!(den > 0)) return MaxObservationRatio;
        return Math.Min(MaxObservationRatio, num / den);
    }
}
