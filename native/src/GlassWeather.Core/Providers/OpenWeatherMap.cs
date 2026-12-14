using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ApiPlatform;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

// OpenWeatherMap (free plan): current weather + 5-day / 3-hour forecast. Port of src/core/providers/owm.js.
public sealed class OpenWeatherMap(IWeatherHttp http)
{
    public const string Label = "OpenWeatherMap";

    public static string?[] ToCategory(double? code)
    {
        if (code is not { } n || double.IsNaN(n)) return Pair(null);
        var c = (int)n;
        if (c != n) return Pair(null);
        return c switch
        {
            202 or 212 => Pair("thunder", "heavyThunder"),
            781 => Pair("thunder", "tornado"),
            >= 200 and < 300 => Pair("thunder"),
            >= 300 and < 400 => Pair("lightRain"),
            500 => Pair("lightRain"),
            501 => Pair("rain"),
            502 => Pair("heavyRain"),
            503 => Pair("storm"),
            504 => Pair("storm", "extremeRain"),
            511 => Pair("freezing"),
            520 => Pair("shower", "lightShower"),
            522 => Pair("shower", "heavyShower"),
            >= 520 and < 600 => Pair("shower"),
            600 => Pair("lightSnow"),
            601 => Pair("snow"),
            602 => Pair("heavySnow"),
            613 => Pair("sleet", "sleetShower"),
            >= 611 and <= 616 => Pair("sleet"),
            620 => Pair("lightSnow", "snowShower"),
            621 => Pair("snow", "snowShower"),
            622 => Pair("heavySnow", "snowShower"),
            701 => Pair("fog", "mist"),
            741 => Pair("fog"),
            711 => Pair("haze", "smoke"),
            721 => Pair("haze"),
            731 or 751 => Pair("dust", "blowingSand"),
            761 => Pair("dust", "floatingDust"),
            762 => Pair("dust", "volcanicAsh"),
            771 => Pair("overcast", "squall"),
            800 => Pair("clear"),
            801 => Pair("few"),
            802 or 803 => Pair("partly"),
            804 => Pair("overcast"),
            _ => Pair(null)
        };
    }

    private static double Amount(JsonElement x, string span) =>
        (x.Get("rain").Num(span) ?? 0) + (x.Get("snow").Num(span) ?? 0);

    public static JsonElement ParseCurrent(JsonElement j)
    {
        var main = j.Get("main");
        if (main.ValueKind != JsonValueKind.Object || main.Num("temp") == null) return Null;
        var pair = ToCategory(j.Get("weather").Rows().FirstOrDefault().Num("id"));
        var t = (j.Num("dt") ?? 0) * 1000;
        var sys = j.Get("sys");
        var rise = sys.Num("sunrise");
        var set = sys.Num("sunset");
        var wind = j.Get("wind");
        return ToJson(new
        {
            time = t, temp = main.Num("temp"), feels = main.Num("feels_like"), humidity = main.Num("humidity"),
            wind = Kmh(wind.Num("speed")), windDeg = wind.Num("deg"), gust = Kmh(wind.Num("gust")), pressure = main.Num("pressure"),
            precip = Amount(j, "1h"), visibility = j.Num("visibility") / 1000,
            cat = pair[0], detail = pair[1],
            isDay = rise is { } r && r != 0 && set is { } s && s != 0 ? t >= r * 1000 && t < s * 1000 : (bool?)null
        });
    }

    // 3-hourly steps; each stands for the 3 hours around it when the day's category is worked out, and a day is kept only
    // when all 8 steps are there (today is partial and left to the other sources)
    public static JsonElement ParseForecast(JsonElement j, double? tzOffset = null)
    {
        var off = (int)(tzOffset ?? j.Get("city").Num("timezone") ?? 0);
        var hourly = j.Get("list").Rows().Select(x =>
        {
            var main = x.Get("main");
            var wind = x.Get("wind");
            var pair = ToCategory(x.Get("weather").Rows().FirstOrDefault().Num("id"));
            var pod = x.Get("sys").NonEmpty("pod");
            return ToJson(new
            {
                t = (x.Num("dt") ?? 0) * 1000, temp = main.Num("temp"), humidity = main.Num("humidity"), feels = main.Num("feels_like"),
                cat = pair[0], detail = pair[1], pop = x.Num("pop") * 100, precip = Amount(x, "3h") / 3, pressure = main.Num("pressure"),
                wind = Kmh(wind.Num("speed")), windDeg = wind.Num("deg"), gust = Kmh(wind.Num("gust")),
                isDay = pod == null ? (bool?)null : pod == "d"
            });
        }).Where(h => h.Num("temp") != null).ToArray();
        var hours = hourly.SelectMany(h => new[] { -1, 0, 1 }.Select(k => ToJson(new
        {
            t = h.Num("t")!.Value + k * Hour, cat = h.Text("cat"), precip = h.Num("precip")
        }))).ToArray();
        var daily = hourly.GroupBy(h => LocalDate(h.Epoch("t")!.Value, off)).Where(g => g.Count() >= 8).Select(g => ToJson(new
        {
            date = g.Key, max = g.Max(h => h.Num("temp")!.Value), min = g.Min(h => h.Num("temp")!.Value),
            cat = DailyCategory(hours, g.Key, off), pop = g.Max(h => h.Num("pop") ?? 0)
        })).ToArray();
        return ToJson(new { hourly, daily, tzOffset = off });
    }

    private Task<JsonElement> CallAsync(string key, string path, CancellationToken token) =>
        ApiPlatform.GetAsync(http, Label, key, $"https://api.openweathermap.org/data/2.5/{path}&units=metric&appid={Uri.EscapeDataString(key ?? "")}", token);

    public async Task<JsonElement> FetchForecastAsync(string key, Coordinates loc, int? tzOffset, CancellationToken token)
    {
        var q = $"lat={Fixed(loc.Lat, 4)}&lon={Fixed(loc.Lon, 4)}";
        var current = CallAsync(key, "weather?" + q, token);
        var forecast = CallAsync(key, "forecast?" + q, token);
        var parsed = ParseForecast(await forecast.ConfigureAwait(false), tzOffset);
        return ToJson(new
        {
            source = "owm", label = Label, upstream = "owm", current = ParseCurrent(await current.ConfigureAwait(false)),
            hourly = parsed.Get("hourly"), daily = parsed.Get("daily")
        });
    }

    public async Task<string> TestAsync(string key, CancellationToken token)
    {
        var j = await CallAsync(key, "weather?lat=51.51&lon=-0.13", token).ConfigureAwait(false);
        return $"51.51, -0.13 · {Fmt(j.Get("main").Num("temp"))}°";
    }

    internal static string Fmt(double? value) => value is { } v ? Math.Round(v).ToString(System.Globalization.CultureInfo.InvariantCulture) : "--";
}
