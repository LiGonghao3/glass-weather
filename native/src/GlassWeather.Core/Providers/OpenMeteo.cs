using GlassWeather.Core.Text;
using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;
using GlassWeather.Core.Geo;

namespace GlassWeather.Core.Providers;

public sealed record WeatherModel(string Id, string Model, string Label, string Upstream, ProviderCoverage? Coverage = null);

public sealed record ModelSelection(IReadOnlyList<string> Keys, IReadOnlyList<JsonElement> Na);

public sealed class OpenMeteo(IWeatherHttp http)
{
    private const string OutsideCoverage = "此地点不在该区域模型的覆盖范围";
    private static readonly WeatherModel[] Models =
    [
        new("om_best", "best_match", "Open-Meteo 最优匹配", "mixed"),
        new("om_ecmwf", "ecmwf_ifs", "ECMWF IFS", "ecmwf"),
        new("om_gfs", "gfs_seamless", "NOAA GFS / HRRR", "ncep"),
        new("om_icon", "icon_seamless", "DWD ICON", "dwd-icon"),
        new("om_jma", "jma_seamless", "日本气象厅 JMA", "jma"),
        new("om_ukmo", "ukmo_seamless", "英国气象局 UKMO", "ukmo"),
        new("om_mf", "meteofrance_seamless", "法国气象局 ARPEGE/AROME", "meteofrance"),
        new("om_gem", "gem_seamless", "加拿大环境部 GEM", "eccc"),
        new("om_cma", "cma_grapes_global", "中国气象局 GRAPES", "cma"),
        new("om_knmi", "knmi_harmonie_arome_europe", "荷兰 KNMI HARMONIE", "harmonie", Coverage: new(35, 72, -15, 35)),
        new("om_dmi", "dmi_harmonie_arome_europe", "丹麦 DMI HARMONIE", "harmonie", Coverage: new(35, 75, -30, 45)),
        new("om_metno", "metno_nordic", "挪威 MET Nordic", "harmonie", Coverage: new(52, 73, -2, 35)),
        new("om_ch", "meteoswiss_icon_ch2", "瑞士 MeteoSwiss ICON-CH", "meteoswiss", Coverage: new(42, 50, 0, 17)),
        new("om_it", "italia_meteo_arpae_icon_2i", "意大利 ItaliaMeteo ICON-2I", "italiameteo", Coverage: new(33, 50, 2, 22))
    ];
    private static readonly Dictionary<string, WeatherModel> ModelsById = Models.ToDictionary(m => m.Id);
    private const string HourlyVariables = "temperature_2m,relative_humidity_2m,apparent_temperature,weather_code,precipitation_probability,precipitation,pressure_msl,wind_speed_10m,wind_direction_10m,wind_gusts_10m,is_day";
    private const string DailyVariables = "weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max,sunrise,sunset,uv_index_max";

    public static WeatherModel Model(string id) => ModelsById[id];

    // openmeteo.js modelsFor: which models to request for a location; the rest come back as "not applicable" entries
    public static ModelSelection Select(Coordinates location)
    {
        var keys = new List<string>();
        var na = new List<JsonElement>();
        foreach (var model in Models)
        {
            if (model.Coverage?.Contains(location) != false) keys.Add(model.Id);
            else na.Add(Unavailable(model.Id, model.Label, model.Upstream, OutsideCoverage));
        }
        return new(keys, na);
    }

    public static JsonElement CurrentFromHourly(IReadOnlyList<JsonElement> hourly, long now)
    {
        if (hourly.Count == 0) return Null;
        var next = 0;
        while (next < hourly.Count && hourly[next].Epoch("t") <= now) next++;
        var index = Math.Max(0, next - 1);
        var a = hourly[index];
        var at = a.Epoch("t");
        if (at == null || Math.Abs(now - at.Value) > 3 * Hour) return Null;
        var b = index + 1 < hourly.Count ? hourly[index + 1] : a;
        var step = b.Epoch("t") - at;
        var f = step is null or 0 ? 0 : Math.Clamp((now - at.Value) / (double)step.Value, 0, 1);
        var near = f < 0.5 ? a : b;

        double? Lerp(string key) => a.Num(key) is { } x && b.Num(key) is { } y ? x + (y - x) * f : near.Num(key);
        var temp = Lerp("temp");
        if (temp == null) return Null;
        var current = ToJson(new
        {
            time = now, temp, feels = Lerp("feels"), humidity = Lerp("humidity"), wind = Lerp("wind"),
            gust = Lerp("gust"), pressure = Lerp("pressure")
        });
        foreach (var field in new[] { "windDeg", "precip", "cat", "detail", "isDay" })
        {
            var value = near.Get(field);
            if (value.ValueKind != JsonValueKind.Undefined) current = current.With((field, value));
        }
        return current;
    }

    public static JsonElement ParseModel(JsonElement json, string id, long now)
    {
        var model = Model(id);
        var suffix = "_" + model.Model;
        var tzOffset = (int)(json.Num("utc_offset_seconds") ?? 0);
        long? ToEpoch(string? text) => ParseTime(text) - tzOffset * 1000L;
        JsonElement Column(JsonElement obj, string key, int i)
        {
            var specific = obj.Get(key + suffix);
            return (specific.HasValue() ? specific : obj.Get(key)).At(i);
        }

        var h = json.Get("hourly");
        var hoursPerDate = new Dictionary<string, int>();
        var hourly = new List<JsonElement>();
        var hourIndex = 0;
        foreach (var timestamp in h.Get("time").Rows())
        {
            var i = hourIndex++;
            JsonElement Value(string key) => Column(h, key, i);
            double? Number(string key) => Value(key).Num(allowEmpty: true);
            if (timestamp.Text() is not { Length: >= 10 } text || ToEpoch(text) is not { } t ||
                Number("temperature_2m") is not { } temp) continue;
            hoursPerDate[text[..10]] = hoursPerDate.GetValueOrDefault(text[..10]) + 1;
            var code = Value("weather_code");
            var day = Value("is_day");
            hourly.Add(ToJson(new
            {
                t, temp, humidity = Number("relative_humidity_2m"), feels = Number("apparent_temperature"),
                cat = code.HasValue() ? FromWmo(code.Num(allowEmpty: true)) : null,
                detail = code.HasValue() ? DetailFromWmo(code.Num(allowEmpty: true)) : null,
                pop = Number("precipitation_probability"), precip = Number("precipitation"), pressure = Number("pressure_msl"),
                wind = Number("wind_speed_10m"), windDeg = Number("wind_direction_10m"), gust = Number("wind_gusts_10m"),
                isDay = day.HasValue() ? day.Truthy() : (bool?)null
            }));
        }

        var d = json.Get("daily");
        var daily = d.Get("time").Rows().Select((day, i) =>
        {
            double? Number(string key) => Column(d, key, i).Num(allowEmpty: true);
            var date = day.Text() ?? "";
            var max = Number("temperature_2m_max");
            if (max == null || hoursPerDate.GetValueOrDefault(date) < 20) return Null;
            var code = Column(d, "weather_code", i);
            var fromHours = DailyCategory(hourly, date, tzOffset);
            return ToJson(new
            {
                // daytime median of this model's own hours (backtest #4); Open-Meteo's daily code (the day's worst hour)
                // only when the hours are missing (and then also gives the detail)
                date, max, min = Number("temperature_2m_min"),
                cat = fromHours ?? (code.HasValue() ? FromWmo(code.Num(allowEmpty: true)) : null),
                detail = fromHours == null && code.HasValue() ? DetailFromWmo(code.Num(allowEmpty: true)) : null,
                pop = Number("precipitation_probability_max"), sunrise = ToEpoch(Column(d, "sunrise", i).Text()),
                sunset = ToEpoch(Column(d, "sunset", i).Text()), uv = Number("uv_index_max")
            });
        }).Where(day => day.HasValue()).ToArray();
        if (hourly.Count == 0 && daily.Length == 0)
            return model.Coverage != null ? Unavailable(id, model.Label, model.Upstream, OutsideCoverage)
                : Failed(id, model.Label, "该模型此地点无数据", model.Upstream);
        return ToJson(new
        {
            source = id, label = model.Label, upstream = model.Upstream, current = CurrentFromHourly(hourly, now),
            hourly, daily, tzOffset, elevation = json.Get("elevation").Num(allowEmpty: true)
        });
    }

    private async Task<JsonElement> GetAsync(string url, CancellationToken token)
    {
        var response = await http.GetAsync(url, token).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Body.NonEmpty("reason") ?? $"HTTP {(int)response.Status}");
        return response.Body;
    }

    // elevation: an airport's height (bias learning), so the models use it instead of their own DEM point
    public async Task<IReadOnlyList<JsonElement>> FetchModelsAsync(IReadOnlyList<string> keys, Coordinates loc, long now,
        CancellationToken token, double? elevation = null)
    {
        if (keys.Count == 0) return [];
        var query = Query(("latitude", Fixed(loc.Lat, 4)), ("longitude", Fixed(loc.Lon, 4)),
            ("hourly", HourlyVariables), ("daily", DailyVariables), ("timezone", "auto"), ("forecast_days", "7"),
            ("wind_speed_unit", "kmh"), ("models", string.Join(",", keys.Select(k => Model(k).Model))));
        if (elevation is { } elev && double.IsFinite(elev))
            query += "&" + Query(("elevation", elev.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var body = await GetAsync("https://api.open-meteo.com/v1/forecast?" + query, token).ConfigureAwait(false);
        return keys.Select(k => ParseModel(body, k, now)).ToArray();
    }

    public async Task<JsonElement> FetchAirAsync(Coordinates loc, CancellationToken token)
    {
        var body = await GetAsync("https://air-quality-api.open-meteo.com/v1/air-quality?" +
            Query(("latitude", Fixed(loc.Lat, 3)), ("longitude", Fixed(loc.Lon, 3)), ("current", "us_aqi,pm2_5,pm10")),
            token).ConfigureAwait(false);
        var c = body.Get("current");
        return c.Num("us_aqi") is { } aqi
            ? ToJson(new { aqi = Round(aqi), standard = "US", pm25 = c.Num("pm2_5"), pm10 = c.Num("pm10"), source = "Open-Meteo (CAMS)" })
            : Null;
    }

    // Open-Meteo's GeoNames Chinese index misses or misranks several major foreign/regional cities (e.g. 东京 ->
    // small village in Jiangsu, 伦敦 -> London ON, 台北/首尔/纽约 -> empty). Querying their English GeoNames name
    // with language=zh returns the exact metropolis.
    private static readonly Dictionary<string, string> ChineseCityAliases = new(StringComparer.Ordinal)
    {
        ["东京"] = "Tokyo", ["东京都"] = "Tokyo", ["伦敦"] = "London", ["纽约"] = "New York", ["纽约市"] = "New York",
        ["首尔"] = "Seoul", ["台北"] = "Taipei", ["台北市"] = "Taipei", ["大阪"] = "Osaka", ["大阪市"] = "Osaka",
        ["京都"] = "Kyoto", ["横滨"] = "Yokohama", ["名古屋"] = "Nagoya", ["福冈"] = "Fukuoka", ["札幌"] = "Sapporo",
        ["罗马"] = "Rome", ["米兰"] = "Milan", ["威尼斯"] = "Venice", ["旧金山"] = "San Francisco", ["华盛顿"] = "Washington",
        ["芝加哥"] = "Chicago", ["西雅图"] = "Seattle", ["波士顿"] = "Boston", ["温哥华"] = "Vancouver", ["蒙特利尔"] = "Montreal",
        ["墨尔本"] = "Melbourne", ["奥克兰"] = "Auckland", ["慕尼黑"] = "Munich", ["法兰克福"] = "Frankfurt", ["汉堡"] = "Hamburg",
        ["苏黎世"] = "Zurich", ["日内瓦"] = "Geneva", ["维也纳"] = "Vienna", ["阿姆斯特丹"] = "Amsterdam", ["布鲁塞尔"] = "Brussels",
        ["雅典"] = "Athens", ["布拉格"] = "Prague", ["华沙"] = "Warsaw", ["斯德哥尔摩"] = "Stockholm", ["哥本哈根"] = "Copenhagen",
        ["奥斯陆"] = "Oslo", ["赫尔辛基"] = "Helsinki", ["开罗"] = "Cairo", ["迪拜"] = "Dubai", ["孟买"] = "Mumbai",
        ["新德里"] = "New Delhi", ["吉隆坡"] = "Kuala Lumpur", ["雅加达"] = "Jakarta", ["河内"] = "Hanoi",
        ["胡志明"] = "Ho Chi Minh City", ["胡志明市"] = "Ho Chi Minh City", ["马尼拉"] = "Manila", ["澳门"] = "Macau",
        ["高雄"] = "Kaohsiung", ["台中"] = "Taichung", ["釜山"] = "Busan", ["仁川"] = "Incheon",
    };

    public async Task<IReadOnlyList<SearchPlace>> SearchAsync(string name, CancellationToken token)
    {
        var ui = Tr.Current.Code;
        var primary = RequestLanguage.OpenMeteo(ui);
        var norm = PlaceRanking.Normalize(name);
        if (ChineseCityAliases.TryGetValue(norm, out var alias))
            return await QuerySearchAsync(alias, primary, ui, [name, alias], isPrimaryLang: true, token, zhName: name).ConfigureAwait(false);
        var results = await QuerySearchAsync(name, primary, ui, null, isPrimaryLang: true, token).ConfigureAwait(false);
        if (results.Length == 0 && ScriptLanguage(name) is { } fallback && fallback != primary)
        {
            results = await QuerySearchAsync(name, fallback, ui, [name], isPrimaryLang: false, token).ConfigureAwait(false);
            if (results.Length > 0)
                results = await LocalizeByGeoIdAsync(results, primary, ui, fallback, token).ConfigureAwait(false);
        }
        return results;
    }

    private async Task<SearchPlace[]> QuerySearchAsync(string query, string language, string ui, string[]? extraAliases,
        bool isPrimaryLang, CancellationToken token, string? zhName = null)
    {
        var body = await GetAsync("https://geocoding-api.open-meteo.com/v1/search?" +
            Query(("name", query), ("count", "10"), ("language", language), ("format", "json")), token).ConfigureAwait(false);
        return body.Get("results").Rows().Where(r => r.Num("latitude") != null && r.Num("longitude") != null)
            .OrderByDescending(r => r.Num("population") ?? 0)
            .Select((r, idx) =>
            {
                var raw = r.Text("name") ?? "";
                var shown = ui == "zh-Hans" && isPrimaryLang ? PlaceRanking.SimplifyChinese(raw) : raw;
                // When GeoNames translates a city into the target language (cross-script like "Bangkok" -> "曼谷",
                // or Latin exonym on the top populous hit like "London" -> "Londres" / "Tokyo" -> "Tokio"),
                // keep `query` as an alias so untranslated small towns ("London, Ontario", "Bangkok, Indonesia")
                // cannot outrank the major city.
                var translatedHit = isPrimaryLang && (IsCrossScript(query, shown)
                    || (idx == 0 && r.Num("population") > 0 && !PlaceRanking.Normalize(shown).Contains(PlaceRanking.Normalize(query), StringComparison.Ordinal)));
                var aliases = extraAliases == null && shown == raw && !translatedHit ? null
                    : new[] { raw, translatedHit ? query : "" }.Concat(extraAliases ?? []).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                var geoId = r.Num("id") is { } gid && gid is > 0 and <= int.MaxValue ? (int)gid : (int?)null;
                Dictionary<string, string>? names = null;
                if (isPrimaryLang && shown.Length > 0)
                {
                    names = new Dictionary<string, string>(StringComparer.Ordinal) { [ui] = shown };
                    if (idx == 0 && !string.IsNullOrEmpty(zhName) && ui != "zh-Hans")
                        names["zh-Hans"] = PlaceRanking.SimplifyChinese(zhName);
                }
                string? CleanPart(string? s) => s == null ? null : ui == "zh-Hans" && isPrimaryLang ? PlaceRanking.SimplifyChinese(s) : s;
                return new SearchPlace(shown, r.Num("latitude")!.Value, r.Num("longitude")!.Value,
                    string.Join(" · ", new[] { CleanPart(r.NonEmpty("admin2")), CleanPart(r.NonEmpty("admin1")), CleanPart(r.NonEmpty("country")) }.OfType<string>()),
                    Kind: PlaceRanking.GeoNamesKind(r.Text("feature_code")), Names: names, Aliases: aliases, GeoId: geoId);
            })
            .ToArray();
    }

    private async Task<SearchPlace[]> LocalizeByGeoIdAsync(SearchPlace[] results, string primary, string ui, string fallback, CancellationToken token)
    {
        var top = Math.Min(results.Length, 5);
        var localized = await Task.WhenAll(results.Take(top).Select(async p =>
        {
            if (p.GeoId is not { } id) return p;
            var hit = await PlaceSearch.Optional(() => FetchGeoNameAsync(id, primary, ui, token), null, token).ConfigureAwait(false);
            if (hit == null) return p;
            var names = new Dictionary<string, string>(StringComparer.Ordinal) { [ui] = hit.Value.Name };
            if (fallback == "zh" && p.Name.Length > 0) names["zh-Hans"] = PlaceRanking.SimplifyChinese(p.Name);
            else if (fallback is "en" or "ja" or "ko" or "de" or "fr" or "es" && p.Name.Length > 0) names[fallback] = p.Name;
            var aliases = new[] { p.Name, hit.Value.Name }.Concat(p.Aliases ?? []).Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal).ToArray();
            return p with { Name = hit.Value.Name, Desc = hit.Value.Desc.Length > 0 ? hit.Value.Desc : p.Desc, Names = names, Aliases = aliases };
        })).ConfigureAwait(false);
        return [.. localized, .. results.Skip(top)];
    }

    private async Task<(string Name, string Desc)?> FetchGeoNameAsync(int geoId, string language, string ui, CancellationToken token)
    {
        var body = await GetAsync("https://geocoding-api.open-meteo.com/v1/get?" +
            Query(("id", geoId.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("language", language), ("format", "json")), token)
            .ConfigureAwait(false);
        var raw = body.NonEmpty("name");
        if (raw == null) return null;
        var shown = ui == "zh-Hans" ? PlaceRanking.SimplifyChinese(raw) : raw;
        var desc = string.Join(" · ", new[] { body.NonEmpty("admin2"), body.NonEmpty("admin1"), body.NonEmpty("country") }.OfType<string>());
        return (shown, desc);
    }

    /// <summary>Looks up a localized name via Open-Meteo GeoNames (keyless, mainland-direct friendly) by geoId or name+coordinates.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> ResolveNameAsync(int? geoId, double lat, double lon, string name,
        string uiLang, CancellationToken token = default)
    {
        var language = RequestLanguage.OpenMeteo(uiLang);
        try
        {
            if (geoId is > 0)
            {
                var hit = await FetchGeoNameAsync(geoId.Value, language, uiLang, token).ConfigureAwait(false);
                if (hit != null) return new Dictionary<string, string>(StringComparer.Ordinal) { [uiLang] = hit.Value.Name };
            }
            if (string.IsNullOrWhiteSpace(name)) return null;
            var norm = PlaceRanking.Normalize(name);
            var query = ChineseCityAliases.TryGetValue(norm, out var alias) ? alias : name;
            var rows = await QuerySearchAsync(query, language, uiLang, null, isPrimaryLang: true, token).ConfigureAwait(false);
            if (rows.Length == 0 && ScriptLanguage(query) is { } fallback && fallback != language)
            {
                var alt = await QuerySearchAsync(query, fallback, uiLang, null, isPrimaryLang: false, token).ConfigureAwait(false);
                var matched = Closest(alt, lat, lon);
                if (matched?.GeoId is { } foundId)
                {
                    var hit = await FetchGeoNameAsync(foundId, language, uiLang, token).ConfigureAwait(false);
                    if (hit != null) return new Dictionary<string, string>(StringComparer.Ordinal) { [uiLang] = hit.Value.Name };
                }
            }
            if (Closest(rows, lat, lon) is { Name.Length: > 0 } best)
                return new Dictionary<string, string>(StringComparer.Ordinal) { [uiLang] = best.Name };
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
        return null;

        static SearchPlace? Closest(SearchPlace[] list, double lat, double lon)
        {
            SearchPlace? best = null;
            var bestDist = double.MaxValue;
            foreach (var r in list)
            {
                var d = Math.Abs(r.Lat - lat) + Math.Abs(r.Lon - lon);
                if (d < 0.15 && d < bestDist) { best = r; bestDist = d; }
            }
            return best;
        }
    }

    internal static bool IsCrossScript(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return a.Any(ch => ch > 0x024F) != b.Any(ch => ch > 0x024F);
    }

    private static string? ScriptLanguage(string text)
    {
        var hasCjk = false;
        var hasLatin = false;
        foreach (var ch in text)
        {
            if (ch is >= '\u3040' and <= '\u30FF') return "ja";
            if (ch is >= '\uAC00' and <= '\uD7AF') return "ko";
            if (ch is >= '\u4E00' and <= '\u9FFF') hasCjk = true;
            else if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) hasLatin = true;
        }
        return hasCjk ? "zh" : hasLatin ? "en" : null;
    }
}
