using System.Globalization;
using System.Text.Json;
using static GlassWeather.Core.WeatherCodes;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Providers;

public readonly record struct Coordinates(double Lat, double Lon);
// Kind: a short label of what the place is (大学, 小区, 车站, 行政区 …), shown next to the result; null when unknown
public sealed record SearchPlace(string Name, double Lat, double Lon, string Desc,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Source = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Kind = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string>? Names = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? Aliases = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? OsmId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? GeoId = null);

public sealed record ProviderCoverage(double LatMin, double LatMax, double LonMin, double LonMax)
{
    public bool Contains(Coordinates location) => location.Lat >= LatMin && location.Lat <= LatMax &&
        location.Lon >= LonMin && location.Lon <= LonMax;

    internal double[] Bounds => [LatMin, LatMax, LonMin, LonMax];
}

public sealed record ProviderInfo(string Id, string Label, string Recommend, string CoverageText, string Auth,
    string Homepage, double[][] Bbox, bool Enabled);

public sealed record ForecastHours(IReadOnlyList<JsonElement> Hourly, int TzOffset);
public sealed record WeatherStation(string Id, double Lat, double Lon, double? Elev);
public sealed record AirportStation(string Id, string Name, double Lat, double Lon, double? Elev, double Km);
public sealed record MetarReport(string Station, long T, double? Temp, double? Dewpoint, double? Wind, bool Wet);

internal static class ProviderData
{
    public const long Hour = 3_600_000;
    public const string UserAgent = "GlassWeather/0.2 (desktop weather widget)";
    public static readonly IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string> { ["User-Agent"] = UserAgent };
    public static readonly JsonElement Null = ToJson<object?>(null);
    public static readonly JsonElement[] Empty = [];

    public static string Fixed(double number, int digits) => number.ToString("F" + digits, CultureInfo.InvariantCulture);
    public static string Query(params (string Key, string Value)[] fields) =>
        string.Join("&", fields.Select(f => Uri.EscapeDataString(f.Key) + "=" + Uri.EscapeDataString(f.Value)));

    public static JsonElement Unavailable(string source, string label, string upstream, string reason) =>
        ToJson(new { source, label, upstream, na = true, reason });

    public static JsonElement Failed(string source, string label, string error, string? upstream = null) =>
        upstream == null ? ToJson(new { source, label, error }) : ToJson(new { source, label, upstream, error });

    public static double HaversineKm(Coordinates a, Coordinates b)
    {
        var r = Math.PI / 180;
        var x = Math.Pow(Math.Sin((b.Lat - a.Lat) * r / 2), 2) +
                Math.Cos(a.Lat * r) * Math.Cos(b.Lat * r) * Math.Pow(Math.Sin((b.Lon - a.Lon) * r / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Sqrt(Math.Clamp(x, 0, 1)));
    }

    public static JsonElement[] AggregateDaily(IEnumerable<JsonElement> hourly, int tzOffset) =>
        hourly.Where(h => h.Epoch("t") != null).GroupBy(h => LocalDate(h.Epoch("t")!.Value, tzOffset))
            .Where(g => g.Count() >= 20 && g.Any(h => h.Num("temp") != null)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => ToJson(new
            {
                date = g.Key, max = g.Max(h => h.Num("temp")), min = g.Min(h => h.Num("temp")),
                // daytime median like the Open-Meteo models; the day's worst hour only when daytime hours are missing
                cat = DailyCategory(g, g.Key, tzOffset) ?? g.Select(h => h.Text("cat")).OfType<string>().Where(Categories.ContainsKey)
                    .OrderByDescending(cat => Categories[cat].Severity).FirstOrDefault(),
                pop = g.Max(h => h.Num("pop")), sunrise = (long?)null, sunset = (long?)null, uv = (double?)null
            })).ToArray();

    public static async Task<WeatherResponse> RequestLocal(IWeatherHttp http, string url, string error,
        CancellationToken token, IReadOnlyDictionary<string, string>? headers = null)
    {
        try { return await http.GetAsync(url, token, headers ?? Headers).ConfigureAwait(false); }
        catch (HttpRequestException ex) { throw new InvalidOperationException(error, ex); }
    }
}
