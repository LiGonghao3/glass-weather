using GlassWeather.Core.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed class QWeatherCredentials(string host, string key)
{
    public string Host { get; } = host;
    public string Key { get; } = key;
}

public sealed class QWeatherException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class QWeather(IWeatherHttp http)
{
    public const string Label = "和风天气";

    public static string NormalizeHost(string? host) =>
        Regex.Split(Regex.Replace(host?.Trim() ?? "", "^https?://", "", RegexOptions.IgnoreCase), @"[/?#\s]")[0];

    private static string LatLon(Coordinates loc) => $"{Fixed(loc.Lat, 2)}/{Fixed(loc.Lon, 2)}";
    private static double? Value(JsonElement obj) => obj.ValueKind == JsonValueKind.Object ? obj.Num("value") : obj.Num();
    private static double? Kmh(JsonElement speed) => Value(speed) * (
        Regex.IsMatch(speed.Text("unit") ?? "", "m/s|mps", RegexOptions.IgnoreCase) ? 3.6 : 1);
    private static double? Percent(double? value) => value <= 1 ? value * 100 : value;
    private static string? Category(JsonElement condition) =>
        FromQWeather(condition.Get("code").Num(allowEmpty: true), condition.Text("text"));
    private static string? Detail(JsonElement condition) => DetailFromQWeather(condition.Get("code").Num(allowEmpty: true));

    private async Task<JsonElement> CallAsync(QWeatherCredentials cfg, string path, CancellationToken token)
    {
        var host = NormalizeHost(cfg.Host);
        if (host.Length == 0 || string.IsNullOrEmpty(cfg.Key)) throw new QWeatherException("未配置和风天气 API Host / Key", 0);
        if (!Uri.TryCreate("https://" + host, UriKind.Absolute, out var endpoint) ||
            endpoint.Host.Length == 0 || endpoint.UserInfo.Length != 0 || host.Contains('\\'))
            throw new QWeatherException("和风天气 API Host 无效", 0);
        var response = await http.GetAsync(endpoint.GetLeftPart(UriPartial.Authority) + path, token,
            new Dictionary<string, string> { ["X-QW-Api-Key"] = cfg.Key }).ConfigureAwait(false);
        var body = response.Body;
        if (!response.Ok)
        {
            var error = body.Get("error");
            var detail = error.NonEmpty("detail");
            throw new QWeatherException(error.HasValue()
                ? (error.NonEmpty("title") ?? error.NonEmpty("type") ?? "Error") + (detail == null ? "" : ": " + detail)
                : $"HTTP {(int)response.Status}", (int)response.Status);
        }
        var code = body.Get("code");
        if (code.Truthy() && (code.ValueKind != JsonValueKind.String || code.Text() != "200"))
            throw new QWeatherException($"code {code.Text()}", (int)(code.Num() ?? 0));
        return body;
    }

    public static JsonElement ParseForecast(JsonElement cur, JsonElement hr, JsonElement dy, int tzOffset, long now)
    {
        var condition = cur.Get("condition");
        var wind = cur.Get("wind");
        var current = !cur.Flag("temperature") ? Null : ToJson(new
        {
            time = cur.Flag("validTime") ? ParseTime(cur.Text("validTime")) : now,
            temp = Value(cur.Get("temperature")), feels = Value(cur.Get("feelsLike")), humidity = Percent(cur.Num("humidity")),
            wind = Kmh(wind.Get("speed")), windDeg = wind.Get("direction").Num("degree"), windScale = wind.Num("scale"),
            gust = Kmh(cur.Get("windGust")), pressure = Value(cur.Get("pressure")), precip = Value(cur.Get("precipitation").Get("amount")),
            visibility = Value(cur.Get("visibility")), uv = cur.Num("uvIndex"), cat = Category(condition), detail = Detail(condition),
            text = condition.NonEmpty("text")
        });
        var hourly = hr.Get("hours").Rows().Select(h => new
        {
            t = ParseTime(h.Text("forecastTime")), temp = Value(h.Get("temperature")), cat = Category(h.Get("condition")),
            detail = Detail(h.Get("condition")),
            pop = Percent(h.Get("precipitation").Num("probability")), precip = Value(h.Get("precipitation").Get("amount"))
        }).Where(x => x.t != null && x.temp != null).ToArray();
        var daily = dy.Get("days").Rows().Select(d =>
        {
            var day = d.Get("daytime");
            var night = d.Get("nighttime");
            var astro = d.Get("astro");
            var dayCondition = day.Get("condition");
            var pops = new[] { day.Get("precipitation").Num("probability"), night.Get("precipitation").Num("probability") };
            var t = ParseTime(d.Text("forecastStartTime"));
            return new
            {
                date = t is { } ts ? LocalDate(ts, tzOffset) : null,
                max = Value(d.Get("temperatureMax")), min = Value(d.Get("temperatureMin")),
                cat = Category(dayCondition), detail = Detail(dayCondition), text = dayCondition.NonEmpty("text"), pop = Percent(pops.Max()),
                sunrise = ParseTime(astro.Text("sunrise")), sunset = ParseTime(astro.Text("sunset")), uv = d.Num("uvIndexMax")
            };
        }).Where(x => x.max != null && x.date != null).ToArray();
        // QWeather does not publish the station position, so fusion treats its "now" as one model-like vote
        return ToJson(new { source = "qw", label = Label, observed = current.HasValue(), current, hourly, daily });
    }

    public async Task<JsonElement> FetchForecastAsync(QWeatherCredentials cfg, Coordinates loc, int tzOffset, long now, CancellationToken token)
    {
        var coords = LatLon(loc);
        var parts = await Task.WhenAll(CallAsync(cfg, $"/weather/v1/current/{coords}?lang=zh", token),
            CallAsync(cfg, $"/weather/v1/hourly/{coords}?hours=48&lang=zh", token),
            CallAsync(cfg, $"/weather/v1/daily/{coords}?days=7&lang=zh", token)).ConfigureAwait(false);
        return ParseForecast(parts[0], parts[1], parts[2], tzOffset, now);
    }

    public async Task<JsonElement> FetchMinutelyAsync(QWeatherCredentials cfg, Coordinates loc, long now, CancellationToken token)
    {
        var query = Query(("location", $"{Fixed(loc.Lon, 2)},{Fixed(loc.Lat, 2)}"), ("lang", "zh"));
        var json = await CallAsync(cfg, "/v7/minutely/5m?" + query, token).ConfigureAwait(false);
        return ToJson(new
        {
            summary = json.NonEmpty("summary") ?? "", updateTime = json.Flag("updateTime") ? ParseTime(json.Text("updateTime")) : now,
            items = json.Get("minutely").Rows().Select(m => new
            {
                t = ParseTime(m.Text("fxTime")), precip = m.Num("precip") ?? 0, type = m.Text("type")
            }).ToArray()
        });
    }

    public async Task<JsonElement> FetchAirAsync(QWeatherCredentials cfg, Coordinates loc, CancellationToken token)
    {
        var json = await CallAsync(cfg, $"/airquality/v1/current/{LatLon(loc)}?lang=zh", token).ConfigureAwait(false);
        var indexes = json.Get("indexes").Rows().ToArray();
        if (indexes.Length == 0) return Null;
        var index = indexes.FirstOrDefault(i => i.Text("code") is not ("qaqi" or "us-epa"));
        if (!index.HasValue()) index = indexes.FirstOrDefault(i => i.Text("code") == "us-epa");
        if (!index.HasValue()) index = indexes[0];
        double? Pollutant(string code) => json.Get("pollutants").Rows().FirstOrDefault(p => p.Text("code") == code)
            .Get("concentration").Num("value");
        return ToJson(new
        {
            aqi = index.Num("aqi"), display = index.Text("aqiDisplay"), category = index.Text("category"), standard = index.Text("code"),
            primary = EngineText.Pollutant(index.Get("primaryPollutant").NonEmpty("code") ?? index.Get("primaryPollutant").NonEmpty("name")), pm25 = Pollutant("pm2p5"), pm10 = Pollutant("pm10"),
            advice = index.Get("health").Get("advice").NonEmpty("generalPopulation"), source = Label
        });
    }

    public async Task<IReadOnlyList<SearchPlace>> SearchAsync(QWeatherCredentials cfg, string name, CancellationToken token)
    {
        var json = await CallAsync(cfg, "/geo/v2/city/lookup?" +
            Query(("location", name), ("number", "10"), ("lang", RequestLanguage.QWeather(Tr.Current.Code))), token).ConfigureAwait(false);
        return json.Get("location").Rows().Where(l => l.Num("lat") != null && l.Num("lon") != null).Select((l, idx) =>
        {
            var place = l.Text("name") ?? "";
            var adm1 = l.NonEmpty("adm1");
            var adm2 = l.NonEmpty("adm2");
            var country = l.NonEmpty("country");
            // Preserve cross-script query (e.g. "Bangkok" -> "曼谷") on the top QWeather city hit so it scores accurately.
            string[]? aliases = idx == 0 && OpenMeteo.IsCrossScript(name, place) ? [name] : null;
            return new SearchPlace(place, l.Num("lat")!.Value, l.Num("lon")!.Value,
                string.Join(" · ", new[] { adm2 == place ? null : adm2, adm1, country }.OfType<string>()), Kind: "admin", Aliases: aliases);
        }).ToArray();
    }

    public async Task<string> TestAsync(QWeatherCredentials cfg, CancellationToken token)
    {
        var json = await CallAsync(cfg, "/weather/v1/current/39.90/116.40?lang=" + RequestLanguage.QWeather(Tr.Current.Code), token)
            .ConfigureAwait(false);
        var temp = Value(json.Get("temperature"));
        return $"39.90, 116.40 · {temp?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}° {json.Get("condition").Text("text")}";
    }
}
