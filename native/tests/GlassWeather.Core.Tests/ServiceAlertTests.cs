using System.Globalization;
using System.Net;
using System.Text.Json;
using GlassWeather.Core.Alerts;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

/// <summary>Warnings travel with the weather result, and a service that cannot be reached keeps its last answer until it expires.</summary>
public sealed class ServiceAlertTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("gw-native-alerts-").FullName;
    // the fixtures' CMA feed was read at 2026-12-10 09:23 UTC; Youyu's road-icing warning was sent 08:54 UTC, without an end
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-10T09:30:00Z", CultureInfo.InvariantCulture);
    private static readonly WeatherLocation Youyu = new("youyu", "右玉", 39.99, 112.47);
    private static readonly JsonElement Providers = ToJson(new { metar = new { enabled = false } });

    [Fact]
    public async Task AlertsAreInTheResultAndSurviveAnOutageUntilTheyExpire()
    {
        var clock = new Clock();
        var feeds = new FeedHttp();
        var cma = AlertSources.All.Where(s => s.Id == "cn-cma-xx").ToArray();
        var config = new WeatherPreferences([Youyu], Providers: Providers);
        using var service = new WeatherService(profile, () => config, () => null, new(new ForecastHttp(clock)), time: clock,
            alerts: new AlertService(feeds, null, clock, cma));

        await service.RefreshAsync(Youyu.Id, force: true);
        var result = Assert.Single(service.State()).Result;
        var alert = Assert.Single(result.Get("alerts").Rows(), a => a.Text("title") == "道路结冰橙色预警");
        Assert.Equal("cn-cma-xx", alert.Text("source"));
        Assert.Equal("orange", alert.Text("level"));
        Assert.DoesNotContain(result.Get("errors").Rows(), e => e.Text()!.StartsWith("预警", StringComparison.Ordinal));

        // the feed is down: the warning stays, the refresh does not fail, the outage is reported
        feeds.Fail = true;
        clock.Advance(TimeSpan.FromMinutes(10));
        await service.RefreshAsync(Youyu.Id, force: true);
        result = Assert.Single(service.State()).Result;
        Assert.False(result.Flag("failed"));
        Assert.Contains(result.Get("alerts").Rows(), a => a.Text("title") == "道路结冰橙色预警");
        Assert.Contains(result.Get("errors").Rows(), e => e.Text()!.StartsWith("预警", StringComparison.Ordinal));

        // a day after it was sent, a warning without an end is no longer shown
        clock.Advance(TimeSpan.FromHours(24));
        await service.RefreshAsync(Youyu.Id, force: true);
        result = Assert.Single(service.State()).Result;
        Assert.Empty(result.Get("alerts").Rows());
    }

    public void Dispose()
    {
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "alerts", name));

    private sealed class FeedHttp : IAlertHttp
    {
        public bool Fail { get; set; }

        public Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token)
        {
            if (Fail) return Task.FromResult(new AlertResponse(HttpStatusCode.ServiceUnavailable, [], null));
            var body = url.EndsWith("cn-cma-xx/rss.xml", StringComparison.Ordinal) ? Fixture("cma-rss.xml")
                : url.Contains("6c266f7aa296c6be81ede774edbd7df5", StringComparison.Ordinal) ? Fixture("cma-update.xml")
                : url.Contains("cf9bcae35ae7da200fc414f692bcf8fe", StringComparison.Ordinal) ? Fixture("cma-cancel.xml")
                : null;
            return Task.FromResult(body == null ? new AlertResponse(HttpStatusCode.NotFound, [], null)
                : new AlertResponse(HttpStatusCode.OK, body, null));
        }
    }

    // three hours around "now", whatever the clock says
    private sealed class ForecastHttp(Clock clock) : IWeatherHttp
    {
        public Task<WeatherResponse> GetAsync(string url, CancellationToken token, IReadOnlyDictionary<string, string>? headers = null)
        {
            if (!url.StartsWith("https://api.open-meteo.com/v1/forecast?", StringComparison.Ordinal))
                return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(new object())));
            return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, ToJson(new
            {
                utc_offset_seconds = 28800, elevation = 1350,
                hourly = ToJson(new object()).With(
                    ("time", Enumerable.Range(0, 3).Select(i => clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).AddHours(i)
                        .ToString("yyyy-MM-dd'T'HH':00'", CultureInfo.InvariantCulture)).ToArray()),
                    ("temperature_2m", new[] { -8, -9, -10 }),
                    ("weather_code", new[] { 0, 0, 0 }))
            })));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = BaseTime;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
