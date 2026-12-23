using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;

namespace GlassWeather.Core.Fusion;

public static class Nowcast
{
    // Moderate and heavy, in mm per hour: the bounds behind the hourly codes 63 / 65 and 73 / 75 of the Open-Meteo models
    // (snow: 0.2 and 0.8 cm of snowfall at 0.7 cm per mm). The minutes and the hours of the card must call the same fall
    // the same.
    private static readonly double[] RainMmPerHour = [2.5, 7.6], SnowMmPerHour = [0.2 / 0.7, 0.8 / 0.7];
    private static readonly string[] RainLevels = ["lightRain", "rain", "heavyRain"], SnowLevels = ["lightSnow", "snow", "heavySnow"];

    public static JsonElement Apply(JsonElement current, JsonElement minutely, long now)
    {
        if (!current.HasValue()) return current.ValueKind == JsonValueKind.Undefined ? WeatherJson.ToJson<object?>(null) : current;
        var wet = minutely.Get("items").Rows().Where(m => m.Epoch("t") is { } t && t - now <= 600_000 &&
            t - now > -300_000 && m.Num("precip") > 0).ToArray();
        if (wet.Length == 0 || (current.Text("cat") is { } existing &&
            Categories.GetValueOrDefault(existing)?.Precipitation == true)) return current;

        var rate = wet.Average(m => m.Num("precip")!.Value) * 12;   // mean of the wet 5-minute steps, per hour
        var snowy = wet.Any(m => m.Text("type") == "snow") ||
            (current.Num("temp") <= 0.5 && !wet.Any(m => m.Text("type") == "rain"));
        var level = (snowy ? SnowMmPerHour : RainMmPerHour).Count(bound => rate >= bound - 1e-9);
        var cat = (snowy ? SnowLevels : RainLevels)[level];
        return current.With(("cat", cat), ("detail", null), ("catZh", Categories[cat].Zh), ("catFrom", "nowcast"));
    }
}
