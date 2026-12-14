using System.Globalization;
using System.Net;
using System.Text.Json;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed class BrightSky(IWeatherHttp http)
{
    public const string Label = "德国气象局 DWD（Bright Sky）";
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    public static string IconToCategory(string? icon, string? condition) => icon switch
    {
        "clear-day" or "clear-night" => "clear",
        "partly-cloudy-day" or "partly-cloudy-night" or "wind" => "partly",
        "cloudy" => "overcast", "fog" or "rain" or "sleet" => icon, "snow" => "lightSnow",
        "hail" or "thunderstorm" => "thunder",
        _ => condition?.Trim().ToLowerInvariant() switch
        {
            "dry" => "partly", "fog" => "fog", "rain" => "rain", "sleet" => "sleet",
            "snow" => "lightSnow", "hail" or "thunderstorm" => "thunder", _ => "overcast"
        }
    };

    // brightsky.js brightskyDetail: wind (on its sky category) and hail (on thunder)
    public static string? Detail(string? icon, string? condition) =>
        icon == "wind" ? "windy"
        : icon == "hail" || (!IsKnownIcon(icon) && condition?.Trim().ToLowerInvariant() == "hail") ? "hail" : null;

    private static bool IsKnownIcon(string? icon) => icon is "clear-day" or "clear-night" or "partly-cloudy-day"
        or "partly-cloudy-night" or "cloudy" or "fog" or "wind" or "rain" or "sleet" or "snow" or "hail" or "thunderstorm";

    private static bool? IsDay(string? icon) =>
        icon?.Contains("night", StringComparison.OrdinalIgnoreCase) == true ? false :
        icon?.Contains("day", StringComparison.OrdinalIgnoreCase) == true ? true : null;

    public static JsonElement ParseCurrent(JsonElement json, long now)
    {
        var w = json.Get("weather");
        if (!w.Get("temperature").HasValue() || json.Get("sources").At(0).Num("distance") > 30_000) return Null;
        var icon = w.Text("icon");
        return ToJson(new
        {
            time = ParseTime(w.Text("timestamp")) ?? now, temp = w.Num("temperature"), feels = (double?)null,
            humidity = w.Num("relative_humidity"), wind = w.Num("wind_speed_10"), windDeg = w.Num("wind_direction_10"),
            gust = w.Num("wind_gust_speed_10"), pressure = w.Num("pressure_msl"), precip = w.Num("precipitation_10"),
            cat = IconToCategory(icon, w.Text("condition")), detail = Detail(icon, w.Text("condition")), isDay = IsDay(icon)
        });
    }

    public static ForecastHours ParseWeather(JsonElement json)
    {
        int? offset = null;
        var hours = new List<JsonElement>();
        foreach (var w in json.Get("weather").Rows())
        {
            var timestamp = w.Text("timestamp");
            if (ParseTime(timestamp) is not { } t) continue;
            offset ??= OffsetSeconds(timestamp);
            if (w.Num("temperature") is not { } temp) continue;
            var icon = w.Text("icon");
            hours.Add(ToJson(new
            {
                t, temp, humidity = w.Num("relative_humidity"), feels = (double?)null,
                cat = IconToCategory(icon, w.Text("condition")), detail = Detail(icon, w.Text("condition")),
                pop = w.Num("precipitation_probability"),
                precip = w.Num("precipitation"), pressure = w.Num("pressure_msl"), wind = w.Num("wind_speed"),
                windDeg = w.Num("wind_direction"), gust = w.Num("wind_gust_speed"), isDay = IsDay(icon)
            }));
        }
        return new(hours, offset ?? 3600);
    }

    public static string BerlinToday(long now) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(now), Berlin)
        .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static JsonElement[] AggregateDaily(IEnumerable<JsonElement> hours, int offset) =>
        ProviderData.AggregateDaily(hours, offset);

    public async Task<JsonElement> FetchAsync(Coordinates loc, long now, CancellationToken token)
    {
        var today = BerlinToday(now);
        var last = DateOnly.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(7)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var coords = Query(("lat", Fixed(loc.Lat, 4)), ("lon", Fixed(loc.Lon, 4)));
        const string endpoint = "https://api.brightsky.dev/";
        var parts = await Task.WhenAll(
            RequestLocal(http, endpoint + "current_weather?" + coords, "Bright Sky 暂时无法连接", token),
            RequestLocal(http, endpoint + "weather?" + coords + "&" +
                Query(("date", today), ("last_date", last), ("tz", "Europe/Berlin")), "Bright Sky 暂时无法连接", token))
            .ConfigureAwait(false);

        if (parts.Any(r => r.Status == HttpStatusCode.NotFound))
            return Unavailable("dwd", Label, "dwd", "此地点不在 DWD 覆盖范围");
        var failed = parts.FirstOrDefault(r => !r.Ok);
        if (failed != null) throw new InvalidOperationException($"Bright Sky 返回 HTTP {(int)failed.Status}");
        var current = ParseCurrent(parts[0].Body, now);
        var (hourly, tzOffset) = ParseWeather(parts[1].Body);
        var station = parts[0].Body.Get("sources").At(0);
        return ToJson(new
        {
            source = "dwd", label = Label, upstream = "dwd", observed = current.HasValue(),
            obs = current.HasValue() && station.HasValue() ? new
            {
                station = station.NonEmpty("station_name"), distKm = (station.Num("distance") ?? 0) / 1000, elev = station.Num("height")
            } : null,
            current, hourly, daily = AggregateDaily(hourly, tzOffset), tzOffset
        });
    }
}
