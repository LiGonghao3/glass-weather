using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core.Alerts;
using GlassWeather.Core.Text;
using Xunit;

namespace GlassWeather.Core.Tests;

[Collection("Tr")]
public sealed class AlertTests
{
    private static readonly DateTimeOffset FetchTime = new(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", "alerts", name);
    private static byte[] FixtureBytes(string name) => File.ReadAllBytes(Fixture(name));

    private static long Ms(int year, int month, int day, int hour, int minute, int second = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero).ToUnixTimeMilliseconds();

    // ---- record helpers (the tests build CAP alerts by hand) ----

    private static CapArea Area(params (double Lat, double Lon)[] polygon) => new("area", [polygon], [], []);

    private static CapArea Circle(double lat, double lon, double km) => new("area", [], [(lat, lon, km)], []);

    private static CapInfo Info(string? language = null, string? eventName = null, string? severity = null,
        long? expires = null, CapArea[]? areas = null) =>
        new(language, eventName, severity, null, null, null, null, expires, null, null, null, null, [], areas ?? []);

    private static CapAlert Alert(string id, string? msgType = "Alert", string? status = "Actual", long? sent = null,
        long? expires = null, string[]? references = null, CapArea[]? areas = null) =>
        new(id, "sender", sent, status, msgType, "Public", references ?? [], [Info(expires: expires, areas: areas)]);

    // ---- 1 ----

    [Fact]
    public void CapTime()
    {
        Assert.Equal(Ms(2026, 12, 10, 9, 23, 9), Cap.Time("Thu, 10 Dec 2026 09:23:09 +0000"));
        Assert.Equal(Ms(2026, 12, 10, 9, 43, 0), Cap.Time("Thu, 10 Dec 2026 09:43:00 GMT"));
        Assert.Equal(Ms(2026, 12, 10, 9, 12, 0), Cap.Time("2026-12-10T17:12:00+08:00"));
        Assert.Null(Cap.Time(null));
        Assert.Null(Cap.Time(""));
        Assert.Null(Cap.Time("garbage"));
    }

    // ---- 2 ----

    [Fact]
    public void CapFeedCma()
    {
        var text = File.ReadAllText(Fixture("cma-rss.xml"));
        var items = Cap.ParseFeed(FixtureBytes("cma-rss.xml"));
        Assert.Equal(Regex.Matches(text, "<item[\\s>]").Count, items.Count);

        // Dongtou's newest entry: the cancel of its gale warning
        var item = items.First(i => i.Guid?.StartsWith("33030541600000", StringComparison.Ordinal) == true);
        Assert.Equal("https://severeweather.wmo.int/v2/cap-alerts/cn-cma-xx/2026/12/10/09/12/00-cf9bcae35ae7da200fc414f692bcf8fe.xml",
            item.Url);
        Assert.Equal(Ms(2026, 12, 10, 9, 23, 9), item.Published);
        Assert.Equal(Ms(2026, 12, 12, 9, 12, 0), item.Expires);
    }

    // ---- 3 ----

    [Fact]
    public void CapAlertCmaUpdate()
    {
        var alert = Cap.ParseAlert(FixtureBytes("cma-update.xml"));
        Assert.Equal("14062341600000_20261210165400", alert.Identifier);
        Assert.Equal("Update", alert.MsgType);
        Assert.Contains("14062341600000_20261205075600", alert.References);
        Assert.Equal(2, alert.Infos.Count);

        var info = alert.Infos.Single(i => i.Language == "zh-CN");
        Assert.Equal("道路结冰", info.Event);
        Assert.Contains("140623000000", info.Areas.SelectMany(a => a.Geocodes).Select(g => g.Value));
        Assert.DoesNotContain(alert.Infos, i => i.Expires != null);
    }

    // ---- 4 ----

    [Fact]
    public void CapAlertDwd()
    {
        var alert = Cap.ParseAlert(FixtureBytes("dwd-cap.xml"));
        Assert.Contains(alert.Infos.SelectMany(i => i.Areas), a => a.Polygons.Any(p => p.Length >= 3));
        Assert.Equal("Minor", Assert.Single(alert.Infos).Severity);
    }

    // ---- 5 ----

    [Fact]
    public void CnCountiesAt()
    {
        Assert.Contains("440104", CnCounties.At(23.13, 113.27)!);
        Assert.Contains("330305", CnCounties.At(27.84, 121.15)!);
        var beijing = CnCounties.At(40.37, 116.84)!;
        Assert.Contains("110118", beijing);
        Assert.Contains("110228", beijing);
        Assert.Contains("441900", CnCounties.At(23.02, 113.75)!);
        Assert.Contains("140623", CnCounties.At(39.99, 112.47)!);
        Assert.Null(CnCounties.At(22.30, 114.17));
        Assert.Null(CnCounties.At(22.19, 113.54));
        Assert.Null(CnCounties.At(35.68, 139.69));
    }

    // ---- 6 ----

    [Fact]
    public void Issuer()
    {
        Assert.Equal("140623", AlertService.Issuer("14062341600000_20261210165400"));
        Assert.Null(AlertService.Issuer(
            "2.49.0.0.276.0.DWD.PVW.1796891580000.72be4ad3-bd59-4032-b9cd-a44066df1c5b.ENG"));
        Assert.Null(AlertService.Issuer(null));
    }

    // ---- 7 ----

    [Fact]
    public void Concerns()
    {
        string[] counties = ["140623"];
        Assert.True(AlertService.Concerns("140623", counties));
        Assert.True(AlertService.Concerns("140600", counties));
        Assert.True(AlertService.Concerns("140000", counties));
        Assert.False(AlertService.Concerns("140624", counties));
        Assert.True(AlertService.Concerns("140623000000", counties));
        Assert.True(AlertService.Concerns("140623005000", counties));
        Assert.False(AlertService.Concerns("330305", counties));
        Assert.False(AlertService.Concerns("abc", counties));
    }

    // ---- 8 ----

    [Fact]
    public void InForce()
    {
        var now = Ms(2026, 12, 10, 9, 30, 0);

        Assert.Empty(AlertService.InForce(
            [Alert("a", sent: now), Alert("a-cancel", msgType: "Cancel", sent: now, references: ["a"])], now));

        var updated = Assert.Single(AlertService.InForce(
            [Alert("a", sent: now), Alert("u", msgType: "Update", sent: now, references: ["a"])], now));
        Assert.Equal("u", updated.Identifier);

        Assert.Empty(AlertService.InForce([Alert("e", sent: now, expires: now - 1)], now));

        Assert.Single(AlertService.InForce([Alert("h23", sent: now - 23 * 3_600_000)], now));
        Assert.Empty(AlertService.InForce([Alert("h25", sent: now - 25 * 3_600_000)], now));

        Assert.Empty(AlertService.InForce([Alert("x", status: "Exercise", sent: now)], now));
    }

    // ---- 9 ----

    [Fact]
    public void Describe()
    {
        var source = AlertSources.All.Single(s => s.Id == "cn-cma-xx");
        var alert = AlertService.Describe(source, Cap.ParseAlert(FixtureBytes("cma-update.xml")), "zh-Hans");
        Assert.Equal("道路结冰橙色预警", alert.Title);
        Assert.Equal("orange", alert.Level);
        Assert.Equal("右玉县气象台", alert.Issuer);
        Assert.Equal("右玉县", alert.Area);
        Assert.Null(alert.Expires);
        Assert.Equal("zh-CN", alert.Language);
        Assert.Equal("roadIcing", alert.Type);
    }

    // docs/alerts.md: a page of the warning or the place, else the page it names, else the service's site; web addresses only
    [Fact]
    public void PageOfAWarning()
    {
        var cma = AlertSources.All.Single(s => s.Id == "cn-cma-xx");
        Assert.Equal("https://www.nmc.cn/publish/alarm/14062341600000_20261210165400.html",
            AlertService.Describe(cma, Cap.ParseAlert(FixtureBytes("cma-update.xml"))).Web);
        var dwd = AlertSources.All.Single(s => s.Id == "de-dwd-en");
        Assert.Equal("https://dwd.de/warnungen", AlertService.Describe(dwd, Cap.ParseAlert(FixtureBytes("dwd-cap.xml"))).Web);
        var nws = AlertSources.All.Single(s => s.Id == "us-noaa-nws-en");
        Assert.Equal("https://forecast.weather.gov/MapClick.php?lat=34.0522&lon=-118.2437",
            AlertService.PageOf(nws, "x", "http://www.weather.gov", 34.0522, -118.2437));

        var site = new AlertSource("x", "X", "xx", "polygon", [], [], "https://met.example/");
        Assert.Equal("https://met.example/a%20b", AlertService.PageOf(site, "x", " https://met.example/a b ", 0, 0));
        foreach (var bad in new[] { null, "", "www.met.example", "file:///C:/Windows/System32/calc.exe", "calc.exe", @"\\host\share\x.exe",
            "javascript:alert(1)", "ms-settings:privacy", "https://user:pw@met.example/" })
        {
            Assert.Equal("https://met.example/", AlertService.PageOf(site, "x", bad, 0, 0));
            Assert.Null(AlertService.PageOf(site with { Page = null }, "x", bad, 0, 0));
        }
        // whatever a warning calls itself, it stays one part of the address
        Assert.Equal("https://www.nmc.cn/publish/alarm/..%2F..%2Fx%3Fy.html", AlertService.PageOf(cma, "../../x?y", null, 0, 0));
        Assert.All(AlertSources.All.Where(s => s.Page != null), s => Assert.NotNull(AlertService.PageOf(s, "1", null, 1, 1)));
    }

    // docs/settings-i18n.md 7: the official text in the interface language, else English, else the issuer's own
    [Fact]
    public void DescribePicksTheInterfaceLanguage()
    {
        var source = AlertSources.All.Single(s => s.Id == "cn-cma-xx");
        var cap = Cap.ParseAlert(FixtureBytes("cma-update.xml"));
        var en = AlertService.Describe(source, cap, "en");
        Assert.Equal("en-US", en.Language);
        Assert.Equal("Icy Road", en.Title);
        Assert.Equal("orange", en.Level);
        Assert.Equal("roadIcing", en.Type);   // the type comes from the Chinese text whichever is shown
        Assert.Equal("en-US", AlertService.Describe(source, cap, "de").Language);
        Assert.Equal("zh-CN", AlertService.Describe(source, cap, "zh-Hant").Language);

        CapInfo Info(string lang) => new(lang, null, null, null, null, null, null, null, null, null, null, null, [], []);
        string? Pick(string ui, params string[] langs) => AlertService.Best(langs.Select(Info).ToArray(), ui)?.Language;
        Assert.Equal("fr-CA", Pick("fr", "en-CA", "fr-CA"));
        Assert.Equal("en-CA", Pick("ja", "en-CA", "fr-CA"));
        Assert.Equal("zh-HK", Pick("zh-Hant", "en", "zh-CN", "zh-HK"));
        Assert.Equal("zh-CN", Pick("zh-Hans", "zh-HK", "zh-CN"));
        Assert.Equal("de", Pick("ja", "de", "fr"));
        Assert.Equal("de-DE", Pick("de", "en-GB", "de-DE"));
    }

    [Theory]
    [InlineData("道路结冰", "roadIcing")]
    [InlineData("雷雨大风", "thunderGust")]
    [InlineData("大风", "gale")]
    [InlineData("暴雨橙色预警", "rainstorm")]
    [InlineData("森林（草原）火险", "forestFire")]
    [InlineData("不知道", null)]
    public void CmaTypes(string zh, string? code) => Assert.Equal(code, AlertService.CmaType(zh));

    [Theory]
    [InlineData("一號戒備信號", null, "hko.tc1")]
    [InlineData("三號強風信號", null, "hko.tc3")]
    [InlineData("八號東南烈風或暴風信號", null, "hko.tc8")]
    [InlineData("九號烈風或暴風風力增強信號", null, "hko.tc9")]
    [InlineData("十號颶風信號", null, "hko.tc10")]
    [InlineData("黃色暴雨警告信號", null, "hko.rainAmber")]
    [InlineData("紅色暴雨警告信號", null, "hko.rainRed")]
    [InlineData("黑色暴雨警告信號", null, "hko.rainBlack")]
    [InlineData("雷暴警告", null, "hko.thunderstorm")]
    [InlineData("強烈季候風信號", null, "hko.monsoon")]
    [InlineData("寒冷天氣警告", null, "hko.cold")]
    [InlineData("酷熱天氣警告", null, "hko.veryHot")]
    [InlineData("霜凍警告", null, "hko.frost")]
    [InlineData("黃色火災危險警告", null, "hko.fireYellow")]
    [InlineData("紅色火災危險警告", null, "hko.fireRed")]
    [InlineData("山泥傾瀉警告", null, "hko.landslip")]
    [InlineData("新界北部水浸特別報告", null, "hko.floodingNT")]
    [InlineData("海嘯警告", null, "hko.tsunami")]
    [InlineData(null, "No. 8 Northeast Gale or Storm Signal", "hko.tc8")]
    [InlineData(null, "Red Rainstorm Warning Signal", "hko.rainRed")]
    [InlineData(null, "Unknown Alert", null)]
    public void HkoTypes(string? zh, string? en, string? code) => Assert.Equal(code, AlertService.HkoType(zh, en));

    [Fact]
    public void DescribeSetsHkoTypeAcrossLanguages()
    {
        var hko = AlertSources.All.Single(s => s.Id == "hk-hko-xx");
        var cap = new CapAlert("hko-1", "HKO", FetchTime.ToUnixTimeMilliseconds(), "Actual", "Alert", "Public", [], [
            Info("zh-TW", "八號東北烈風或暴風信號", "Severe"),
            Info("en-US", "No. 8 Northeast Gale or Storm Signal", "Severe"),
        ]);
        Assert.Equal("hko.tc8", AlertService.Describe(hko, cap, "ja").Type);
        Assert.Equal("en-US", AlertService.Describe(hko, cap, "ja").Language);
        Assert.Equal("zh-TW", AlertService.Describe(hko, cap, "zh-Hant").Language);
    }

    // ---- 10 ----

    [Fact]
    public void LevelOf()
    {
        Assert.Equal("red", AlertService.LevelOf("暴雨红色预警"));
        Assert.Equal("blue", AlertService.LevelOf("寒潮蓝色预警"));
        Assert.Equal("yellow", AlertService.LevelOf("黃色暴雨警告信號"));
        Assert.Equal("yellow", AlertService.LevelOf("2; yellow; Moderate"));
        Assert.Equal("orange", AlertService.LevelOf("Orange warning"));
        Assert.Equal("red", AlertService.LevelOf("黑色暴雨警告信號"));
        Assert.Null(AlertService.LevelOf("nothing"));
    }

    // ---- 11 ----

    [Fact]
    public void SourcesFor()
    {
        Assert.Equal(["cn-cma-xx"], AlertSources.For(23.13, 113.27).Select(s => s.Id).ToArray());
        Assert.Equal(["hk-hko-xx"], AlertSources.For(22.30, 114.17).Select(s => s.Id).ToArray());

        var shenzhen = AlertSources.For(22.54, 114.05).Select(s => s.Id).ToArray();
        Assert.Contains("cn-cma-xx", shenzhen);
        Assert.DoesNotContain("hk-hko-xx", shenzhen);

        Assert.Contains("de-dwd-en", AlertSources.For(52.52, 13.40).Select(s => s.Id));
        Assert.Empty(AlertSources.For(0, -150));
        // by the country, not a rectangle: Russia's would cover Xinjiang, the US one Ottawa
        Assert.Equal(["cn-cma-xx"], AlertSources.For(43.83, 87.62).Select(s => s.Id).ToArray());
        Assert.DoesNotContain("us-noaa-nws-en", AlertSources.For(45.42, -75.70).Select(s => s.Id));
        Assert.Contains("us-noaa-nws-en", AlertSources.For(18.47, -66.11).Select(s => s.Id));   // San Juan, Puerto Rico
        // services registered under another country's code or name go where they warn: WMO's "VI" is Viet Nam (ISO's
        // US Virgin Islands), the British Virgin Islands' service is registered under GB, Curaçao's also serves Sint Maarten
        Assert.Contains("vi-nchmf-xx", AlertSources.For(21.03, 105.85).Select(s => s.Id));      // Hanoi
        Assert.Equal(["us-noaa-nws-en"], AlertSources.For(18.34, -64.93).Select(s => s.Id).ToArray());   // Charlotte Amalie, USVI
        Assert.Contains("uk-bviddm-en", AlertSources.For(18.43, -64.62).Select(s => s.Id));     // Road Town, BVI
        Assert.DoesNotContain("uk-bviddm-en", AlertSources.For(51.51, -0.13).Select(s => s.Id));   // London
        Assert.Contains("cw-meteo-en", AlertSources.For(18.03, -63.05).Select(s => s.Id));      // Philipsburg, Sint Maarten
    }

    [Fact]
    public void CountriesNear()
    {
        Assert.Equal(["cn"], Geo.Countries.Near(43.83, 87.62));
        Assert.Contains("mo", Geo.Countries.Near(22.19, 113.54));   // smaller than a cell: found by the neighbourhood
        Assert.Contains("us", Geo.Countries.Near(49.0, -100.0));     // on the border: both sides
        Assert.Contains("ca", Geo.Countries.Near(49.0, -100.0));
        Assert.Contains("ru", Geo.Countries.Near(65.0, 179.99));     // across 180 degrees
        Assert.Contains("mv", Geo.Countries.Near(4.175, 73.51));     // Male, Maldives
        Assert.Empty(Geo.Countries.Near(0, -150));
    }

    // ---- 12 ----

    [Fact]
    public void Applies()
    {
        var source = new AlertSource("x", "X", "xx", "polygon", [], []);

        var square = Alert("p", areas: [Area((0, 0), (0, 2), (2, 2), (2, 0))]);
        Assert.True(AlertService.Applies(source, square, 1, 1, []));
        Assert.False(AlertService.Applies(source, square, 3, 3, []));

        var circle = Alert("c", areas: [Circle(10, 10, 50)]);
        Assert.True(AlertService.Applies(source, circle, 10.1, 10.1, []));
        Assert.False(AlertService.Applies(source, circle, 11, 11, []));
    }

    // ---- 13 ----

    [Fact]
    public async Task FetchChina()
    {
        var before = Tr.Current.Code;
        try
        {
            Tr.Use("zh-Hans");
            var http = new FakeAlertHttp();
            var service = new AlertService(http, null, new FixedClock(FetchTime), AlertSources.All);

            var youyu = await service.FetchAsync(39.99, 112.47);
            var alert = Assert.Single(youyu.Alerts);
            Assert.Equal("道路结冰橙色预警", alert.Title);
            Assert.Empty(youyu.Errors);
            Assert.Equal(["cn-cma-xx"], youyu.Sources);
            Assert.Equal(1, http.Count("cn-cma-xx/rss.xml"));
            Assert.Equal(1, http.Count("6c266f7aa296c6be81ede774edbd7df5"));

            // Dongtou: the only document fetched for it is a cancel
            Assert.Empty((await service.FetchAsync(27.84, 121.15)).Alerts);

            // the feed is reused for four minutes and the CAP document is cached
            var requests = http.Requests.Count;
            Assert.Equal("道路结冰橙色预警", Assert.Single((await service.FetchAsync(39.99, 112.47)).Alerts).Title);
            Assert.Equal(requests, http.Requests.Count);
            Assert.Equal(1, http.Count("cn-cma-xx/rss.xml"));
            Assert.Equal(1, http.Count("6c266f7aa296c6be81ede774edbd7df5"));
        }
        finally { Tr.Use(before); }
    }

    // ---- 14 ----

    [Fact]
    public void NwsParse()
    {
        var source = AlertSources.All.Single(s => s.Id == "us-noaa-nws-en");
        var now = Ms(2026, 12, 10, 13, 0, 0);

        using var document = JsonDocument.Parse(File.ReadAllBytes(Fixture("nws-point.json")));
        var alert = Assert.Single(AlertService.ParseNws(source, document.RootElement.Clone(), now));
        Assert.Equal("Flood Warning", alert.Title);
        Assert.Equal("Severe", alert.Severity);
        Assert.Equal("orange", alert.Level);

        (string Severity, string Level)[] levels =
            [("Extreme", "red"), ("Severe", "orange"), ("Moderate", "yellow"), ("Minor", "blue")];
        foreach (var (severity, level) in levels)
        {
            var jsonText = """
                {"features":[{"properties":{"id":"x","event":"Flood Warning","severity":"SEVERITY",
                "status":"Actual","messageType":"Alert","expires":"2027-01-01T00:00:00+00:00"}}]}
                """.Replace("SEVERITY", severity);
            using var json = JsonDocument.Parse(jsonText);
            Assert.Equal(level, Assert.Single(AlertService.ParseNws(source, json.RootElement.Clone(), now)).Level);
        }
    }

    // ---- 15 ----

    [Fact]
    public async Task NwsOutsideCoverage()
    {
        var service = new AlertService(new NotFoundAlertHttp(), new BadRequestWeatherHttp(),
            new FixedClock(FetchTime), AlertSources.All);
        var result = await service.FetchAsync(43.65, -79.38);

        var nws = AlertSources.All.Single(s => s.Id == "us-noaa-nws-en");
        Assert.DoesNotContain(nws.Id, result.FailedSources);
        Assert.DoesNotContain(result.Errors, e => e.Contains(nws.Name, StringComparison.Ordinal));
    }

    // ---- fakes, all offline ----

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeAlertHttp : IAlertHttp
    {
        public List<string> Requests { get; } = [];

        public Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token)
        {
            lock (Requests) Requests.Add(url);
            return Task.FromResult(Respond(url));
        }

        public int Count(string part)
        {
            lock (Requests) return Requests.Count(u => u.Contains(part, StringComparison.Ordinal));
        }

        private static AlertResponse Respond(string url) =>
            url.EndsWith("cn-cma-xx/rss.xml", StringComparison.Ordinal)
                ? new(HttpStatusCode.OK, FixtureBytes("cma-rss.xml"), null)
                : url.Contains("6c266f7aa296c6be81ede774edbd7df5", StringComparison.Ordinal)
                    ? new(HttpStatusCode.OK, FixtureBytes("cma-update.xml"), null)
                    : url.Contains("cf9bcae35ae7da200fc414f692bcf8fe", StringComparison.Ordinal)
                        ? new(HttpStatusCode.OK, FixtureBytes("cma-cancel.xml"), null)
                        : new(HttpStatusCode.NotFound, [], null);
    }

    private sealed class NotFoundAlertHttp : IAlertHttp
    {
        public Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token) =>
            Task.FromResult(new AlertResponse(HttpStatusCode.NotFound, [], null));
    }

    private sealed class BadRequestWeatherHttp : IWeatherHttp
    {
        public Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null) =>
            Task.FromResult(new WeatherResponse(HttpStatusCode.BadRequest, default));
    }
}
