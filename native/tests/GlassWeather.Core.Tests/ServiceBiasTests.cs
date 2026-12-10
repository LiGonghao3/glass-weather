using System.Globalization;
using System.Net;
using System.Text.Json;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

// Plan B in the weather service (service.js fetchOne): minutely N/A memory, the local bias correction flow at the nearest
// airport, its size cap and "清除学习数据", and that a failing correction never fails a refresh. No network.
public sealed class ServiceBiasTests : IDisposable
{
    private const long H = 3_600_000;
    private readonly string profile = Directory.CreateTempSubdirectory("gw-native-bias-").FullName;
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-11-19T06:00:00Z", CultureInfo.InvariantCulture);
    private static readonly WeatherLocation Home = new("home", "Fixture", 37, 120);
    private static readonly JsonElement Providers = ToJson(new { metar = new { enabled = false } });
    private static readonly QWeatherCredentials Credentials = new("fixtures.invalid", "fixture-key");

    private string BiasDir => Path.Combine(profile, "bias");

    private JsonElement ReadJson(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(profile, path)));
        return doc.RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Sources(WeatherService service) =>
        Assert.Single(service.State()).Result.Get("sources").Rows();

    private static IEnumerable<string> Errors(WeatherService service) =>
        Assert.Single(service.State()).Result.Get("errors").Rows().Select(e => e.GetString()!);

    [Fact]
    public async Task LearnsAtTheNearestAirportAndReportsTheCorrectionStatus()
    {
        var clock = new Clock();
        var http = new Http(clock) { Station = true };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);

        await service.RefreshAsync(Home.Id, force: true);
        Assert.False(Assert.Single(service.State()).Result.Flag("failed"));
        Assert.DoesNotContain(Errors(service), e => e.StartsWith("本地订正", StringComparison.Ordinal));
        // the station forecasts are asked for at the airport's own height
        Assert.Contains(http.Urls, u => u.Contains("latitude=37.1000", StringComparison.Ordinal) && u.Contains("elevation=100", StringComparison.Ordinal));
        Assert.Single(http.Urls, u => u.Contains("/metar?ids=ZTST&format=json&hours=72", StringComparison.Ordinal));
        var gfs = Sources(service).First(s => s.Text("source") == "om_gfs").Get("bias");
        Assert.Equal("learning", gfs.Text("status"));
        Assert.Equal("ZTST", gfs.Text("station"));
        Assert.Equal(11.1, gfs.Num("distKm"));
        Assert.True(File.Exists(Path.Combine(BiasDir, "ZTST.json")));
        var stored = ReadJson("bias/ZTST.json");
        Assert.Equal("ZTST", stored.Get("station").Text("id"));
        Assert.NotEmpty(stored.Get("pending").Rows());
        Assert.NotEmpty(stored.Get("obs").EnumerateObject());

        // 4 h later the forecasts for +1 h and +3 h have their measurements: the 2 °C warm error is learned
        clock.Advance(TimeSpan.FromHours(4));
        await service.RefreshAsync(Home.Id, force: true);
        Assert.Contains(http.Urls, u => u.Contains("/metar?ids=ZTST&format=json&hours=5", StringComparison.Ordinal));
        var table = ReadJson("bias/ZTST.json").Get("table");
        var cell = table.EnumerateObject().First(p => p.Name.StartsWith("om_gfs|temp|1|", StringComparison.Ordinal)).Value;
        Assert.Equal(2, cell.Num("n"));   // the whole bin is recorded: +1 h and +2 h
        Assert.True(Math.Abs(cell.Num("num")!.Value / cell.Num("den")!.Value - 2) < 1e-9);
        // still learning: the gate opens only after priors bias.gate.minSamples scored hours
        Assert.Equal("learning", Sources(service).First(s => s.Text("source") == "om_gfs").Get("bias").Text("status"));

        // a measurement is never corrected
        Assert.All(Sources(service).Where(s => s.Text("status") == "na"), s => Assert.Equal(JsonValueKind.Null, s.Get("bias").ValueKind));
    }

    [Fact]
    public async Task ElevationIsAutomaticRememberedAndNeverTakenAsZero()
    {
        var clock = new Clock();
        var http = new Http(clock) { Station = true };
        var locations = new[] { Home };
        var config = new WeatherPreferences(locations, Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);
        JsonElement Result() => Assert.Single(service.State()).Result;
        await service.RefreshAsync(Home.Id, force: true);
        Assert.Equal(100, Result().Num("elevation"));
        Assert.DoesNotContain(http.Urls, u => u.Contains("latitude=37.0000", StringComparison.Ordinal) && u.Contains("&elevation=", StringComparison.Ordinal));

        // Open-Meteo answers without a height: the one known for these coordinates is kept
        http.Elevation = null;
        await service.RefreshAsync(Home.Id, force: true);
        Assert.Equal(100, Result().Num("elevation"));
        Assert.Equal("learning", Sources(service).First(s => s.Text("source") == "om_gfs").Get("bias").Text("status"));

        // a moved location does not inherit it: unknown, and the report says so instead of correcting as if at 0 m
        config = config with { Locations = [Home with { Lat = 37.05 }] };
        await service.RefreshAsync(Home.Id, force: true);
        Assert.Null(Result().Num("elevation"));
        Assert.Equal("height", Sources(service).First(s => s.Text("source") == "om_gfs").Get("bias").Text("status"));
    }

    [Fact]
    public async Task AnAirportWithoutAPublishedHeightUsesTheElevationModel()
    {
        var clock = new Clock();
        var http = new Http(clock) { Station = true, StationHeight = null };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);
        await service.RefreshAsync(Home.Id, force: true);
        Assert.Equal(100, ReadJson("bias/ZTST.json").Get("station").Num("elev"));
        Assert.Equal("learning", Sources(service).First(s => s.Text("source") == "om_gfs").Get("bias").Text("status"));
    }

    [Fact]
    public async Task PrecipitationProbabilityLearnsAtTheAirportToo()
    {
        var clock = new Clock();
        var http = new Http(clock) { Station = true };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);
        await service.RefreshAsync(Home.Id, force: true);
        var gfs = Sources(service).First(s => s.Text("source") == "om_gfs");
        Assert.Equal("learning", gfs.Get("bias").Get("pop").Text("status"));
        Assert.Equal(70, Assert.Single(service.State()).Result.Get("hourly").At(1).Num("pop"));   // nothing learned yet
        var stored = ReadJson("bias/ZTST.json");
        Assert.NotEmpty(stored.Get("popPending").Rows());
        // every hourly report became a wet/dry flag; the rainy hours are wet
        var wet = stored.Get("obs").EnumerateObject().Select(o => o.Value.Num("wet")).ToArray();
        Assert.Contains(1.0, wet);
        Assert.Contains(0.0, wet);

        // 4 h later the +1 h and +3 h pops are scored: a 70 % forecast, mostly dry hours → a positive shift
        clock.Advance(TimeSpan.FromHours(4));
        await service.RefreshAsync(Home.Id, force: true);
        var cells = ReadJson("bias/ZTST.json").Get("popTable").EnumerateObject()
            .Where(c => c.Name.StartsWith("om_gfs|pop|", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(cells);
        Assert.All(cells, c => Assert.True(c.Value.Num("den") > 0));
        Assert.Contains(cells, c => c.Value.Num("num") / c.Value.Num("den") > 0);
        Assert.DoesNotContain(Errors(service), e => e.StartsWith("本地订正", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoAirportNearbyMeansStatusNone()
    {
        var clock = new Clock();
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(new Http(clock), clock), time: clock);
        await service.RefreshAsync(Home.Id, force: true);
        Assert.All(Sources(service).Where(s => s.Flag("ok")), s => Assert.Equal("none", s.Get("bias").Text("status")));
        Assert.False(Directory.Exists(BiasDir));
    }

    [Fact]
    public async Task AFailingCorrectionNeverFailsTheRefresh()
    {
        var clock = new Clock();
        var http = new Http(clock) { StationFails = true };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);
        await service.RefreshAsync(Home.Id, force: true);
        var result = Assert.Single(service.State()).Result;
        Assert.False(result.Flag("failed"));
        Assert.Equal(10, result.Get("current").Num("temp"));
        Assert.Contains(Errors(service), e => e.StartsWith("本地订正: ", StringComparison.Ordinal));
        Assert.All(Sources(service), s => Assert.Equal(JsonValueKind.Null, s.Get("bias").ValueKind));
    }

    [Fact]
    public async Task StoreOver20MbIsTrimmedTo15MbOldestFirstKeepingTheStationsInUse()
    {
        Directory.CreateDirectory(BiasDir);
        var start = DateTime.UtcNow.AddDays(-10);
        string[] ids = ["AAAA", "BBBB", "CCCC", "DDDD", "EEEE"];
        for (var i = 0; i < ids.Length; i++)
        {
            var file = Path.Combine(BiasDir, ids[i] + ".json");
            await using (var stream = File.Create(file)) stream.SetLength(5 * 1024 * 1024);
            File.SetLastWriteTimeUtc(file, start.AddHours(i));
        }
        var clock = new Clock();
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(new Http(clock), clock), time: clock);
        service.TrimBiasDir(new HashSet<string> { "AAAA" });   // the oldest is in use, so the next two go
        var left = Directory.GetFiles(BiasDir).Select(f => Path.GetFileNameWithoutExtension(f)!).Order().ToArray();
        Assert.Equal(["AAAA", "DDDD", "EEEE"], left);
        Assert.True(Directory.GetFiles(BiasDir).Sum(f => new FileInfo(f).Length) <= WeatherService.BiasDirTarget);

        // under the limit nothing is removed
        service.TrimBiasDir(new HashSet<string>());
        Assert.Equal(3, Directory.GetFiles(BiasDir).Length);
    }

    [Fact]
    public async Task ClearLearningForgetsStoresAndStartsOver()
    {
        var clock = new Clock();
        var http = new Http(clock) { Station = true };
        var config = new WeatherPreferences([Home], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(http, clock), time: clock);
        await service.RefreshAsync(Home.Id, force: true);
        Assert.True(File.Exists(Path.Combine(BiasDir, "ZTST.json")));
        await service.ClearLearningAsync();
        Assert.False(Directory.Exists(BiasDir));
        var before = http.Urls.Count(u => u.Contains("latitude=37.1000", StringComparison.Ordinal));
        await service.RefreshAsync(Home.Id, force: true);
        // a fresh store: station forecasts and 72 h of history are fetched again
        Assert.Equal(before + 1, http.Urls.Count(u => u.Contains("latitude=37.1000", StringComparison.Ordinal)));
        Assert.Equal(2, http.Urls.Count(u => u.Contains("hours=72", StringComparison.Ordinal)));
        Assert.True(File.Exists(Path.Combine(BiasDir, "ZTST.json")));
    }

    [Fact]
    public async Task MinutelyIsAskedEverywhereWithAKeyAndRememberedWhenEmptyOrFailing()
    {
        var clock = new Clock();
        var http = new Http(clock);
        var config = new WeatherPreferences([Home], Providers: Providers);
        var now = BaseTime.ToUnixTimeMilliseconds();
        using (var service = new WeatherService(profile, () => config, () => Credentials, new(http, clock), time: clock))
        {
            await service.RefreshAsync(Home.Id, force: true);
            Assert.Equal(1, http.MinutelyRequests);
            Assert.Equal(now + 30 * 24 * H, ReadJson("minutely-na.json").Num("37.00,120.00"));
            await service.RefreshAsync(Home.Id, force: true);
            Assert.Equal(1, http.MinutelyRequests);
        }

        // after an error it waits one day, not 30
        File.Delete(Path.Combine(profile, "minutely-na.json"));
        http.MinutelyFails = true;
        using (var service = new WeatherService(profile, () => config, () => Credentials, new(http, clock), time: clock))
        {
            await service.RefreshAsync(Home.Id, force: true);
            Assert.Equal(2, http.MinutelyRequests);
            Assert.Equal(now + 24 * H, ReadJson("minutely-na.json").Num("37.00,120.00"));
            Assert.Contains(Errors(service), e => e.StartsWith("和风分钟降水", StringComparison.Ordinal));
        }

        // expired markers are dropped on load and the location is asked again
        clock.Advance(TimeSpan.FromHours(25));
        http.MinutelyFails = false;
        using (var service = new WeatherService(profile, () => config, () => Credentials, new(http, clock), time: clock))
        {
            await service.RefreshAsync(Home.Id, force: true);
            Assert.Equal(3, http.MinutelyRequests);
        }
    }

    [Fact]
    public async Task OldConfigRegionFieldIsKeptButNotRead()
    {
        await File.WriteAllTextAsync(Path.Combine(profile, "config.json"),
            """{"schemaVersion":2,"locations":[{"id":"a","name":"A","lat":39.9,"lon":116.4,"region":"CN","kind":"coord"}],"homeId":"a"}""");
        using var config = await ConfigStore.OpenAsync(profile);
        var location = Assert.Single(config.WeatherPreferences().Locations);
        Assert.Equal(new WeatherLocation("a", "A", 39.9, 116.4, Kind: "coord"), location);
        await config.SetAsync(ToJson(new { refreshMinutes = 30 }));
        var saved = ReadJson("config.json").Get("locations").At(0);
        Assert.Equal("CN", saved.Text("region"));
    }

    private sealed class Http(Clock clock) : IWeatherHttp
    {
        private readonly List<string> urls = [];
        private int minutely;
        public bool Station { get; init; }
        public bool StationFails { get; init; }
        public bool MinutelyFails { get; set; }
        public double? Elevation { get; set; } = 100;        // what Open-Meteo says
        public double? StationHeight { get; init; } = 100;   // what the airport list says
        public int MinutelyRequests => Volatile.Read(ref minutely);
        public IReadOnlyList<string> Urls { get { lock (urls) return urls.ToArray(); } }

        private static Task<WeatherResponse> Ok(object body) => Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(body)));

        public Task<WeatherResponse> GetAsync(string url, CancellationToken token, IReadOnlyDictionary<string, string>? headers = null)
        {
            lock (urls) urls.Add(url);
            var now = clock.GetUtcNow();
            if (url.StartsWith("https://api.open-meteo.com/v1/forecast?", StringComparison.Ordinal))
            {
                // 8 days of hours from 00:00 UTC today; the location's models say 10 °C now, the station's say 12 °C
                var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
                var hours = Enumerable.Range(0, 8 * 24).Select(i => day.AddHours(i)).ToArray();
                var station = url.Contains("latitude=37.1000", StringComparison.Ordinal);
                return Ok(new
                {
                    utc_offset_seconds = 0, elevation = Elevation,
                    hourly = new Dictionary<string, object>
                    {
                        ["time"] = hours.Select(t => t.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture)).ToArray(),
                        ["temperature_2m"] = hours.Select(_ => station ? 12.0 : 10.0).ToArray(),
                        ["precipitation_probability"] = hours.Select(_ => 70).ToArray(),
                        ["weather_code"] = hours.Select(_ => 0).ToArray()
                    }
                });
            }
            if (url.StartsWith("https://aviationweather.gov/api/data/stationinfo?", StringComparison.Ordinal))
            {
                if (StationFails) return Task.FromResult(new WeatherResponse(HttpStatusCode.InternalServerError, ToJson(new { })));
                return Ok(Station
                    ? new object[] { new { icaoId = "ZTST", site = "Test field", lat = 37.1, lon = 120, elev = StationHeight, siteType = new[] { "METAR" } } }
                    : []);
            }
            if (url.StartsWith("https://aviationweather.gov/api/data/metar?", StringComparison.Ordinal))
            {
                // hourly reports at :00 for the requested hours up to now, always 10 °C
                var hoursBack = int.Parse(url[(url.LastIndexOf('=') + 1)..], CultureInfo.InvariantCulture);
                var top = now.ToUnixTimeSeconds() / 3600 * 3600;
                // it rains in every 4th hour (ZTST reports -RA then), so a 70 % forecast is far too high
                return Ok(Enumerable.Range(0, hoursBack).Select(i => new
                {
                    icaoId = "ZTST", obsTime = top - i * 3600L, temp = 10.0, wxString = (top / 3600 - i) % 4 == 0 ? "-RA" : ""
                }).ToArray());
            }
            if (url.StartsWith("https://fixtures.invalid/v7/minutely/5m?", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref minutely);
                return MinutelyFails
                    ? Task.FromResult(new WeatherResponse(HttpStatusCode.InternalServerError, ToJson(new { })))
                    : Ok(new { code = "200", summary = "", minutely = Array.Empty<object>() });
            }
            if (url.StartsWith("https://fixtures.invalid/airquality/", StringComparison.Ordinal)) return Ok(new { indexes = Array.Empty<object>() });
            if (url.StartsWith("https://fixtures.invalid/", StringComparison.Ordinal)) return Ok(new { });
            Assert.StartsWith("https://air-quality-api.open-meteo.com/", url);
            return Ok(new { });
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = BaseTime;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    public void Dispose() => Directory.Delete(profile, recursive: true);
}
