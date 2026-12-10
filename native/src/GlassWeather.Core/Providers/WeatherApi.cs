using System.Text.Json;
using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ApiPlatform;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

// WeatherAPI.com (free plan): one forecast.json request gives current, hourly and daily (3 days on the free plan).
// Port of src/core/providers/weatherapi.js.
public sealed partial class WeatherApi(IWeatherHttp http)
{
    public const string Label = "WeatherAPI.com";

    public static string?[] ToCategory(double? code) => code switch
    {
        1000 => Pair("clear"),
        1003 => Pair("partly"),
        1006 or 1009 => Pair("overcast"),
        1012 or 1033 or 1036 or 1039 => Pair("haze"),
        1042 => Pair("haze", "severeHaze"),
        1015 or 1045 or 1048 => Pair("dust", "floatingDust"),
        1018 => Pair("dust", "blowingSand"),
        1021 or 1024 => Pair("dust", "sandstorm"),
        1027 => Pair("dust", "severeSandstorm"),
        1030 => Pair("fog", "mist"),
        1135 => Pair("fog"),
        1147 => Pair("fog", "freezingFog"),
        1063 or 1150 or 1153 or 1180 or 1183 => Pair("lightRain"),
        1186 or 1189 => Pair("rain"),
        1192 or 1195 => Pair("heavyRain"),
        1072 or 1168 or 1171 => Pair("freezing", "freezingDrizzle"),
        1198 or 1201 => Pair("freezing"),
        1069 or 1204 or 1207 or 1237 or 1261 or 1264 => Pair("sleet"),
        1249 or 1252 => Pair("sleet", "sleetShower"),
        1066 or 1210 or 1213 => Pair("lightSnow"),
        1114 or 1216 or 1219 => Pair("snow"),
        1222 or 1225 => Pair("heavySnow"),
        1117 => Pair("blizzard"),
        1255 => Pair("lightSnow", "snowShower"),
        1258 => Pair("snow", "snowShower"),
        1240 => Pair("shower", "lightShower"),
        1243 => Pair("shower"),
        1246 => Pair("storm", "heavyShower"),
        1087 or 1273 or 1276 or 1279 or 1282 => Pair("thunder"),
        _ => Pair(null)
    };

    [GeneratedRegex(@"^(\d{1,2}):(\d{2})\s*(AM|PM)$", RegexOptions.IgnoreCase)]
    private static partial Regex ClockPattern();
    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2}) (\d{1,2}):(\d{2})")]
    private static partial Regex LocalTimePattern();

    // "06:48 AM" on a local date → epoch ms
    private static long? Clock(string? date, string? text, int tzOffset)
    {
        var m = ClockPattern().Match((text ?? "").Trim());
        if (!m.Success || string.IsNullOrEmpty(date)) return null;
        var h = int.Parse(m.Groups[1].Value) % 12;
        if (m.Groups[3].Value.Equals("PM", StringComparison.OrdinalIgnoreCase)) h += 12;
        return ParseTime($"{date}T{h:00}:{m.Groups[2].Value}:00Z") - tzOffset * 1000L;
    }

    private static double? Chance(double? rain, double? snow) =>
        rain == null && snow == null ? null : Math.Max(rain ?? 0, snow ?? 0);

    public static JsonElement ParseForecast(JsonElement j)
    {
        var loc = j.Get("location");
        // the location's UTC offset: its local clock read as UTC, minus the real instant
        var lt = LocalTimePattern().Match(loc.Text("localtime") ?? "");
        var localAsUtc = lt.Success ? ParseTime($"{lt.Groups[1].Value}T{lt.Groups[2].Value.PadLeft(2, '0')}:{lt.Groups[3].Value}:00Z") : null;
        var epoch = loc.Num("localtime_epoch");
        var tzOffset = localAsUtc is { } l && epoch is { } e && e != 0 ? (int)Math.Floor((l - e * 1000) / 900e3 + 0.5) * 900 : 0;
        var c = j.Get("current");
        var current = Null;
        if (c.ValueKind == JsonValueKind.Object && c.Num("temp_c") != null)
        {
            var pair = ToCategory(c.Get("condition").Num("code"));
            current = ToJson(new
            {
                time = (c.Num("last_updated_epoch") ?? 0) * 1000, temp = c.Num("temp_c"), feels = c.Num("feelslike_c"), humidity = c.Num("humidity"),
                wind = c.Num("wind_kph"), windDeg = c.Num("wind_degree"), gust = c.Num("gust_kph"), pressure = c.Num("pressure_mb"),
                precip = c.Num("precip_mm"), visibility = c.Num("vis_km"), uv = c.Num("uv"), cat = pair[0], detail = pair[1],
                isDay = c.Num("is_day") is { } d ? d != 0 : (bool?)null
            });
        }
        var days = j.Get("forecast").Get("forecastday").Rows().ToArray();
        var hourly = days.SelectMany(d => d.Get("hour").Rows()).Select(h =>
        {
            var pair = ToCategory(h.Get("condition").Num("code"));
            return ToJson(new
            {
                t = (h.Num("time_epoch") ?? 0) * 1000, temp = h.Num("temp_c"), humidity = h.Num("humidity"), feels = h.Num("feelslike_c"),
                cat = pair[0], detail = pair[1], pop = Chance(h.Num("chance_of_rain"), h.Num("chance_of_snow")), precip = h.Num("precip_mm"),
                pressure = h.Num("pressure_mb"), wind = h.Num("wind_kph"), windDeg = h.Num("wind_degree"), gust = h.Num("gust_kph"),
                isDay = h.Num("is_day") is { } d ? d != 0 : (bool?)null
            });
        }).Where(h => h.Num("temp") != null).ToArray();
        var daily = days.Select(d =>
        {
            var day = d.Get("day");
            var astro = d.Get("astro");
            var date = d.Text("date");
            return new
            {
                date, max = day.Num("maxtemp_c"), min = day.Num("mintemp_c"),
                cat = DailyCategory(hourly, date, tzOffset) ?? ToCategory(day.Get("condition").Num("code"))[0],
                pop = Chance(day.Num("daily_chance_of_rain"), day.Num("daily_chance_of_snow")),
                sunrise = Clock(date, astro.Text("sunrise"), tzOffset), sunset = Clock(date, astro.Text("sunset"), tzOffset), uv = day.Num("uv")
            };
        }).Where(d => d.max != null).ToArray();
        return ToJson(new { current, hourly, daily, tzOffset });
    }

    private Task<JsonElement> CallAsync(string key, string q, CancellationToken token) =>
        ApiPlatform.GetAsync(http, Label, key,
            $"https://api.weatherapi.com/v1/forecast.json?key={Uri.EscapeDataString(key ?? "")}&q={q}&days=3&aqi=no&alerts=no", token);

    public async Task<JsonElement> FetchForecastAsync(string key, Coordinates loc, CancellationToken token)
    {
        var p = ParseForecast(await CallAsync(key, $"{Fixed(loc.Lat, 4)},{Fixed(loc.Lon, 4)}", token).ConfigureAwait(false));
        return ToJson(new
        {
            source = "wapi", label = Label, upstream = "wapi", current = p.Get("current"), hourly = p.Get("hourly"), daily = p.Get("daily")
        });
    }

    public async Task<string> TestAsync(string key, CancellationToken token)
    {
        var p = ParseForecast(await CallAsync(key, "51.51,-0.13", token).ConfigureAwait(false));
        return $"51.51, -0.13 · {OpenWeatherMap.Fmt(p.Get("current").Num("temp"))}°";
    }
}
