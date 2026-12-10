using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;

namespace GlassWeather.Core.Fusion;

public static class Nowcast
{
    public static JsonElement Apply(JsonElement current, JsonElement minutely, long now)
    {
        if (!current.HasValue()) return current.ValueKind == JsonValueKind.Undefined ? WeatherJson.ToJson<object?>(null) : current;
        var wet = minutely.Get("items").Rows().Where(m => m.Epoch("t") is { } t && t - now <= 600_000 &&
            t - now > -300_000 && m.Num("precip") > 0).ToArray();
        if (wet.Length == 0 || (current.Text("cat") is { } existing &&
            Categories.GetValueOrDefault(existing)?.Precipitation == true)) return current;

        var mm = wet.Max(m => m.Num("precip")!.Value);
        var snowy = wet.Any(m => m.Text("type") == "snow") ||
            (current.Num("temp") <= 0.5 && !wet.Any(m => m.Text("type") == "rain"));
        var cat = snowy ? mm >= 0.5 ? "heavySnow" : mm >= 0.15 ? "snow" : "lightSnow"
            : mm >= 1 ? "heavyRain" : mm >= 0.25 ? "rain" : "lightRain";
        return current.With(("cat", cat), ("detail", null), ("catZh", Categories[cat].Zh), ("catFrom", "nowcast"));
    }
}
