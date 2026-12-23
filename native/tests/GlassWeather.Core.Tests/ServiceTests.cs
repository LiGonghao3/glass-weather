using System.Globalization;
using System.Net;
using System.Text.Json;
using GlassWeather.Core.Storage;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

public sealed class ServiceTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("gw-native-weather-").FullName;
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-11-19T06:00:00Z", CultureInfo.InvariantCulture);
    private static readonly WeatherLocation Home = new("home", "Fixture", 37, 120);
    private static readonly WeatherLocation Other = new("other", "Fixture 2", 38, 121);
    private static readonly JsonElement Providers = ToJson(new { metar = new { enabled = false } });

    [Fact]
    public async Task StaleSourceCacheIsCompatibleAndResamplesModelCurrentUntilSixHours()
    {
        var clock = new ManualClock();
        var http = new ForecastHttp();
        var config = new WeatherPreferences([Home], Providers: Providers);
        JsonElement first;
        using (var service = new WeatherService(profile, () => config, () => null, new(http), time: clock))
        {
            await service.RefreshAsync(Home.Id);
            first = Assert.Single(service.State()).Result;
            Assert.False(first.Flag("failed"));
            Assert.Equal(10, first.Get("current").Num("temp"));
        }

        var weatherCache = Read("weather-cache.json");
        var sourceCache = Read("sources-cache.json");
        Assert.True(JsonElement.DeepEquals(first, weatherCache.Get("home")));
        var saved = sourceCache.Get("home").Get("om_gfs");
        Assert.Equal(BaseTime.ToUnixTimeMilliseconds(), saved.Epoch("at"));
        Assert.Equal(Home.Lat, saved.Num("lat"));
        Assert.Equal(Home.Lon, saved.Num("lon"));
        Assert.Equal("om_gfs", saved.Get("data").Text("source"));

        http.Fail = true;
        using var reloaded = new WeatherService(profile, () => config, () => null, new(http), time: clock);
        Assert.True(JsonElement.DeepEquals(first, Assert.Single(reloaded.State()).Result));
        clock.Advance(TimeSpan.FromMinutes(30));
        await reloaded.RefreshIfStaleAsync(Home.Id);
        var stale = Assert.Single(reloaded.State()).Result;
        Assert.False(stale.Flag("failed"));
        Assert.Equal(11, stale.Get("current").Num("temp"));
        Assert.Equal("stale", stale.Get("sources").Rows().First(s => s.Text("source") == "om_gfs").Text("status"));
        Assert.Equal(30, stale.Get("sources").Rows().First(s => s.Text("source") == "om_gfs").Num("ageMin"));

        clock.Advance(TimeSpan.FromHours(6));
        await reloaded.RefreshIfStaleAsync(Home.Id);
        var expired = Assert.Single(reloaded.State()).Result;
        Assert.True(expired.Flag("failed"));
        Assert.Equal(11, expired.Get("current").Num("temp"));
    }

    [Fact]
    public async Task RefreshUsesHomeAndOtherIntervalsAndObservesFailedRetryDeadline()
    {
        var clock = new ManualClock();
        var http = new ForecastHttp();
        var config = new WeatherPreferences([Home, Other], Home.Id, 15, Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http), time: clock);
        await service.RefreshAllAsync();
        Assert.Equal(2, http.ForecastRequests);
        service.Start();
        Assert.Equal(TimeSpan.FromMinutes(15), clock.Due);
        clock.Advance(TimeSpan.FromMinutes(15));
        var refreshed = NextUpdate(service);
        clock.Fire();
        await refreshed;
        Assert.Equal(3, http.ForecastRequests);

        config = new WeatherPreferences([Home, Other], Home.Id, 60, Providers);
        service.ConfigurationChanged();
        Assert.Equal(TimeSpan.FromMinutes(45), clock.Due);

        http.Fail = true;
        config = new WeatherPreferences([Home with { Lat = 45 }], Home.Id, 60, Providers);
        service.ConfigurationChanged();
        Assert.Equal(TimeSpan.Zero, clock.Due);
        var failed = NextUpdate(service);
        clock.Fire();
        await failed;
        Assert.True(Assert.Single(service.State()).Result.Flag("failed"));
        Assert.Equal(TimeSpan.FromMinutes(3), clock.Due);
        clock.Advance(TimeSpan.FromMinutes(2));
        await service.RefreshAllAsync();
        Assert.Equal(4, http.ForecastRequests);
        clock.Advance(TimeSpan.FromMinutes(1));
        var retry = NextUpdate(service);
        clock.Fire();
        await retry;
        Assert.Equal(5, http.ForecastRequests);
        service.Stop();
        Assert.Equal(Timeout.InfiniteTimeSpan, clock.Due);
    }

    [Fact]
    public async Task PreviousCacheWithoutSourceStatusRemainsVisibleAndRefreshesImmediately()
    {
        await File.WriteAllTextAsync(Path.Combine(profile, "weather-cache.json"),
            """{"home":{"lat":37,"lon":120,"updatedAt":1795068000000,"current":{"temp":18},"sources":[{"source":"om_gfs"}]}}""");
        var clock = new ManualClock();
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(new ForecastHttp()), time: clock);
        Assert.Equal(18, Assert.Single(service.State()).Result.Get("current").Num("temp"));
        Assert.Equal(0, Assert.Single(service.State()).Result.Num("updatedAt"));
        service.Start();
        Assert.Equal(TimeSpan.Zero, clock.Due);
    }

    [Fact]
    public async Task TodaysRowOnlySaysWhatIsStillToCome()
    {
        var clock = new ManualClock();   // 06:00, the snow ends at 05:00
        var http = new ForecastHttp { SnowUntilHour = 5 };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http), time: clock);
        await service.RefreshAsync(Home.Id);
        var today = Assert.Single(service.State()).Result.Get("daily").At(0);
        Assert.Equal("clear", today.Text("cat"));
        Assert.Equal(0, today.Num("pop"));
        Assert.Equal(-3, today.Num("max"));
        // the raw answer keeps the whole day
        Assert.Equal("heavySnow", Read("sources-cache.json").Get("home").Get("om_gfs").Get("data").Get("daily").At(0).Text("cat"));
    }

    private static Task NextUpdate(WeatherService service)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnUpdate()
        {
            if (service.State().Any(s => s.Loading)) return;
            service.Updated -= OnUpdate;
            completed.TrySetResult();
        }
        service.Updated += OnUpdate;
        return completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private JsonElement Read(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(profile, name)));
        return doc.RootElement.Clone();
    }

    private sealed class ForecastHttp : IWeatherHttp
    {
        private int forecasts;
        public int ForecastRequests => Volatile.Read(ref forecasts);
        public bool Fail { get; set; }
        public int? SnowUntilHour { get; init; }   // 1 mm an hour, on a full day of hours

        public Task<WeatherResponse> GetAsync(string url, CancellationToken token, IReadOnlyDictionary<string, string>? headers = null)
        {
            token.ThrowIfCancellationRequested();
            if (url.StartsWith("https://api.open-meteo.com/v1/forecast?", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref forecasts);
                if (Fail) return Task.FromResult(new WeatherResponse(HttpStatusCode.ServiceUnavailable, ToJson(new { reason = "fixture offline" })));
                if (SnowUntilHour is { } end)
                {
                    var hours = Enumerable.Range(0, 24).ToArray();
                    return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(new
                    {
                        utc_offset_seconds = 0, elevation = 100,
                        hourly = new
                        {
                            time = hours.Select(h => $"2026-11-19T{h:00}:00"), temperature_2m = hours.Select(_ => -5),
                            weather_code = hours.Select(h => h <= end ? 71 : 0), precipitation = hours.Select(h => h <= end ? 1 : 0),
                            precipitation_probability = hours.Select(h => h <= end ? 100 : 0)
                        },
                        daily = new
                        {
                            time = new[] { "2026-11-19" }, temperature_2m_max = new[] { -3 }, temperature_2m_min = new[] { -9 },
                            precipitation_probability_max = new[] { 100 }
                        }
                    })));
                }
                return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(new
                {
                    utc_offset_seconds = 0, elevation = 100,
                    hourly = ToJson(new object()).With(
                        ("time", new[] { "2026-11-19T06:00", "2026-11-19T07:00", "2026-11-19T08:00" }),
                        ("temperature_2m", new[] { 10, 12, 14 }),
                        ("weather_code", new[] { 0, 0, 0 }))
                })));
            }

            Assert.StartsWith("https://air-quality-api.open-meteo.com/", url);
            return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(new object())));
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = BaseTime;
        private ManualTimer? timer;
        public TimeSpan Due => timer!.Due;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
        public void Fire() => timer!.Fire();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            timer = new(callback, state, dueTime);

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            private long ticks = due.Ticks;
            public TimeSpan Due => TimeSpan.FromTicks(Interlocked.Read(ref ticks));
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Interlocked.Exchange(ref ticks, dueTime.Ticks);
                return true;
            }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    public void Dispose() => Directory.Delete(profile, recursive: true);
}
