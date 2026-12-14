using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed class NationalWeatherService(IWeatherHttp http)
{
    public const string Label = "美国国家气象局 NWS";
    private const string Endpoint = "https://api.weather.gov";
    private static readonly Dictionary<string, string> NwsHeaders = new()
    {
        ["User-Agent"] = UserAgent, ["Accept"] = "application/geo+json"
    };
    private readonly ConcurrentDictionary<string, JsonElement> points = new();
    private static readonly string[] Compass =
        ["N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"];
    private static readonly (string Pattern, string Category)[] ForecastCategories =
    [
        ("thunder", "thunder"), ("blizzard", "blizzard"), ("heavy snow", "heavySnow"), ("snow", "lightSnow"),
        ("sleet|freezing", "freezing"), ("heavy rain", "heavyRain"), ("showers", "shower"), ("rain", "rain"),
        ("drizzle", "drizzle"), ("fog", "fog"), ("haze|smoke|dust", "haze"),
        ("overcast|mostly cloudy|cloudy", "overcast"), ("partly", "partly"),
        ("mostly sunny|mostly clear", "few"), ("sunny|clear", "clear")
    ];

    public static double? CompassToDegrees(string? text)
    {
        var index = Array.IndexOf(Compass, text?.Trim().ToUpperInvariant());
        return index >= 0 ? index * 22.5 : null;
    }

    public static double? ParseWindSpeed(string? text)
    {
        var matches = Regex.Matches(text ?? "", @"-?\d+(?:\.\d+)?");
        if (matches.Count > 0)
            return matches.Average(m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture));
        return text?.Contains("calm", StringComparison.OrdinalIgnoreCase) == true ? 0 : null;
    }

    public static string ForecastCategory(string? text) =>
        ForecastCategories.FirstOrDefault(e => Regex.IsMatch(text ?? "", e.Pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Category ?? "partly";

    // nws.js shortForecastToDetail: tornado, hail (with thunder: thunder with hail), smoke, wind words
    public static string? ForecastDetail(string? text)
    {
        bool Has(string pattern) => Regex.IsMatch(text ?? "", pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (Has("tornado")) return "tornado";
        if (Has("hail")) return Has("thunder") ? "thunderHail" : "hail";
        if (Has("smoke")) return "smoke";
        return Has("windy|breezy|blustery") ? "windy" : null;
    }

    public static ForecastHours ParseHourly(JsonElement json)
    {
        int? offset = null;
        var hours = new List<JsonElement>();
        foreach (var p in json.Get("properties").Get("periods").Rows())
        {
            var start = p.Text("startTime");
            if (ParseTime(start) is not { } t) continue;
            offset ??= OffsetSeconds(start);
            if (p.Num("temperature") is not { } temp) continue;
            hours.Add(ToJson(new
            {
                t, temp, humidity = p.Get("relativeHumidity").Num("value"), feels = (double?)null,
                cat = ForecastCategory(p.Text("shortForecast")), detail = ForecastDetail(p.Text("shortForecast")),
                pop = p.Get("probabilityOfPrecipitation").Num("value"),
                precip = (double?)null, pressure = (double?)null, wind = ParseWindSpeed(p.Text("windSpeed")),
                windDeg = CompassToDegrees(p.Text("windDirection")), gust = ParseWindSpeed(p.Text("windGust")),
                isDay = p.Boolean("isDaytime")
            }));
        }
        return new(hours, offset ?? 0);
    }

    public static JsonElement[] AggregateDaily(IEnumerable<JsonElement> hours, int offset) =>
        ProviderData.AggregateDaily(hours, offset);

    public static double StationDistance(Coordinates a, Coordinates b) => HaversineKm(a, b);

    public static WeatherStation? ParseStations(JsonElement json)
    {
        var feature = json.Get("features").At(0);
        var coords = feature.Get("geometry").Get("coordinates");
        if (coords.At(0).Num() is not { } lon || coords.At(1).Num() is not { } lat) return null;
        var props = feature.Get("properties");
        return new(props.NonEmpty("stationIdentifier") ?? (feature.Text("id") ?? "").Split('/')[^1],
            lat, lon, props.Get("elevation").Num("value"));
    }

    public static JsonElement ParseLatest(JsonElement json, long now)
    {
        var p = json.Get("properties");
        if (ParseTime(p.Text("timestamp")) is not { } time || now - time >= 2 * Hour ||
            p.Get("temperature").Num("value") is not { } temp) return Null;
        return ToJson(new
        {
            time, temp, feels = (double?)null, humidity = p.Get("relativeHumidity").Num("value"),
            wind = p.Get("windSpeed").Num("value"), windDeg = p.Get("windDirection").Num("value"),
            gust = p.Get("windGust").Num("value"), pressure = p.Get("barometricPressure").Num("value") / 100,
            precip = (double?)null, cat = ForecastCategory(p.Text("textDescription")),
            detail = ForecastDetail(p.Text("textDescription")), isDay = (bool?)null
        });
    }

    public static JsonElement CurrentFromHourly(IEnumerable<JsonElement> hourly, long now)
    {
        var h = hourly.FirstOrDefault(h => h.Epoch("t") >= now);
        if (!h.HasValue()) return Null;
        return ToJson(new
        {
            time = h.Epoch("t"), temp = h.Num("temp"), feels = (double?)null, humidity = h.Num("humidity"),
            wind = h.Num("wind"), windDeg = h.Num("windDeg"), gust = h.Num("gust"), pressure = (double?)null,
            precip = h.Num("precip"), cat = h.Text("cat"), isDay = h.Boolean("isDay")
        });
    }

    private Task<WeatherResponse> GET(string url, CancellationToken token)
    {
        // NWS supplies these URLs in the points response.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "api.weather.gov")
            throw new InvalidOperationException("美国国家气象局返回了无效的链接");
        return RequestLocal(http, url, "美国国家气象局暂时无法连接", token, NwsHeaders);
    }

    private async Task<WeatherResponse?> OptionalGet(string url, CancellationToken token)
    {
        try { return await GET(url, token).ConfigureAwait(false); }
        catch (InvalidOperationException) { return null; }
        catch (TimeoutException) { return null; }
    }

    public async Task<JsonElement> FetchAsync(Coordinates loc, long now, CancellationToken token)
    {
        var key = $"{Fixed(loc.Lat, 4)},{Fixed(loc.Lon, 4)}";
        if (!points.TryGetValue(key, out var props))
        {
            var response = await GET(Endpoint + "/points/" + key, token).ConfigureAwait(false);
            if (response.Status == HttpStatusCode.NotFound)
                return Unavailable("nws", Label, "nws", "此地点不在 NWS 覆盖范围");
            props = response.Body.Get("properties");
            if (!response.Ok || !props.HasValue()) throw new InvalidOperationException($"美国国家气象局返回 HTTP {(int)response.Status}");
            points.TryAdd(key, props);
        }

        var hrTask = GET(props.Text("forecastHourly") + "?units=si", token);
        var stTask = props.NonEmpty("observationStations") is { } url ? OptionalGet(url, token) : Task.FromResult<WeatherResponse?>(null);
        await Task.WhenAll((Task)hrTask, stTask).ConfigureAwait(false);
        var hr = await hrTask.ConfigureAwait(false);
        if (!hr.Ok) throw new InvalidOperationException($"美国国家气象局返回 HTTP {(int)hr.Status}");
        var (hourly, tzOffset) = ParseHourly(hr.Body);

        var st = await stTask.ConfigureAwait(false);
        var station = st?.Ok == true ? ParseStations(st.Body) : null;
        var current = Null;
        double? distance = station == null ? null : HaversineKm(loc, new(station.Lat, station.Lon));
        if (station != null && distance <= 30)
        {
            var response = await OptionalGet(Endpoint + "/stations/" + Uri.EscapeDataString(station.Id) +
                "/observations/latest", token).ConfigureAwait(false);
            if (response?.Ok == true) current = ParseLatest(response.Body, now);
        }
        var observed = current.HasValue();
        if (!observed) current = CurrentFromHourly(hourly, now);
        return ToJson(new
        {
            source = "nws", label = Label, upstream = "nws", observed,
            obs = observed ? new { station = station!.Id, distKm = distance, elev = station.Elev } : null,
            current, hourly, daily = AggregateDaily(hourly, tzOffset), tzOffset
        });
    }
}
