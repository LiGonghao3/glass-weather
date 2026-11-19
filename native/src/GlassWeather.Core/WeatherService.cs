using System.Text.Json;
using GlassWeather.Core.Fusion;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core;

public sealed record WeatherLocation(string Id, string Name, double Lat, double Lon, string Region = "OTHER")
{
    public Coordinates Coordinates => new(Lat, Lon);
}

public sealed record WeatherPreferences(IReadOnlyList<WeatherLocation> Locations, string? HomeId = null,
    double RefreshMinutes = 15, JsonElement Providers = default, JsonElement Weights = default);

public sealed record WeatherLocationState(WeatherLocation Location, bool IsHome, JsonElement Result, bool Loading);

public sealed class WeatherService : IDisposable
{
    private const long Minute = 60_000;
    private const long MaxFallbackAge = 360 * Minute;
    private readonly object gate = new();
    private readonly SemaphoreSlim saveGate = new(1);
    private readonly Dictionary<string, JsonElement> results;
    private readonly Dictionary<string, Dictionary<string, RawSource>> raw;
    private readonly HashSet<string> inflight = [];
    private readonly Func<WeatherPreferences> getConfig;
    private readonly Func<QWeatherCredentials?> getCredentials;
    private readonly WeatherClient client;
    private readonly WeatherFusion fusion;
    private readonly TimeProvider time;
    private readonly NativeLog log;
    private readonly ITimer timer;
    private readonly string cachePath;
    private readonly string rawPath;
    private bool started;
    private bool disposed;

    private sealed record RawSource(JsonElement Data, long At, double Lat, double Lon);

    public WeatherService(string profile, Func<WeatherPreferences> getConfig, Func<QWeatherCredentials?> getCredentials,
        WeatherClient? client = null, FusionPriors? priors = null, TimeProvider? time = null)
    {
        this.getConfig = getConfig;
        this.getCredentials = getCredentials;
        this.time = time ?? TimeProvider.System;
        this.client = client ?? new(clock: this.time);
        log = new NativeLog(profile, this.time);
        fusion = new(priors ?? FusionPriors.LoadDefault());
        cachePath = Path.Combine(profile, "weather-cache.json");
        rawPath = Path.Combine(profile, "sources-cache.json");
        results = LoadCache<Dictionary<string, JsonElement>>(cachePath) ?? new();
        raw = LoadCache<Dictionary<string, Dictionary<string, RawSource>>>(rawPath) ?? new();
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
            lock (gate)
            {
                foreach (var id in results.Keys.Where(id => !ids.Contains(id)).ToArray()) results.Remove(id);
                foreach (var id in raw.Keys.Where(id => !ids.Contains(id)).ToArray()) raw.Remove(id);
                weatherJson = JsonSerializer.Serialize(results, WeatherJson.Options);
                rawJson = JsonSerializer.Serialize(raw, WeatherJson.Options);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await AtomicFile.WriteAsync(cachePath, weatherJson, CancellationToken.None).ConfigureAwait(false);
            await AtomicFile.WriteAsync(rawPath, rawJson, CancellationToken.None).ConfigureAwait(false);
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
                    memory[id] = new(source, now, loc.Lat, loc.Lon);
                    return source;
                }

                if (!memory.TryGetValue(id, out var last) || last == null || !last.Data.HasValue() ||
                    now - last.At > MaxFallbackAge || last.Lat != loc.Lat || last.Lon != loc.Lon) return source;
                var data = last.Data;
                var hourly = data.Get("hourly").Rows().ToArray();
                var current = id.StartsWith("om_", StringComparison.Ordinal) ? OpenMeteo.CurrentFromHourly(hourly, now)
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
        var batch = await client.FetchAsync(loc.Coordinates, loc.Region, now, getCredentials(), config.Providers,
            (int?)previous.Num("tzOffset"), token: token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var used = WithFallback(loc, batch.Sources, now);
        if (!used.Any(Usable))
            throw new InvalidOperationException(string.Join("; ", batch.Sources.Where(s => s.Flag("error"))
                .Select(s => $"{s.Text("label")}: {s.Text("error")}")));
        var fused = fusion.Fuse(used, new(now, loc.Region, batch.TzOffset, config.Weights, batch.Elevation));
        fused = fused with { Current = Nowcast.Apply(fused.Current, batch.Minutely, now) };
        return WeatherJson.ToJson(fused).With(("air", batch.Air), ("minutely", batch.Minutely), ("errors", batch.Errors),
            ("updatedAt", Now), ("lat", loc.Lat), ("lon", loc.Lon), ("failed", false));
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
