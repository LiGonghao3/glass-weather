using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core.Providers;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Geo;

public sealed class PlaceSearch(IWeatherHttp http, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim nominatimGate = new(1);
    private long? lastNominatim;
    private static readonly IReadOnlyDictionary<string, string> SearchHeaders = new Dictionary<string, string>
    {
        ["User-Agent"] = "GlassWeather/0.1 (desktop weather widget)"
    };
    private static readonly Regex NonMainland = new("香港|澳门|澳門|台湾|臺灣|Hong Kong|Macao|Macau|Taiwan",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<JsonElement> GetAsync(string url, CancellationToken token)
    {
        var response = await http.GetAsync(url, token, SearchHeaders).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException($"HTTP {(int)response.Status}");
        return response.Body;
    }

    private static string Description(string name, params string?[] parts) =>
        string.Join(" · ", parts.OfType<string>().Where(part => part.Length > 0 && part != name).Distinct());

    private async Task<IReadOnlyList<SearchPlace>> Nominatim(string q, CancellationToken token)
    {
        await nominatimGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (lastNominatim is { } last)
            {
                var wait = TimeSpan.FromMilliseconds(1100) - time.GetElapsedTime(last);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, time, token).ConfigureAwait(false);
            }
            lastNominatim = time.GetTimestamp();
        }
        finally { nominatimGate.Release(); }

        var json = await GetAsync("https://nominatim.openstreetmap.org/search?" +
            Query(("q", q), ("format", "jsonv2"), ("limit", "8"), ("addressdetails", "1"),
                ("accept-language", "zh-CN,zh,en")), token).ConfigureAwait(false);
        return json.Rows().Where(r => r.Num("lat") != null && r.Num("lon") != null).Select(r =>
        {
            var a = r.Get("address");
            var name = r.NonEmpty("name") ?? (r.Text("display_name") ?? "").Split(',')[0];
            var state = a.NonEmpty("state");
            var city = a.NonEmpty("city");
            return new SearchPlace(name, r.Num("lat")!.Value, r.Num("lon")!.Value,
                Description(name, a.Text("road"), a.NonEmpty("suburb") ?? a.NonEmpty("neighbourhood") ?? a.Text("quarter"),
                    a.NonEmpty("city_district") ?? a.NonEmpty("district") ?? a.Text("county"),
                    city ?? a.NonEmpty("town") ?? a.Text("village"), state, a.Text("country")),
                a.Text("country_code") == "cn" && !NonMainland.IsMatch(state + city) ? "CN" : "OTHER", "OSM");
        }).ToArray();
    }

    private async Task<IReadOnlyList<SearchPlace>> Photon(string q, CancellationToken token)
    {
        var json = await GetAsync("https://photon.komoot.io/api/?" + Query(("q", q), ("limit", "8")), token).ConfigureAwait(false);
        var results = new List<SearchPlace>();
        foreach (var f in json.Get("features").Rows())
        {
            var a = f.Get("properties");
            var coords = f.Get("geometry").Get("coordinates");
            var city = a.NonEmpty("city");
            var state = a.NonEmpty("state");
            var name = a.NonEmpty("name") ?? a.NonEmpty("street") ?? city;
            if (name == null || coords.At(0).Num() is not { } lon || coords.At(1).Num() is not { } lat) continue;
            results.Add(new(name, lat, lon, Description(name, a.Text("street"), a.Text("district"), city, state, a.Text("country")),
                a.Text("countrycode") == "CN" && !NonMainland.IsMatch(state + city) ? "CN" : "OTHER", "OSM"));
        }
        return results;
    }

    internal static async Task<T> Optional<T>(Func<Task<T>> get, T fallback, CancellationToken token)
    {
        try { return await get().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException)
        {
            token.ThrowIfCancellationRequested();
            return fallback;
        }
    }

    public async Task<IReadOnlyList<SearchPlace>> SearchOsmAsync(string q, CancellationToken token)
    {
        var parts = await Task.WhenAll(Optional<IReadOnlyList<SearchPlace>?>(() => Nominatim(q, token)!, null, token),
            Optional<IReadOnlyList<SearchPlace>?>(() => Photon(q, token)!, null, token)).ConfigureAwait(false);
        if (parts[0] is { Count: > 0 } primary) return primary;
        return parts[1] ?? throw new InvalidOperationException("OpenStreetMap 搜索不可用");
    }

    public static IReadOnlyList<SearchPlace> Dedupe(IEnumerable<SearchPlace> entries)
    {
        var result = new List<SearchPlace>();
        foreach (var place in entries)
            if (!result.Any(other => Math.Abs(other.Lat - place.Lat) < 0.003 && Math.Abs(other.Lon - place.Lon) < 0.003))
                result.Add(place);
        return result;
    }
}
