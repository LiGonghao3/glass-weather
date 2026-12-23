using System.Text.Json;
using GlassWeather.Core.Alerts;
using GlassWeather.Core.Fusion;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core;

public sealed record WeatherLocation(string Id, string Name, double Lat, double Lon,
    string? Kind = null, bool CustomName = false,
    IReadOnlyDictionary<string, string>? Names = null, string? OsmId = null, int? GeoId = null)
{
    public Coordinates Coordinates => new(Lat, Lon);
    public string DisplayName(string? lang = null) => Geo.PlaceNames.Display(this, lang);
}

public sealed record WeatherPreferences(IReadOnlyList<WeatherLocation> Locations, string? HomeId = null,
    double RefreshMinutes = 15, JsonElement Providers = default, JsonElement Weights = default);

public sealed record WeatherLocationState(WeatherLocation Location, bool IsHome, JsonElement Result, bool Loading);

public sealed class WeatherService : IDisposable
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long MaxFallbackAge = 360 * Minute;
    private const long MinutelyNaKeep = 30 * 24 * Hour;    // a location without minutely data is not asked again for 30 days
    private const long MinutelyErrorKeep = 24 * Hour;      // after an error, wait a day (an outage must not lock it out a month)
    internal const long BiasDirLimit = 20L * 1024 * 1024;  // bias store over 20 MB: drop least recently used stations ...
    internal const long BiasDirTarget = 15L * 1024 * 1024; // ... until it is under 15 MB
    private readonly object gate = new();
    private readonly SemaphoreSlim saveGate = new(1);
    private readonly Dictionary<string, JsonElement> results;
    private readonly Dictionary<string, Dictionary<string, RawSource>> raw;
    private readonly HashSet<string> inflight = [];
    private readonly Func<WeatherPreferences> getConfig;
    private readonly Func<QWeatherCredentials?> getCredentials;
    private readonly Func<ApiKeys> getApiKeys;
    private readonly WeatherClient client;
    private readonly WeatherFusion fusion;
    private readonly TimeProvider time;
    private readonly NativeLog log;
    private readonly ITimer timer;
    private readonly string cachePath;
    private readonly string rawPath;
    private readonly string minutelyNaPath;
    private readonly Dictionary<string, long> minutelyNa;   // "<lat>,<lon>" -> do not ask before (ms)
    private readonly BiasCorrection? bias;
    private readonly PopCalibration? pop;
    private readonly string biasDir;
    private readonly Dictionary<string, BiasState> biasStates = [];
    private readonly SemaphoreSlim biasGate = new(1);      // one bias step at a time: locations may share an airport
    private readonly AlertService? alerts;
    private bool started;
    private bool disposed;

    private sealed record RawSource(JsonElement Data, long At, double Lat, double Lon);

    public WeatherService(string profile, Func<WeatherPreferences> getConfig, Func<QWeatherCredentials?> getCredentials,
        WeatherClient? client = null, FusionPriors? priors = null, TimeProvider? time = null, AlertService? alerts = null,
        Func<ApiKeys>? getApiKeys = null)
    {
        this.getConfig = getConfig;
        this.getCredentials = getCredentials;
        this.getApiKeys = getApiKeys ?? (() => ApiKeys.None);
        this.time = time ?? TimeProvider.System;
        // warnings come from the network like everything else; a test that brings its own client brings its own alerts too
        this.alerts = alerts ?? (client == null ? new AlertService(time: this.time) : null);
        this.client = client ?? new(clock: this.time);
        log = new NativeLog(profile, this.time);
        priors ??= FusionPriors.LoadDefault();
        fusion = new(priors);
        bias = priors.Bias == null ? null : new BiasCorrection(priors);
        pop = bias == null || priors.PopCal == null ? null : new PopCalibration(priors.PopCal, bias);
        cachePath = Path.Combine(profile, "weather-cache.json");
        rawPath = Path.Combine(profile, "sources-cache.json");
        minutelyNaPath = Path.Combine(profile, "minutely-na.json");
        biasDir = Path.Combine(profile, "bias");
        results = LoadCache<Dictionary<string, JsonElement>>(cachePath) ?? new();
        raw = LoadCache<Dictionary<string, Dictionary<string, RawSource>>>(rawPath) ?? new();
        minutelyNa = LoadCache<Dictionary<string, long>>(minutelyNaPath) ?? new();
        foreach (var key in minutelyNa.Where(m => m.Value <= Now).Select(m => m.Key).ToArray()) minutelyNa.Remove(key);
        foreach (var (id, result) in results)
            if (result.Get("sources").Rows().Any(source => source.Get("status").ValueKind == JsonValueKind.Undefined))
                results[id] = result.With(("updatedAt", 0));
        timer = this.time.CreateTimer(static state => { _ = ((WeatherService)state!).RunScheduledAsync(); },
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? Updated;
    public event Action<Exception>? CacheWriteFailed;

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    private static T? LoadCache<T>(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), WeatherJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static string? HomeId(WeatherPreferences config) => config.Locations.Any(l => l.Id == config.HomeId)
        ? config.HomeId : config.Locations.FirstOrDefault()?.Id;

    public IReadOnlyList<WeatherLocationState> State()
    {
        var config = getConfig();
        var home = HomeId(config);
        lock (gate)
            return config.Locations.Select(loc => new WeatherLocationState(loc, loc.Id == home,
                results.GetValueOrDefault(loc.Id, Null), inflight.Contains(loc.Id))).ToArray();
    }

    private async Task SaveCacheAsync()
    {
        await saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var ids = getConfig().Locations.Select(l => l.Id).ToHashSet();
            string weatherJson;
            string rawJson;
            string minutelyJson;
            lock (gate)
            {
                foreach (var id in results.Keys.Where(id => !ids.Contains(id)).ToArray()) results.Remove(id);
                foreach (var id in raw.Keys.Where(id => !ids.Contains(id)).ToArray()) raw.Remove(id);
                weatherJson = JsonSerializer.Serialize(results, WeatherJson.Options);
                rawJson = JsonSerializer.Serialize(raw, WeatherJson.Options);
                minutelyJson = JsonSerializer.Serialize(minutelyNa, WeatherJson.Options);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await AtomicFile.WriteAsync(cachePath, weatherJson, CancellationToken.None).ConfigureAwait(false);
            await AtomicFile.WriteAsync(rawPath, rawJson, CancellationToken.None).ConfigureAwait(false);
            await AtomicFile.WriteAsync(minutelyNaPath, minutelyJson, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await log.TryAppendAsync($"Weather cache write failed ({ex.GetType().Name}).").ConfigureAwait(false);
            CacheWriteFailed?.Invoke(ex);
        }
        finally { saveGate.Release(); }
    }

    private IReadOnlyList<JsonElement> WithFallback(WeatherLocation loc, IReadOnlyList<JsonElement> sources, long now)
    {
        lock (gate)
        {
            if (!raw.TryGetValue(loc.Id, out var memory) || memory == null)
            {
                memory = new();
                raw[loc.Id] = memory;
            }

            return sources.Select(source =>
            {
                if (source.Flag("na")) return source;
                var id = source.Text("source")!;
                var error = source.NonEmpty("error");
                if (error == null)
                {
                    if (!source.Flag("cachedAt")) memory[id] = new(source, now, loc.Lat, loc.Lon);
                    return source;
                }

                if (!memory.TryGetValue(id, out var last) || last == null || !last.Data.HasValue() ||
                    now - last.At > MaxFallbackAge || last.Lat != loc.Lat || last.Lon != loc.Lon) return source;
                var data = last.Data;
                var hourly = data.Get("hourly").Rows().ToArray();
                var current = id.StartsWith("om_", StringComparison.Ordinal) || id == "tio" ? OpenMeteo.CurrentFromHourly(hourly, now)
                    : id == "nws" && !data.Flag("observed") ? NationalWeatherService.CurrentFromHourly(hourly, now)
                    : data.Get("current");
                if (current.ValueKind == JsonValueKind.Undefined) current = Null;
                return data.With(("current", current), ("staleAgeMs", now - last.At), ("staleError", error));
            }).ToArray();
        }
    }

    private async Task<JsonElement> FetchOneAsync(WeatherLocation loc, WeatherPreferences config, JsonElement previous, CancellationToken token)
    {
        var now = Now;
        var credentials = getCredentials();
        // minutely precipitation: asked for wherever there is a key, except where it recently came back empty or failed
        var minutelyKey = $"{Fixed(loc.Lat, 2)},{Fixed(loc.Lon, 2)}";
        bool askMinutely;
        lock (gate) askMinutely = minutelyNa.GetValueOrDefault(minutelyKey) <= now;
        var alertTask = FetchAlertsAsync(loc, previous, now, token);
        var apiKeys = getApiKeys();
        // Tomorrow.io's free quota allows one call per location every 30 minutes: in between its last answer is used again,
        // "now" read again from its hours
        var keysNow = apiKeys;
        JsonElement? reused = null;
        if (apiKeys.Tomorrow != null)
            lock (gate)
                if (raw.TryGetValue(loc.Id, out var memory) && memory != null && memory.TryGetValue("tio", out var last) && last != null &&
                    last.Data.HasValue() && now - last.At < Tomorrow.MinIntervalMinutes * 60_000L && last.Lat == loc.Lat && last.Lon == loc.Lon)
                {
                    var current = OpenMeteo.CurrentFromHourly(last.Data.Get("hourly").Rows().ToArray(), now);
                    reused = last.Data.With(("current", current), ("cachedAt", last.At));
                    keysNow = apiKeys with { Tomorrow = null };
                }
        var batch = await client.FetchAsync(loc.Coordinates, now, credentials, config.Providers,
            (int?)previous.Num("tzOffset"), includeMinutely: askMinutely, token: token, apiKeys: keysNow).ConfigureAwait(false);
        if (reused is { } kept) batch = batch with { Sources = [.. batch.Sources, kept] };
        token.ThrowIfCancellationRequested();
        var minutely = batch.Minutely;
        if (batch.MinutelyRequested)
        {
            var empty = !batch.MinutelyFailed && !minutely.Get("items").Rows().Any();
            if (batch.MinutelyFailed || empty)
                lock (gate) minutelyNa[minutelyKey] = now + (batch.MinutelyFailed ? MinutelyErrorKeep : MinutelyNaKeep);
            if (empty) minutely = Null;
        }
        var used = Today.Rest(WithFallback(loc, batch.Sources, now), now, batch.TzOffset);
        if (!used.Any(Usable))
            throw new InvalidOperationException(string.Join("; ", batch.Sources.Where(s => s.Flag("error"))
                .Select(s => $"{s.Text("label")}: {s.Text("error")}")));
        var errors = batch.Errors.ToList();
        // Nobody is asked for the height: it comes with every Open-Meteo answer (90 m elevation model) and never changes, so
        // the last one known for these coordinates stands in when a request fails. Unknown stays null, never 0 m.
        var samePlace = previous.Num("lat") == loc.Lat && previous.Num("lon") == loc.Lon;
        var elevation = batch.Elevation ?? (samePlace ? previous.Num("elevation") : null);
        var corrected = await CorrectAsync(loc, used, batch, elevation, credentials, apiKeys, config, now, errors, token).ConfigureAwait(false);
        var fused = fusion.Fuse(corrected, new(now, batch.TzOffset, config.Weights, elevation));
        fused = fused with { Current = Nowcast.Apply(fused.Current, minutely, now) };
        var (warnings, alertErrors) = await alertTask.ConfigureAwait(false);
        errors.AddRange(alertErrors);
        return WeatherJson.ToJson(fused).With(("air", batch.Air), ("minutely", minutely), ("errors", errors), ("alerts", warnings),
            ("elevation", elevation), ("updatedAt", Now), ("lat", loc.Lat), ("lon", loc.Lon), ("failed", false));
    }

    // Official warnings never make a refresh fail. A service that could not be reached keeps showing what it said last
    // time for this place, until that expires (a day after it was sent when it named no end).
    private async Task<(JsonElement Alerts, IReadOnlyList<string> Errors)> FetchAlertsAsync(WeatherLocation loc, JsonElement previous,
        long now, CancellationToken token)
    {
        if (alerts == null) return (Null, []);
        var samePlace = previous.Num("lat") == loc.Lat && previous.Num("lon") == loc.Lon;
        IEnumerable<JsonElement> Kept(Func<JsonElement, bool> which) => samePlace
            ? previous.Get("alerts").Rows().Where(a => which(a) && (a.Epoch("expires") ?? (a.Epoch("sent") ?? 0) + 24 * Hour) > now)
            : [];
        try
        {
            var result = await alerts.FetchAsync(loc.Lat, loc.Lon, token).ConfigureAwait(false);
            var failed = result.FailedSources.ToHashSet();
            var list = result.Alerts.Select(WeatherJson.ToJson).Concat(Kept(a => failed.Contains(a.Text("source") ?? ""))).ToArray();
            return (WeatherJson.ToJson(list), result.Errors);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await log.TryAppendAsync($"Alerts failed ({ex.GetType().Name}).").ConfigureAwait(false);
            return (WeatherJson.ToJson(Kept(_ => true).ToArray()), ["预警: " + ex.Message]);
        }
    }

    // ---- local bias correction (service.js fetchOne, docs/plan-b-local.md section 3): learn at the nearest airport,
    // then subtract at this location. Nothing here may make a refresh fail; on any error it is reported and the
    // uncorrected sources are fused.
    private async Task<IReadOnlyList<JsonElement>> CorrectAsync(WeatherLocation loc, IReadOnlyList<JsonElement> used,
        WeatherBatch batch, double? elevation, QWeatherCredentials? credentials, ApiKeys apiKeys, WeatherPreferences config, long now,
        List<string> errors, CancellationToken token)
    {
        if (bias == null) return used;
        var p = bias.Parameters;
        var entered = false;
        try
        {
            var stations = await client.Metar.NearbyStationsAsync(loc.Coordinates, now, token, p.MaxStationKm, p.MaxStations)
                .ConfigureAwait(false);
            if (stations.Count == 0)
                return used.Select(s => Usable(s) && !(s.Flag("observed") && s.Get("obs").Truthy())
                    ? s.With(("bias", WeatherJson.ToJson(new { status = "none" }))) : s).ToArray();

            await biasGate.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            var states = stations.ToDictionary(st => st.Id, LoadBias);

            // observations: one history call for the stations without a report in the last 3 hours
            long Latest(AirportStation st) => states[st.Id].Obs.Keys
                .Select(k => long.TryParse(k, System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : 0)
                .DefaultIfEmpty(0).Max();
            var changed = new HashSet<string>();   // stations whose store must be written again
            var need = stations.Where(st => Latest(st) < now - 3 * Hour).ToArray();
            if (need.Length > 0)
            {
                // fetch back to the oldest gap (a sleeping PC can miss a day), at most 72 h
                var oldest = need.Min(Latest);
                var hours = oldest != 0 ? (int)Math.Min(72, Math.Ceiling((now - oldest) / (double)Hour) + 1) : 72;
                foreach (var row in await client.Metar.HistoryAsync(need.Select(st => st.Id).ToArray(), hours, token).ConfigureAwait(false))
                {
                    if (!states.TryGetValue(row.Station, out var state)) continue;
                    bias.AddObs(state, row.T, row.Temp);
                    pop?.AddReports(state, [(row.T, row.Wet)]);   // wet/dry truth for the precipitation calibration
                }
                changed.UnionWith(need.Select(st => st.Id));
            }

            // forecasts at each station's position, at most once every 3 hours per station
            foreach (var st in stations)
            {
                var state = states[st.Id];
                if (now - (state.LastFcAt ?? 0) < 3 * Hour) continue;
                var got = await client.FetchStationForecastsAsync(st, now, batch.TzOffset, credentials, config.Providers, token, apiKeys)
                    .ConfigureAwait(false);
                bias.Record(state, got, now);
                pop?.Record(state, got, now);
                state.LastFcAt = now;
                // an airport without a published height: the elevation model's height at its position
                state.Station.Elev ??= got.Where(Usable).Select(s => s.Num("elevation")).FirstOrDefault(e => e != null);
                changed.Add(st.Id);
            }

            // score what can be scored, keep the stores small, save
            var keep = stations.Select(st => st.Id).ToHashSet();
            foreach (var st in stations)
            {
                var state = states[st.Id];
                var scored = bias.Update(state);
                scored |= pop?.Update(state) ?? false;
                bias.Prune(state, now);
                pop?.Prune(state, now);
                if (scored || changed.Contains(st.Id)) await SaveBiasAsync(state).ConfigureAwait(false);
            }
            TrimBiasDir(keep);

            // distance/height-shrunk correction at this location
            var learn = stations.Select(st => new BiasLearn(states[st.Id],
                bias.Shrink(st.Km, (st.Elev ?? states[st.Id].Station.Elev) - elevation), st.Km)).ToArray();
            var corrected = bias.ApplyToSources(used, learn, now, loc.Lon, batch.TzOffset);
            if (pop == null) return corrected;
            // hourly precipitation probability: calibrated with its own transfer factor (no distance/height decay)
            var learnPop = stations.Select(st => new BiasLearn(states[st.Id], pop.Shrink(st.Km), st.Km)).ToArray();
            return pop.ApplyToSources(corrected, learnPop, now);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            errors.Add("本地订正: " + ex.Message);
            await log.TryAppendAsync($"Bias correction failed ({ex.GetType().Name}).").ConfigureAwait(false);
            return used;
        }
        finally
        {
            if (entered) biasGate.Release();
        }
    }

    private string BiasPath(string id) => Path.Combine(biasDir, id + ".json");

    private BiasState LoadBias(AirportStation station)
    {
        lock (biasStates)
        {
            if (biasStates.TryGetValue(station.Id, out var cached)) return cached;
            BiasState? state = null;
            try { state = BiasState.FromJson(File.ReadAllText(BiasPath(station.Id))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            state ??= BiasCorrection.CreateState(new() { Id = station.Id, Lat = station.Lat, Lon = station.Lon, Elev = station.Elev });
            biasStates[station.Id] = state;
            return state;
        }
    }

    private async Task SaveBiasAsync(BiasState state)
    {
        try
        {
            Directory.CreateDirectory(biasDir);
            await AtomicFile.WriteAsync(BiasPath(state.Station.Id), state.ToJson(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await log.TryAppendAsync($"Bias store write failed ({ex.GetType().Name}).").ConfigureAwait(false);
        }
    }

    // keep the store small: over 20 MB, drop the least recently written stations until under 15 MB
    internal void TrimBiasDir(IReadOnlySet<string> keep)
    {
        try
        {
            if (!Directory.Exists(biasDir)) return;
            var files = new DirectoryInfo(biasDir).GetFiles("*.json").OrderBy(f => f.LastWriteTimeUtc).ToArray();
            var total = files.Sum(f => f.Length);
            if (total <= BiasDirLimit) return;
            foreach (var file in files)
            {
                if (total <= BiasDirTarget) break;
                var id = Path.GetFileNameWithoutExtension(file.Name);
                if (keep.Contains(id)) continue;
                try
                {
                    var size = file.Length;
                    file.Delete();
                    total -= size;
                    lock (biasStates) biasStates.Remove(id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Forget everything learned (the settings window's 清除学习数据).</summary>
    public async Task ClearLearningAsync()
    {
        await biasGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (biasStates) biasStates.Clear();
            try { if (Directory.Exists(biasDir)) Directory.Delete(biasDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await log.TryAppendAsync($"Bias store clear failed ({ex.GetType().Name}).").ConfigureAwait(false);
            }
        }
        finally { biasGate.Release(); }
    }

    internal static bool Usable(JsonElement source) => !source.Flag("error") && !source.Flag("na");

    private static long DueAt(WeatherLocation loc, WeatherPreferences config, string? home, JsonElement previous, long now)
    {
        if (previous.Num("lat") != loc.Lat || previous.Num("lon") != loc.Lon)
            return previous.Flag("failed") && previous.Epoch("failedAt") is { } failedAt
                ? failedAt + 3 * Minute : now;
        if (previous.Flag("failed")) return (previous.Epoch("failedAt") ?? 0) + 3 * Minute;
        if (previous.Epoch("updatedAt") is null or 0) return now;
        var interval = loc.Id == home ? config.RefreshMinutes : 60;
        if (!double.IsFinite(interval) || interval <= 0) interval = 15;
        return previous.Epoch("updatedAt")!.Value + (long)(interval * Minute);
    }

    private async Task RefreshLocationAsync(string id, WeatherPreferences config, bool force, CancellationToken token)
    {
        var loc = config.Locations.FirstOrDefault(l => l.Id == id);
        if (loc == null) return;
        JsonElement previous;
        lock (gate)
        {
            if (disposed || inflight.Contains(id)) return;
            previous = results.GetValueOrDefault(id);
            var now = Now;
            if (!force && DueAt(loc, config, HomeId(config), previous, now) > now) return;
            inflight.Add(id);
        }

        try
        {
            Updated?.Invoke();
            var result = await FetchOneAsync(loc, config, previous, token).ConfigureAwait(false);
            lock (gate) results[id] = result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException or QWeatherException or JsonException)
        {
            lock (gate) results[id] = previous.With(("failed", true), ("lastError", ex.Message), ("failedAt", Now));
            await log.TryAppendAsync("Weather refresh failed.").ConfigureAwait(false);
        }
        finally
        {
            lock (gate) inflight.Remove(id);
            Schedule();
            await SaveCacheAsync().ConfigureAwait(false);
            Updated?.Invoke();
        }
    }

    public Task RefreshAsync(string id, bool force = false, CancellationToken token = default) =>
        RefreshLocationAsync(id, getConfig(), force, token);

    public Task RefreshIfStaleAsync(string id, int maxAgeMinutes = 15, CancellationToken token = default)
    {
        var config = getConfig();
        var loc = config.Locations.FirstOrDefault(l => l.Id == id);
        if (loc == null) return Task.CompletedTask;
        lock (gate)
        {
            var result = results.GetValueOrDefault(id);
            if (!result.Flag("failed") && result.Epoch("updatedAt") is { } updated && updated != 0 &&
                result.Num("lat") == loc.Lat && result.Num("lon") == loc.Lon && Now - updated <= maxAgeMinutes * Minute)
                return Task.CompletedTask;
        }
        return RefreshLocationAsync(id, config, true, token);
    }

    public Task RefreshAllAsync(bool force = false, CancellationToken token = default)
    {
        var config = getConfig();
        return Task.WhenAll(config.Locations.Select(loc => RefreshLocationAsync(loc.Id, config, force, token)));
    }

    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            started = true;
        }
        Schedule();
    }

    public void Stop()
    {
        lock (gate)
        {
            started = false;
            if (!disposed) timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public void ConfigurationChanged() => Schedule();

    private void Schedule()
    {
        var config = getConfig();
        var home = HomeId(config);
        var now = Now;
        lock (gate)
        {
            if (!started || disposed) return;
            var due = config.Locations.Where(loc => !inflight.Contains(loc.Id))
                .Select(loc => DueAt(loc, config, home, results.GetValueOrDefault(loc.Id), now)).DefaultIfEmpty(long.MaxValue).Min();
            var delay = due == long.MaxValue ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromMilliseconds(Math.Clamp(due - now, 0, uint.MaxValue - 1L));
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RunScheduledAsync()
    {
        lock (gate)
            if (!started || disposed) return;
        await RefreshAllAsync().ConfigureAwait(false);
        Schedule();
    }

    public Task<IReadOnlyList<SearchPlace>> SearchAsync(string query, CancellationToken token = default) =>
        client.SearchAsync(query, getCredentials(), token);

    public Task<IReadOnlyDictionary<string, string>?> ResolvePlaceNamesAsync(double lat, double lon, string name,
        string? osmId, int? geoId = null, string? targetLang = null, CancellationToken token = default) =>
        client.ResolvePlaceNamesAsync(lat, lon, name, osmId, geoId, targetLang, token);

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            started = false;
            timer.Dispose();
        }
    }
}
