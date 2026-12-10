using System.Text.Json;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core;

// MinutelyRequested / MinutelyFailed: whether minutely precipitation was asked for and the request failed
// (the service remembers locations without minutely data, service.js minutely-na.json)
public sealed record WeatherBatch(IReadOnlyList<JsonElement> Sources, int TzOffset, double? Elevation,
    JsonElement Air, JsonElement Minutely, IReadOnlyList<string> Errors, bool MinutelyRequested = false, bool MinutelyFailed = false);

public sealed class WeatherClient
{
    private readonly OpenMeteo models;
    private readonly QWeather qweather;
    private readonly OpenWeatherMap owm;
    private readonly Tomorrow tomorrow;
    private readonly WeatherApi weatherApi;
    private readonly ProviderRegistry providers;
    private readonly PlaceSearch places;
    private readonly TimeSpan headStart;
    private readonly TimeSpan osmGrace;

    public WeatherClient(IWeatherHttp? http = null, TimeProvider? clock = null)
        : this(http, clock, null, null, null) { }

    internal WeatherClient(IWeatherHttp? http, TimeProvider? clock, PlaceSearch? placeSearch,
        TimeSpan? osmHeadStart = null, TimeSpan? osmGrace = null)
    {
        http ??= new WeatherHttp();
        models = new(http);
        qweather = new(http);
        owm = new(http);
        tomorrow = new(http);
        weatherApi = new(http);
        providers = new(http);
        places = placeSearch ?? new(http, clock);
        headStart = osmHeadStart ?? TimeSpan.FromMilliseconds(350);
        this.osmGrace = osmGrace ?? TimeSpan.FromMilliseconds(1800);
    }

    public ProviderInfo[] PublicProviderInfo(JsonElement config = default) => providers.PublicInfo(config);

    private static bool IsProviderError(Exception ex) =>
        ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException or JsonException;

    public Metar Metar => providers.Metar;

    public async Task<WeatherBatch> FetchAsync(Coordinates loc, long now, QWeatherCredentials? credentials = null,
        JsonElement providerConfig = default, int? fallbackOffset = null, bool includeExtras = true,
        bool includeMinutely = true, CancellationToken token = default, ApiKeys? apiKeys = null)
    {
        var (keys, modelNa) = OpenMeteo.Select(loc);
        var (local, localNa) = providers.Select(loc, providerConfig);
        var localTasks = local.Select(p => Wrap(p.Id, p.Label, p.Id, () => p.Fetch(loc, now, token), token)).ToArray();
        var modelTask = FetchModels();
        var airTask = credentials != null && includeExtras
            ? Extra(() => qweather.FetchAirAsync(credentials, loc, token), "和风空气质量")
            : Task.FromResult((Null, (string?)null));
        var minutelyRequested = credentials != null && includeExtras && includeMinutely;
        var minuteTask = minutelyRequested
            ? Extra(() => qweather.FetchMinutelyAsync(credentials!, loc, now, token), "和风分钟降水")
            : Task.FromResult((Null, (string?)null));

        var modelResults = await modelTask.ConfigureAwait(false);
        var tzOffset = modelResults.Select(s => s.Num("tzOffset")).OfType<double>().FirstOrDefault(fallbackOffset ?? 28_800);
        var elevation = modelResults.Select(s => s.Num("elevation")).OfType<double>().Select(n => (double?)n).FirstOrDefault();
        var forecastTask = credentials == null ? Task.FromResult(Null)
            : Wrap("qw", QWeather.Label, null, () => qweather.FetchForecastAsync(credentials, loc, (int)tzOffset, now, token), token);
        var apiResults = Task.WhenAll(ApiForecasts(apiKeys, loc, (int)tzOffset, now, token));
        var extrasTask = FinishExtras();
        var localResults = Task.WhenAll(localTasks);
        await Task.WhenAll(forecastTask, apiResults, extrasTask, localResults).ConfigureAwait(false);

        var sources = new List<JsonElement>(modelResults);
        sources.AddRange(modelNa);
        if (credentials != null) sources.Add(await forecastTask.ConfigureAwait(false));
        sources.AddRange(await apiResults.ConfigureAwait(false));
        sources.AddRange(await localResults.ConfigureAwait(false));
        sources.AddRange(localNa);
        var (air, minutely, errors, minutelyFailed) = await extrasTask.ConfigureAwait(false);
        return new(sources, (int)tzOffset, elevation, air, minutely, errors, minutelyRequested, minutelyFailed);

        async Task<IReadOnlyList<JsonElement>> FetchModels()
        {
            try { return await models.FetchModelsAsync(keys, loc, now, token).ConfigureAwait(false); }
            catch (Exception ex) when (IsProviderError(ex))
            {
                token.ThrowIfCancellationRequested();
                return keys.Select(key => Failed(key, OpenMeteo.Model(key).Label, ex.Message)).ToArray();
            }
        }

        async Task<(JsonElement, string?)> Extra(Func<Task<JsonElement>> fetch, string label)
        {
            try { return (await fetch().ConfigureAwait(false), null); }
            catch (Exception ex) when (IsProviderError(ex))
            {
                token.ThrowIfCancellationRequested();
                return (Null, label + ": " + ex.Message);
            }
        }

        async Task<(JsonElement, JsonElement, string[], bool)> FinishExtras()
        {
            var (air, airError) = await airTask.ConfigureAwait(false);
            if (includeExtras && !air.HasValue())
            {
                air = await PlaceSearch.Optional(() => models.FetchAirAsync(loc, token), Null, token).ConfigureAwait(false);
                if (air.HasValue()) air = air.With(("category", WeatherCodes.AqiCategory(air.Num("aqi"))));
            }
            var (minutely, minuteError) = await minuteTask.ConfigureAwait(false);
            return (air, minutely, new[] { airError, minuteError }.OfType<string>().ToArray(), minuteError != null);
        }
    }

    // The other API platforms, one model-like vote each (service.js apiForecasts). The caller leaves Tomorrow.io's key out
    // while its last answer is younger than Tomorrow.MinIntervalMinutes (free quota).
    private Task<JsonElement>[] ApiForecasts(ApiKeys? keys, Coordinates loc, int tzOffset, long now, CancellationToken token)
    {
        var jobs = new List<Task<JsonElement>>();
        if (keys?.OpenWeatherMap is { } o)
            jobs.Add(Wrap("owm", OpenWeatherMap.Label, "owm", () => owm.FetchForecastAsync(o, loc, tzOffset, token), token));
        if (keys?.WeatherApi is { } w)
            jobs.Add(Wrap("wapi", WeatherApi.Label, "wapi", () => weatherApi.FetchForecastAsync(w, loc, token), token));
        if (keys?.Tomorrow is { } t)
            jobs.Add(Wrap("tio", Tomorrow.Label, "tio", () => tomorrow.FetchForecastAsync(t, loc, tzOffset, now, token), token));
        return jobs.ToArray();
    }

    public Task<string> TestApiKeyAsync(string id, string key, long now, CancellationToken token = default) => id switch
    {
        "owm" => owm.TestAsync(key, token),
        "tio" => tomorrow.TestAsync(key, now, token),
        "wapi" => weatherApi.TestAsync(key, token),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    // Forecasts at a learning airport's position (bias correction): every model, QWeather, OpenWeatherMap, WeatherAPI.com
    // and the local services except METAR (Tomorrow.io's hourly quota is kept for the locations). Failures are left out;
    // this never throws for a provider error.
    public async Task<IReadOnlyList<JsonElement>> FetchStationForecastsAsync(AirportStation station, long now, int tzOffset,
        QWeatherCredentials? credentials, JsonElement providerConfig, CancellationToken token, ApiKeys? apiKeys = null)
    {
        var loc = new Coordinates(station.Lat, station.Lon);
        var jobs = new List<Task<IReadOnlyList<JsonElement>>>
        {
            Quiet(async () => await models.FetchModelsAsync(OpenMeteo.Select(loc).Keys, loc, now, token, station.Elev).ConfigureAwait(false))
        };
        if (credentials != null)
            jobs.Add(Quiet(async () => [await qweather.FetchForecastAsync(credentials, loc, tzOffset, now, token).ConfigureAwait(false)]));
        if (apiKeys?.OpenWeatherMap is { } o)
            jobs.Add(Quiet(async () => [await owm.FetchForecastAsync(o, loc, tzOffset, token).ConfigureAwait(false)]));
        if (apiKeys?.WeatherApi is { } w)
            jobs.Add(Quiet(async () => [await weatherApi.FetchForecastAsync(w, loc, token).ConfigureAwait(false)]));
        foreach (var p in providers.Select(loc, providerConfig).Use.Where(p => p.Id != "metar"))
            jobs.Add(Quiet(async () => [await p.Fetch(loc, now, token).ConfigureAwait(false)]));
        return (await Task.WhenAll(jobs).ConfigureAwait(false)).SelectMany(r => r).ToArray();

        async Task<IReadOnlyList<JsonElement>> Quiet(Func<Task<IReadOnlyList<JsonElement>>> fetch)
        {
            try { return await fetch().ConfigureAwait(false); }
            catch (Exception ex) when (IsProviderError(ex))
            {
                token.ThrowIfCancellationRequested();
                return [];
            }
        }
    }

    private static async Task<JsonElement> Wrap(string id, string label, string? upstream, Func<Task<JsonElement>> fetch, CancellationToken token)
    {
        try { return await fetch().ConfigureAwait(false); }
        catch (Exception ex) when (IsProviderError(ex))
        {
            token.ThrowIfCancellationRequested();
            return Failed(id, label, ex.Message, upstream);
        }
    }

    public async Task<IReadOnlyList<SearchPlace>> SearchAsync(string query, QWeatherCredentials? credentials = null,
        CancellationToken token = default)
    {
        using var qCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var osmCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        var qTask = credentials == null
            ? Task.FromResult((Ok: false, Places: (IReadOnlyList<SearchPlace>)[]))
            : RunOptional(() => qweather.SearchAsync(credentials, query, qCts.Token), token);
        var osmActive = !places.OsmCoolingDown;
        var osmTask = !osmActive
            ? Task.FromResult((Ok: false, Places: (IReadOnlyList<SearchPlace>)[]))
            : RunOptional(() => places.SearchOsmAsync(query, osmCts.Token), token);

        if (osmActive && !osmTask.IsCompleted)
        {
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            await Task.WhenAny(osmTask, Task.Delay(headStart, headCts.Token)).ConfigureAwait(false);
            headCts.Cancel();
        }

        Task<(bool Ok, IReadOnlyList<SearchPlace> Places)>? omTask = null;
        if (osmActive && !places.NominatimCoolingDown && osmTask.IsCompleted && osmTask.Result.Places.Count > 0)
        {
            places.RecordOsmSuccess();
            if (credentials != null && !qTask.IsCompleted)
            {
                using var qWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (await Task.WhenAny(qTask, Task.Delay(TimeSpan.FromMilliseconds(1500), qWaitCts.Token)).ConfigureAwait(false) != qTask)
                    qCts.Cancel();
                else qWaitCts.Cancel();
            }
        }
        else
        {
            omTask = RunOptional(() => models.SearchAsync(query, token), token);
            await Task.WhenAll(qTask, omTask).ConfigureAwait(false);
            if (osmActive && !osmTask.IsCompleted)
            {
                if (qTask.Result.Places.Count > 0 || omTask.Result.Places.Count > 0)
                {
                    using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    if (await Task.WhenAny(osmTask, Task.Delay(osmGrace, graceCts.Token)).ConfigureAwait(false) != osmTask)
                    {
                        osmCts.Cancel();
                        places.RecordOsmGraceTimeout();
                    }
                    else
                    {
                        graceCts.Cancel();
                        if (osmTask.Result.Ok) places.RecordOsmSuccess();
                    }
                }
            }
        }

        var qRes = await qTask.ConfigureAwait(false);
        var oRes = await osmTask.ConfigureAwait(false);
        var omRes = omTask == null ? (Ok: false, Places: (IReadOnlyList<SearchPlace>)[]) : await omTask.ConfigureAwait(false);

        // If OSM was skipped only due to soft city-search grace cooldown, still try it once when QWeather & Open-Meteo found nothing (POIs).
        if (!osmActive && qRes.Places.Count == 0 && omRes.Places.Count == 0 && !places.OsmHardCoolingDown)
        {
            oRes = await RunOptional(() => places.SearchOsmAsync(query, token), token).ConfigureAwait(false);
            if (oRes.Ok) places.RecordOsmSuccess();
        }

        var anyOk = qRes.Ok || oRes.Ok || omRes.Ok;

        // Rank by how well each name matches the query (PlaceRanking). When OSM has no multilingual Nominatim result
        // (e.g. Nominatim blocked/cooling and only Photon answered), merge Open-Meteo's localized results too.
        if (qRes.Places.Count > 0 || oRes.Places.Count > 0)
        {
            var candidates = qRes.Places.Select(p => p with { Source = "和风" }).Concat(oRes.Places);
            if (omRes.Places.Count > 0 && !oRes.Places.Any(p => p.Names is { Count: > 1 }))
                candidates = candidates.Concat(omRes.Places.Select(p => p with { Source = "Open-Meteo" }));
            var primary = PlaceRanking.Dedupe(PlaceRanking.Rank(query, candidates));
            if (primary.Count > 0) return primary.Take(12).ToArray();
        }
        if (omRes.Places.Count > 0)
            return PlaceRanking.Rank(query, omRes.Places.Select(p => p with { Source = "Open-Meteo" })).Take(12).ToArray();
        if (!anyOk) throw new InvalidOperationException("搜索服务暂时连不上，请检查网络，或直接输入经纬度");
        return [];

        static async Task<(bool Ok, IReadOnlyList<SearchPlace> Places)> RunOptional(
            Func<Task<IReadOnlyList<SearchPlace>>> fetch, CancellationToken outer)
        {
            try { return (true, await fetch().ConfigureAwait(false)); }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException
                || (ex is OperationCanceledException && !outer.IsCancellationRequested))
            {
                outer.ThrowIfCancellationRequested();
                return (false, []);
            }
        }
    }

    public async Task<IReadOnlyDictionary<string, string>?> ResolvePlaceNamesAsync(double lat, double lon, string name,
        string? osmId, int? geoId = null, string? targetLang = null, CancellationToken token = default)
    {
        var lang = targetLang ?? GlassWeather.Core.Text.Tr.Current.Code;
        Dictionary<string, string>? merged = null;
        if (!places.OsmHardCoolingDown)
        {
            var osm = await places.ResolveNamesAsync(lat, lon, name, osmId, token).ConfigureAwait(false);
            if (osm is { Count: > 0 }) merged = new Dictionary<string, string>(osm, StringComparer.Ordinal);
        }
        if (merged == null || !merged.ContainsKey(lang))
        {
            var om = await models.ResolveNameAsync(geoId, lat, lon, name, lang, token).ConfigureAwait(false);
            if (om is { Count: > 0 })
            {
                merged ??= new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in om)
                    if (!merged.ContainsKey(k) && v.Length > 0) merged[k] = v;
            }
        }
        return merged;
    }

    public Task<string> TestQWeatherAsync(QWeatherCredentials credentials, CancellationToken token = default) =>
        qweather.TestAsync(credentials, token);
}
