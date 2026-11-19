using System.Text.Json;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core;

public sealed record WeatherBatch(IReadOnlyList<JsonElement> Sources, int TzOffset, double? Elevation,
    JsonElement Air, JsonElement Minutely, IReadOnlyList<string> Errors);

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

    public async Task<WeatherBatch> FetchAsync(Coordinates loc, string region, long now, QWeatherCredentials? credentials = null,
        JsonElement providerConfig = default, int? fallbackOffset = null, bool includeExtras = true, CancellationToken token = default)
    {
        var (keys, modelNa) = OpenMeteo.Select(loc, region);
        var (local, localNa) = providers.Select(loc, providerConfig);
        var localTasks = local.Select(p => Wrap(p.Id, p.Label, p.Id, () => p.Fetch(loc, now, token), token)).ToArray();
        var modelTask = FetchModels();
        var airTask = credentials != null && includeExtras
            ? Extra(() => qweather.FetchAirAsync(credentials, loc, region, token), "和风空气质量")
            : Task.FromResult((Null, (string?)null));
        var minuteTask = credentials != null && includeExtras && region == "CN"
            ? Extra(() => qweather.FetchMinutelyAsync(credentials, loc, now, token), "和风分钟降水")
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
        var (air, minutely, errors) = await extrasTask.ConfigureAwait(false);
        return new(sources, (int)tzOffset, elevation, air, minutely, errors);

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

        async Task<(JsonElement, JsonElement, string[])> FinishExtras()
        {
            var (air, airError) = await airTask.ConfigureAwait(false);
            if (includeExtras && !air.HasValue())
            {
                air = await PlaceSearch.Optional(() => models.FetchAirAsync(loc, token), Null, token).ConfigureAwait(false);
                if (air.HasValue()) air = air.With(("category", WeatherCodes.AqiCategory(air.Num("aqi"))));
            }
            var (minutely, minuteError) = await minuteTask.ConfigureAwait(false);
            return (air, minutely, new[] { airError, minuteError }.OfType<string>().ToArray());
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
        var q = credentials == null ? Task.FromResult<IReadOnlyList<SearchPlace>>([])
            : PlaceSearch.Optional(() => qweather.SearchAsync(credentials, query, token), [], token);
        var o = PlaceSearch.Optional(() => places.SearchOsmAsync(query, token), [], token);
        var results = await Task.WhenAll(q, o).ConfigureAwait(false);
        IEnumerable<SearchPlace> list = PlaceSearch.Dedupe(results[0].Select(p => p with { Source = "和风" }).Concat(results[1]));
        if (!list.Any()) list = (await PlaceSearch.Optional(() => models.SearchAsync(query, token), [], token)
            .ConfigureAwait(false)).Select(p => p with { Source = "Open-Meteo" });
        var first = list.Take(12).ToArray();
        if (first.Length == 0 && credentials == null && results[1].Count == 0)
            throw new InvalidOperationException("搜索服务暂时连不上，请检查网络，或直接输入经纬度");
        return first;
    }

    public Task<string> TestQWeatherAsync(QWeatherCredentials credentials, CancellationToken token = default) =>
        qweather.TestAsync(credentials, token);
}
