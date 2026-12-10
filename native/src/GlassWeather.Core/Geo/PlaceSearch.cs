using GlassWeather.Core.Text;
using System.Text.Json;
using GlassWeather.Core.Providers;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Geo;

public sealed class PlaceSearch(IWeatherHttp http, TimeProvider? clock = null,
    TimeSpan? timeout = null, TimeSpan? graceWindow = null)
{
    private static readonly TimeSpan DefaultNominatimTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan DefaultPhotonTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultGrace = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromMinutes(5);

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly TimeSpan nominatimTimeout = timeout ?? DefaultNominatimTimeout;
    private readonly TimeSpan photonTimeout = timeout ?? DefaultPhotonTimeout;
    private readonly TimeSpan grace = graceWindow ?? DefaultGrace;
    private readonly SemaphoreSlim nominatimGate = new(1);
    private long? lastNominatim;
    private long? nominatimDownUntil;
    private long? photonDownUntil;
    private long graceCooldownUntil;
    private int slowOsmStreak;
    private static readonly IReadOnlyDictionary<string, string> SearchHeaders = new Dictionary<string, string>
    {
        ["User-Agent"] = "GlassWeather/0.1 (desktop weather widget)"
    };

    private bool Cooling(long? until) => until is { } u && time.GetTimestamp() < u;
    private long NextCooldown() => time.GetTimestamp() + (long)(CooldownDuration.TotalSeconds * time.TimestampFrequency);

    public bool OsmCoolingDown => (Interlocked.Read(ref graceCooldownUntil) is var g && g > 0 && time.GetTimestamp() < g) || OsmHardCoolingDown;
    public bool OsmHardCoolingDown => Cooling(nominatimDownUntil) && Cooling(photonDownUntil);
    public bool NominatimCoolingDown => Cooling(nominatimDownUntil);

    public void RecordOsmGraceTimeout()
    {
        if (Interlocked.Increment(ref slowOsmStreak) >= 2)
            Interlocked.Exchange(ref graceCooldownUntil, NextCooldown());
    }

    public void RecordOsmSuccess()
    {
        Interlocked.Exchange(ref graceCooldownUntil, 0);
        Interlocked.Exchange(ref slowOsmStreak, 0);
    }

    private async Task<JsonElement> GetAsync(string url, TimeSpan reqTimeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(reqTimeout);
        try
        {
            var response = await http.GetAsync(url, cts.Token, SearchHeaders).ConfigureAwait(false);
            if (!response.Ok) throw new InvalidOperationException($"HTTP {(int)response.Status}");
            return response.Body;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("请求超时", ex);
        }
    }

    private static string Description(string name, params string?[] parts) =>
        string.Join(" · ", parts.OfType<string>().Where(part => part.Length > 0 && part != name).Distinct());

    private async Task WaitNominatimGateAsync(CancellationToken token)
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
    }

    private static string? FormatOsmId(JsonElement r)
    {
        var id = r.Get("osm_id").Text();
        if (string.IsNullOrEmpty(id)) return null;
        var prefix = r.Text("osm_type") switch { "relation" => "R", "way" => "W", "node" => "N", _ => null };
        return prefix == null ? null : prefix + id;
    }

    private async Task<IReadOnlyList<SearchPlace>> Nominatim(string q, CancellationToken token)
    {
        await WaitNominatimGateAsync(token).ConfigureAwait(false);
        var ui = Tr.Current.Code;
        var json = await GetAsync("https://nominatim.openstreetmap.org/search?" +
            Query(("q", q), ("format", "jsonv2"), ("limit", "8"), ("addressdetails", "1"), ("namedetails", "1"),
                ("accept-language", RequestLanguage.Accept(ui))), nominatimTimeout, token).ConfigureAwait(false);
        return json.Rows().Where(r => r.Num("lat") != null && r.Num("lon") != null).Select(r =>
        {
            var a = r.Get("address");
            var rawName = r.NonEmpty("name") ?? (r.Text("display_name") ?? "").Split(',')[0];
            var (names, aliases) = PlaceNames.ExtractFromNominatim(r.Get("namedetails"), rawName);
            var name = names.GetValueOrDefault(ui) ?? PlaceNames.CleanSlashName(rawName, ui);
            string? Clean(string? s) => string.IsNullOrEmpty(s) ? null : PlaceNames.CleanSlashName(s, ui);
            var state = Clean(a.NonEmpty("state"));
            var city = Clean(a.NonEmpty("city"));
            return new SearchPlace(name, r.Num("lat")!.Value, r.Num("lon")!.Value,
                Description(name, Clean(a.Text("road")), Clean(a.NonEmpty("suburb") ?? a.NonEmpty("neighbourhood") ?? a.Text("quarter")),
                    Clean(a.NonEmpty("city_district") ?? a.NonEmpty("district") ?? a.Text("county")),
                    city ?? Clean(a.NonEmpty("town") ?? a.Text("village")), state, Clean(a.Text("country"))), "OSM",
                PlaceRanking.OsmKind(r.Text("category"), r.Text("type")),
                names.Count > 0 ? names : null, aliases.Length > 0 ? aliases : null, FormatOsmId(r));
        }).ToArray();
    }

    /// <summary>Looks up multilingual OSM names for an existing search-added location.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> ResolveNamesAsync(double lat, double lon, string name,
        string? osmId, CancellationToken token = default)
    {
        try
        {
            await WaitNominatimGateAsync(token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(osmId))
            {
                var json = await GetAsync("https://nominatim.openstreetmap.org/lookup?" +
                    Query(("osm_ids", osmId), ("format", "jsonv2"), ("namedetails", "1")), nominatimTimeout, token).ConfigureAwait(false);
                var row = json.Rows().FirstOrDefault();
                if (row.ValueKind == JsonValueKind.Object)
                {
                    var (names, _) = PlaceNames.ExtractFromNominatim(row.Get("namedetails"), row.NonEmpty("name"));
                    if (names.Count > 0) return names;
                }
            }
            if (string.IsNullOrWhiteSpace(name)) return null;
            // a second request: Nominatim allows one per second (the lookup above already used this slot)
            if (!string.IsNullOrWhiteSpace(osmId)) await WaitNominatimGateAsync(token).ConfigureAwait(false);
            var search = await GetAsync("https://nominatim.openstreetmap.org/search?" +
                Query(("q", name), ("format", "jsonv2"), ("limit", "5"), ("namedetails", "1")), nominatimTimeout, token).ConfigureAwait(false);
            JsonElement? best = null;
            var bestDist = double.MaxValue;
            foreach (var r in search.Rows())
            {
                if (r.Num("lat") is not { } rLat || r.Num("lon") is not { } rLon) continue;
                var d = Math.Abs(rLat - lat) + Math.Abs(rLon - lon);
                if (d < 0.08 && d < bestDist) { best = r; bestDist = d; }
            }
            if (best is { } hit)
            {
                var (names, _) = PlaceNames.ExtractFromNominatim(hit.Get("namedetails"), hit.NonEmpty("name"));
                if (names.Count > 0) return names;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
        return null;
    }

    private async Task<IReadOnlyList<SearchPlace>> Photon(string q, CancellationToken token)
    {
        var lang = RequestLanguage.Photon(Tr.Current.Code);
        var json = await GetAsync("https://photon.komoot.io/api/?" + Query(("q", q), ("limit", "8")) +
            (lang == null ? "" : "&lang=" + lang), photonTimeout, token).ConfigureAwait(false);
        var results = new List<SearchPlace>();
        var nonLatinQuery = q.Any(ch => ch > 0x024F);
        var idx = 0;
        foreach (var f in json.Get("features").Rows())
        {
            var a = f.Get("properties");
            var coords = f.Get("geometry").Get("coordinates");
            var city = a.NonEmpty("city");
            var state = a.NonEmpty("state");
            var name = a.NonEmpty("name") ?? a.NonEmpty("street") ?? city;
            if (name == null || coords.At(0).Num() is not { } lon || coords.At(1).Num() is not { } lat) continue;
            var osmType = a.NonEmpty("osm_type");
            var osmNum = a.Get("osm_id").Text();
            var osmId = osmType is "R" or "W" or "N" && !string.IsNullOrEmpty(osmNum) ? osmType + osmNum : null;
            var isLatinName = !name.Any(ch => ch > 0x024F);
            // Photon `lang` is always Latin (de/en/fr); only record Names[lang] when Photon actually returned a Latin name.
            var names = lang != null && isLatinName ? new Dictionary<string, string>(StringComparer.Ordinal) { [lang] = name } : null;
            var kind = PlaceRanking.OsmKind(a.Text("osm_key"), a.Text("osm_value"));
            // Photon returns results in relevance order, but translating `name` to a Latin language strips the tag it
            // matched on (e.g. "海淀区" -> "Haidian", "Tokyo" -> "Tokio"); preserve the query as an alias on the top hit
            // so untranslated sub-POIs ("TOKYO-FM", "海淀区永丰产业基地") don't outrank it.
            var topTranslated = idx == 0 && lang != null && isLatinName && (nonLatinQuery
                || (kind is "city" or "admin" or "state" or "country" && !PlaceRanking.Normalize(name).Contains(PlaceRanking.Normalize(q), StringComparison.Ordinal)));
            string[]? aliases = topTranslated ? [q] : null;
            results.Add(new(name, lat, lon, Description(name, a.Text("street"), a.Text("district"), city, state, a.Text("country")), "OSM",
                kind, names, aliases, osmId));
            idx++;
        }
        return results;
    }

    internal static async Task<T> Optional<T>(Func<Task<T>> get, T fallback, CancellationToken token)
    {
        try { return await get().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException
            || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            token.ThrowIfCancellationRequested();
            return fallback;
        }
    }

    // Both OpenStreetMap services, merged. When one answers with results while the other is hung or blocked (e.g.,
    // Photon timing out on some networks), wait only a short grace window for the slower one, then cancel it and cool it
    // down for a few minutes so repeated searches stay snappy.
    public async Task<IReadOnlyList<SearchPlace>> SearchOsmAsync(string q, CancellationToken token)
    {
        var useNom = !Cooling(nominatimDownUntil);
        var usePho = !Cooling(photonDownUntil);
        if (!useNom && !usePho) { useNom = true; usePho = true; }

        using var nomCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var phoCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        var nomTask = useNom ? Optional<IReadOnlyList<SearchPlace>?>(() => Nominatim(q, nomCts.Token)!, null, token) : Task.FromResult<IReadOnlyList<SearchPlace>?>(null);
        var phoTask = usePho ? Optional<IReadOnlyList<SearchPlace>?>(() => Photon(q, phoCts.Token)!, null, token) : Task.FromResult<IReadOnlyList<SearchPlace>?>(null);

        if (useNom && usePho)
        {
            var first = await Task.WhenAny(nomTask, phoTask).ConfigureAwait(false);
            var other = first == nomTask ? phoTask : nomTask;
            var otherCts = first == nomTask ? phoCts : nomCts;
            if (first.Status == TaskStatus.RanToCompletion && first.Result is { Count: > 0 } && !other.IsCompleted)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var finished = await Task.WhenAny(other, Task.Delay(grace, time, delayCts.Token)).ConfigureAwait(false);
                if (finished != other) otherCts.Cancel();
                else delayCts.Cancel();
            }
        }

        var nom = await nomTask.ConfigureAwait(false);
        var pho = await phoTask.ConfigureAwait(false);

        if (useNom) nominatimDownUntil = nom == null ? NextCooldown() : null;
        if (usePho) photonDownUntil = pho == null ? NextCooldown() : null;
        if (nom != null || pho != null) RecordOsmSuccess();

        if (nom == null && pho == null) throw new InvalidOperationException("OpenStreetMap 搜索不可用");
        return [.. nom ?? [], .. pho ?? []];
    }

    public static IReadOnlyList<SearchPlace> Dedupe(IEnumerable<SearchPlace> entries) => PlaceRanking.Dedupe(entries);
}
