using System.Text.Json;

namespace GlassWeather.Core.Fusion;

public sealed class FusionPriors
{
    private readonly JsonElement forecast;
    private readonly JsonElement current;

    public FusionPriors(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        IsTest = root.Flag("isTest");
        forecast = root.GetProperty("forecast").Clone();
        current = root.GetProperty("current").Clone();
        Lapse = current.GetProperty("lapseCPerM").GetDouble();
        MaxObservationAge = current.GetProperty("maxObsAgeMin").GetDouble();
        DefaultObservationDistance = current.GetProperty("defaultObsDistKm").GetDouble();
    }

    public bool IsTest { get; }
    public double Lapse { get; }
    public double MaxObservationAge { get; }
    public double DefaultObservationDistance { get; }

    public static FusionPriors LoadDefault() => new(Path.Combine(AppContext.BaseDirectory, "priors.json"));

    internal JsonElement AssumedObservation(string source) => current.Get("assumedObs").Get(source);

    internal double ForecastWeight(string source) =>
        forecast.Get("perSource").Num(source) ?? forecast.GetProperty("default").GetDouble();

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
}
