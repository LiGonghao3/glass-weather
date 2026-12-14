using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed class Metar(IWeatherHttp http)
{
    public const string Label = "机场实况（METAR）";
    public const int MaxKm = 60;
    private const string Api = "https://aviationweather.gov/api/data";
    private const long StationTtl = 7 * 24 * Hour;
    private readonly ConcurrentDictionary<string, (long At, IReadOnlyList<AirportStation> List)> stations = new();

    public static double? RelativeHumidity(double? temperature, double? dewpoint)
    {
        static double Es(double t) => Math.Exp(17.625 * t / (243.04 + t));
        return temperature is { } t && dewpoint is { } td ? Math.Clamp(100 * Es(td) / Es(t), 0, 100) : null;
    }

    public static string? ToCategory(string? weather, string? cover)
    {
        var groups = Regex.Split(weather ?? "", @"\s+")
            .Where(g => g.Length != 0 && !g.StartsWith("VC", StringComparison.Ordinal) && !g.StartsWith("RE", StringComparison.Ordinal))
            .ToArray();
        string? Find(string pattern) => groups.FirstOrDefault(g => Regex.IsMatch(g, pattern));
        if (Find("TS|FC") != null) return "thunder";
        if (Find("FZ(RA|DZ)") != null) return "freezing";
        if (Find("SN|SG") is { } snow)
            return Find("RA|DZ") != null ? "sleet" : snow[0] == '+' ? "heavySnow" : snow[0] == '-' ? "lightSnow" : "snow";
        if (Find("PL|GR|GS") != null) return "sleet";
        if (Find("SHRA|SH$") is { } shower) return shower[0] == '+' ? "heavyRain" : "shower";
        if (Find("RA") is { } rain) return rain[0] == '+' ? "heavyRain" : rain[0] == '-' ? "lightRain" : "rain";
        if (Find("DZ") != null) return "drizzle";
        if (Find("FG|BR") != null) return "fog";
        if (Find("HZ|FU") != null) return "haze";
        if (Find("DU|SA|DS|SS|PO|VA") != null) return "dust";
        return cover?.ToUpperInvariant() switch
        {
            "OVC" or "OVX" or "VV" => "overcast", "BKN" or "SCT" => "partly", "FEW" => "few",
            "CAVOK" or "SKC" or "CLR" or "NSC" or "NCD" => "clear", _ => null
        };
    }

    // metar.js metarWet: did this report have precipitation at the station? (docs/backtest-3.md section 2) Wet when the
    // present weather has DZ RA SN SG PL GR GS UP with any intensity and SH/TS/FZ descriptor, when a recent-weather
    // group RE.. had precipitation, or when the hourly amount `precip` is above 0 (a trace counts). Not wet: VC..,
    // TS alone, BLSN/DRSN, IC, and anything in the trend (TEMPO/BECMG/NOSIG) or remarks.
    private static readonly Regex PrecipGroup = new("^[+-]?(SH|TS|FZ)?(DZ|RA|SN|SG|PL|GR|GS|UP)+$", RegexOptions.CultureInvariant);
    private static readonly Regex RecentGroup = new("^RE(SH|TS|FZ)?(DZ|RA|SN|SG|PL|GR|GS|UP)+$", RegexOptions.CultureInvariant);
    private static readonly Regex TrendOrRemarks = new(@"\s(?:TEMPO|BECMG|NOSIG|RMK)\b", RegexOptions.CultureInvariant);

    public static bool Wet(JsonElement report)
    {
        if (report.ValueKind != JsonValueKind.Object) return false;
        if (Regex.Split(report.Text("wxString") ?? "", @"\s+").Any(g => g.Length != 0 && PrecipGroup.IsMatch(g))) return true;
        var body = TrendOrRemarks.Split(report.Text("rawOb") ?? "")[0];
        if (Regex.Split(body, @"\s+").Any(g => g.Length != 0 && RecentGroup.IsMatch(g))) return true;
        return report.Num("precip") is > 0;
    }

    // metar.js metarToDetail: FC tornado, GR hail (with TS: thunder with hail), VA volcanic ash, FU smoke (not under HZ),
    // SQ squall
    public static string? ToDetail(string? weather)
    {
        var groups = Regex.Split(weather ?? "", @"\s+")
            .Where(g => g.Length != 0 && !g.StartsWith("VC", StringComparison.Ordinal) && !g.StartsWith("RE", StringComparison.Ordinal))
            .ToArray();
        bool Has(string pattern) => groups.Any(g => Regex.IsMatch(g, pattern));
        if (Has("FC")) return "tornado";
        if (Has("GR")) return Has("TS") ? "thunderHail" : "hail";
        if (Has("VA")) return "volcanicAsh";
        if (Has("FU") && !Has("HZ")) return "smoke";
        return Has("SQ") ? "squall" : null;
    }

    public static JsonElement Parse(JsonElement report, long now)
    {
        var time = report.Num("obsTime") is { } seconds ? (long)(seconds * 1000) : ParseTime(report.Text("reportTime"));
        if (report.Num("temp") is not { } temp || time == null || now - time > 3 * Hour) return Null;
        var kt = report.Num("wspd");
        var dewpoint = report.Num("dewp");
        return ToJson(new
        {
            time, temp, dewpoint, feels = (double?)null, humidity = RelativeHumidity(temp, dewpoint), wind = kt * 1.852,
            windDeg = kt is not (null or 0) ? report.Num("wdir") : null, gust = report.Num("wgst") * 1.852,
            pressure = report.Num("slp") ?? report.Num("altim"), precip = (double?)null,
            cat = ToCategory(report.Text("wxString"), report.Text("cover")), detail = ToDetail(report.Text("wxString")),
            isDay = (bool?)null
        });
    }

    private async Task<JsonElement[]> GetAsync(string path, CancellationToken token)
    {
        var response = await RequestLocal(http, Api + path, "机场气象数据暂时无法连接", token).ConfigureAwait(false);
        if (response.Status == HttpStatusCode.NoContent) return [];
        if (!response.Ok) throw new InvalidOperationException($"机场气象数据返回 HTTP {(int)response.Status}");
        return response.Body.Rows().ToArray();
    }

    // METAR-reporting airports within maxKm, nearest first. The default (60 km, 3) keeps the original cache key.
    public async Task<IReadOnlyList<AirportStation>> NearbyStationsAsync(Coordinates loc, long now, CancellationToken token,
        double maxKm = MaxKm, int limit = 3)
    {
        var baseKey = $"{Fixed(loc.Lat, 2)},{Fixed(loc.Lon, 2)}";
        var key = maxKm == MaxKm && limit == 3 ? baseKey
            : $"{baseKey}|{maxKm.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{limit}";
        if (stations.TryGetValue(key, out var hit) && now - hit.At < StationTtl) return hit.List;
        var dLat = maxKm / 111.0;
        var dLon = maxKm / (111 * Math.Max(0.2, Math.Cos(loc.Lat * Math.PI / 180)));
        var bbox = string.Join(",", new[] { loc.Lat - dLat, loc.Lon - dLon, loc.Lat + dLat, loc.Lon + dLon }
            .Select(v => Fixed(v, 3)));
        var rows = await GetAsync("/stationinfo?bbox=" + bbox + "&format=json", token).ConfigureAwait(false);
        var list = rows.Where(s => s.Get("siteType").Rows().Any(t => t.Text() == "METAR") &&
                Regex.IsMatch(s.Text("icaoId") ?? "", "^[A-Z0-9]{4}$") && s.Num("lat") != null)
            .Select(s =>
            {
                var id = s.Text("icaoId")!;
                var lat = s.Num("lat")!.Value;
                var lon = s.Num("lon") ?? 0;
                return new AirportStation(id, s.NonEmpty("site") ?? id, lat, lon, s.Num("elev"), HaversineKm(loc, new(lat, lon)));
            }).Where(s => s.Km <= maxKm).OrderBy(s => s.Km).Take(limit).ToArray();
        stations[key] = (now, list);
        return list;
    }

    // Hourly METAR reports for the learning store. `now` is each report's own time, so the 3-hour freshness
    // check in Parse() only drops malformed/undated rows, not the history. Every dated report is kept (routine and
    // special), with Wet for the precipitation calibration; Temp/Dewpoint/Wind are null without a temperature.
    public async Task<IReadOnlyList<MetarReport>> HistoryAsync(IReadOnlyList<string> ids, int hours, CancellationToken token)
    {
        if (ids.Count == 0) return [];
        var rows = await GetAsync($"/metar?ids={string.Join(",", ids)}&format=json&hours={hours}", token).ConfigureAwait(false);
        var list = new List<MetarReport>();
        foreach (var m in rows)
        {
            var reportTime = m.Num("obsTime") is { } seconds ? (long)(seconds * 1000) : ParseTime(m.Text("reportTime"));
            if (reportTime is not { } rt || m.NonEmpty("icaoId") is not { } station) continue;
            var c = Parse(m, rt);
            list.Add(new(station, rt, c.Num("temp"), c.Num("dewpoint"), c.Num("wind"), Wet(m)));
        }
        return list;
    }

    public async Task<JsonElement> FetchAsync(Coordinates loc, long now, CancellationToken token)
    {
        var nearby = await NearbyStationsAsync(loc, now, token).ConfigureAwait(false);
        if (nearby.Count == 0) return Unavailable("metar", Label, "metar", $"{MaxKm} km 内没有发布报文的机场");
        var reports = await GetAsync("/metar?ids=" + string.Join(",", nearby.Select(s => s.Id)) + "&format=json", token)
            .ConfigureAwait(false);
        foreach (var station in nearby)
        {
            var current = Parse(reports.FirstOrDefault(r => r.Text("icaoId") == station.Id), now);
            if (!current.HasValue()) continue;
            return ToJson(new
            {
                source = "metar", label = Label, upstream = "metar", observed = true, current, hourly = Empty, daily = Empty,
                obs = new { station = station.Id, name = station.Name, distKm = station.Km, elev = station.Elev }
            });
        }
        throw new InvalidOperationException("附近机场最近 3 小时没有报文");
    }
}
