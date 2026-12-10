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
    private readonly ProviderRegistry providers;
    private readonly PlaceSearch places;

    public WeatherClient(IWeatherHttp? http = null, TimeProvider? clock = null)
    {
        http ??= new WeatherHttp();
        models = new(http);
        qweather = new(http);
        providers = new(http);
        places = new(http, clock);
    }

    public ProviderInfo[] PublicProviderInfo(JsonElement config = default) => providers.PublicInfo(config);

    private static bool IsProviderError(Exception ex) =>
        ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException or JsonException;

    public Metar Metar => providers.Metar;

    public async Task<WeatherBatch> FetchAsync(Coordinates loc, long now, QWeatherCredentials? credentials = null,
        JsonElement providerConfig = default, int? fallbackOffset = null, bool includeExtras = true,
        bool includeMinutely = true, CancellationToken token = default)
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
        var extrasTask = FinishExtras();
        var localResults = Task.WhenAll(localTasks);
        await Task.WhenAll(forecastTask, extrasTask, localResults).ConfigureAwait(false);

        var sources = new List<JsonElement>(modelResults);
        sources.AddRange(modelNa);
        if (credentials != null) sources.Add(await forecastTask.ConfigureAwait(false));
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

    // Forecasts at a learning airport's position (bias correction): every model, QWeather and the local services
    // except METAR. Failures are left out; this never throws for a provider error.
    public async Task<IReadOnlyList<JsonElement>> FetchStationForecastsAsync(AirportStation station, long now, int tzOffset,
        QWeatherCredentials? credentials, JsonElement providerConfig, CancellationToken token)
    {
        var loc = new Coordinates(station.Lat, station.Lon);
        var jobs = new List<Task<IReadOnlyList<JsonElement>>>
        {
            Quiet(async () => await models.FetchModelsAsync(OpenMeteo.Select(loc).Keys, loc, now, token, station.Elev).ConfigureAwait(false))
        };
        if (credentials != null)
            jobs.Add(Quiet(async () => [await qweather.FetchForecastAsync(credentials, loc, tzOffset, now, token).ConfigureAwait(false)]));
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
        using var oCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var q = credentials == null ? Task.FromResult<IReadOnlyList<SearchPlace>>([])
            : PlaceSearch.Optional(() => qweather.SearchAsync(credentials, query, qCts.Token), [], token);
        var o = PlaceSearch.Optional(() => places.SearchOsmAsync(query, oCts.Token), [], token);
        if (credentials != null)
        {
            var first = await Task.WhenAny(q, o).ConfigureAwait(false);
            var other = first == q ? o : q;
            var otherCts = first == q ? oCts : qCts;
            if (first.Result.Count > 0 && !other.IsCompleted)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var done = await Task.WhenAny(other, Task.Delay(TimeSpan.FromMilliseconds(1500), delayCts.Token)).ConfigureAwait(false);
                if (done != other) otherCts.Cancel();
                else delayCts.Cancel();
            }
        }
        var results = await Task.WhenAll(q, o).ConfigureAwait(false);
        // rank by how well each name matches the query (PlaceRanking), then drop the same place found twice
        IEnumerable<SearchPlace> list = PlaceRanking.Dedupe(PlaceRanking.Rank(query,
            results[0].Select(p => p with { Source = "和风" }).Concat(results[1])));
        if (!list.Any()) list = PlaceRanking.Rank(query, (await PlaceSearch.Optional(() => models.SearchAsync(query, token), [], token)
            .ConfigureAwait(false)).Select(p => p with { Source = "Open-Meteo" }));
        var firstResults = list.Take(12).ToArray();
        if (firstResults.Length == 0 && credentials == null && results[1].Count == 0)
            throw new InvalidOperationException("搜索服务暂时连不上，请检查网络，或直接输入经纬度");
        return firstResults;
    }

    public Task<IReadOnlyDictionary<string, string>?> ResolvePlaceNamesAsync(double lat, double lon, string name,
        string? osmId, CancellationToken token = default) =>
        places.ResolveNamesAsync(lat, lon, name, osmId, token);

    public Task<string> TestQWeatherAsync(QWeatherCredentials credentials, CancellationToken token = default) =>
        qweather.TestAsync(credentials, token);
}
