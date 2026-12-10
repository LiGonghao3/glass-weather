using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ApiPlatform;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

// Tomorrow.io (free plan): one forecast request gives hourly and daily steps; "now" is read from the hours, so a refresh
// costs one call (free plan: 500 a day, 25 an hour). Port of src/core/providers/tomorrow.js.
public sealed class Tomorrow(IWeatherHttp http)
{
    public const string Label = "Tomorrow.io";
    public const int MinIntervalMinutes = 30;   // at most one request per location every 30 minutes (quota)
    private static readonly string[] Intensities = ["rainIntensity", "snowIntensity", "sleetIntensity", "freezingRainIntensity"];

    public static string?[] ToCategory(double? code) => code switch
    {
        1000 => Pair("clear"),
        1100 => Pair("few"),
        1101 or 1102 => Pair("partly"),
        1001 => Pair("overcast"),
        2000 => Pair("fog"),
        2100 => Pair("fog", "mist"),
        4000 or 4200 => Pair("lightRain"),
        4001 => Pair("rain"),
        4201 => Pair("heavyRain"),
        5001 or 5100 => Pair("lightSnow"),
        5000 => Pair("snow"),
        5101 => Pair("heavySnow"),
        6000 => Pair("freezing", "freezingDrizzle"),
        6001 or 6200 or 6201 => Pair("freezing"),
        7000 or 7101 or 7102 => Pair("sleet"),
        8000 => Pair("thunder"),
        _ => Pair(null)
    };

    public static JsonElement ParseForecast(JsonElement j, int tzOffset, long now)
    {
        var tl = j.Get("timelines");
        var rows = tl.Get("hourly").Rows().Select(x =>
        {
            var v = x.Get("values");
            var pair = ToCategory(v.Num("weatherCode"));
            var precip = 0.0;
            foreach (var k in Intensities) precip += v.Num(k) ?? 0;
            return new Dictionary<string, object?>
            {
                ["t"] = ParseTime(x.Text("time")), ["temp"] = v.Num("temperature"), ["humidity"] = v.Num("humidity"),
                ["feels"] = v.Num("temperatureApparent"), ["cat"] = pair[0], ["detail"] = pair[1],
                ["pop"] = v.Num("precipitationProbability"), ["precip"] = precip, ["pressure"] = v.Num("pressureSeaLevel"),
                ["wind"] = Kmh(v.Num("windSpeed")), ["windDeg"] = v.Num("windDirection"), ["gust"] = Kmh(v.Num("windGust")),
                ["isDay"] = null
            };
        }).Where(h => h["temp"] != null && h["t"] != null).ToList();
        var forDays = rows.Select(h => ToJson(h)).ToArray();
        var daily = tl.Get("daily").Rows().Select(x =>
        {
            var v = x.Get("values");
            var date = ParseTime(x.Text("time")) is { } t ? LocalDate(t, tzOffset) : null;
            return new
            {
                date, max = v.Num("temperatureMax"), min = v.Num("temperatureMin"),
                cat = DailyCategory(forDays, date, tzOffset) ?? ToCategory(v.Num("weatherCodeMax"))[0],
                pop = v.Num("precipitationProbabilityMax"), sunrise = ParseTime(v.NonEmpty("sunriseTime")),
                sunset = ParseTime(v.NonEmpty("sunsetTime")), uv = v.Num("uvIndexMax")
            };
        }).Where(d => d.max != null).ToArray();
        // day or night from the daily sunrise/sunset
        foreach (var h in rows)
        {
            var t = (long)h["t"]!;
            var d = daily.FirstOrDefault(x => x.date == LocalDate(t, tzOffset));
            if (d?.sunrise is { } rise && rise != 0 && d.sunset is { } set && set != 0) h["isDay"] = t >= rise && t < set;
        }
        var hourly = rows.Select(h => ToJson(h)).ToArray();
        return ToJson(new { current = OpenMeteo.CurrentFromHourly(hourly, now), hourly, daily });
    }

    private Task<JsonElement> CallAsync(string key, Coordinates loc, CancellationToken token) =>
        ApiPlatform.GetAsync(http, Label, key, "https://api.tomorrow.io/v4/weather/forecast?location=" +
            $"{Fixed(loc.Lat, 4)},{Fixed(loc.Lon, 4)}&timesteps=1h,1d&units=metric&apikey={Uri.EscapeDataString(key ?? "")}", token);

    public async Task<JsonElement> FetchForecastAsync(string key, Coordinates loc, int tzOffset, long now, CancellationToken token)
    {
        var p = ParseForecast(await CallAsync(key, loc, token).ConfigureAwait(false), tzOffset, now);
        return ToJson(new
        {
            source = "tio", label = Label, upstream = "tio", current = p.Get("current"), hourly = p.Get("hourly"), daily = p.Get("daily")
        });
    }

    public async Task<string> TestAsync(string key, long now, CancellationToken token)
    {
        var p = ParseForecast(await CallAsync(key, new(51.51, -0.13), token).ConfigureAwait(false), 0, now);
        return $"51.51, -0.13 · {OpenWeatherMap.Fmt(p.Get("current").Num("temp"))}°";
    }
}
