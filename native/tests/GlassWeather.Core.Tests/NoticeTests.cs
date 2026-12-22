using System.Text.Json;
using GlassWeather.Core.Notify;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class NoticeTests
{
    private const long Now = 1_797_955_200_000, Min = 60_000, Hour = 60 * Min;

    private static object Alert(string level, string type = "rainstorm", string id = "a", long expires = Now + 6 * Hour) =>
        new { id, source = "cn", type, level, title = type + level, expires };

    private static JsonElement Result(object[]? alerts = null, string cat = "clear", string catFrom = "vote", object? minutely = null,
        object[]? hourly = null, long updatedAt = Now) =>
        WeatherJson.ToJson(new { updatedAt, current = new { cat, catFrom }, alerts = alerts ?? [], minutely, hourly = hourly ?? [] });

    private static object Minutes(int dry, double mm, int wet = 24, string type = "rain") => new
    {
        items = Enumerable.Range(0, 24).Select(i => new { t = Now + i * 5 * Min, precip = i >= dry && i < dry + wet ? mm : 0, type }).ToArray()
    };

    private static object[] Hours(int first, double pop, string cat = "rain") =>   // the fields fusion gives an hour
        [.. Enumerable.Range(0, 12).Select(i => (object)new { t = Now + i * Hour, cat = i >= first ? cat : "overcast", pop = i >= first ? pop : 10 })];

    private static IReadOnlyList<Notice> Next(JsonElement r, NoticeState s, long now = Now, int hour = 14, string place = "home") =>
        WeatherNotices.Next(r, place, s, now, hour);

    [Fact]
    public void WarnsOnceAndAgainOnlyWhenTheLevelRises()
    {
        var s = new NoticeState();
        Assert.Empty(Next(Result([Alert("yellow"), Alert("blue", "wind")]), s));
        Assert.Equal(NoticeKind.Alert, Assert.Single(Next(Result([Alert("orange")]), s)).Kind);
        Assert.Empty(Next(Result([Alert("orange", id: "sent again")]), s));
        Assert.Equal("red", Assert.Single(Next(Result([Alert("red", id: "b")]), s)).Item.Text("level"));
        Assert.Empty(Next(Result([Alert("orange", id: "c")]), s));   // lowered
        Assert.Empty(Next(Result([Alert("red", "wind", expires: Now - 1)]), s));
    }

    [Fact]
    public void SeveralNewWarningsAreOneNotice()
    {
        var n = Assert.Single(Next(Result([Alert("orange", "wind"), Alert("red"), Alert("orange", "snow"), Alert("yellow", "fog")]), new()));
        Assert.Equal(("red", 2), (n.Item.Text("level"), n.More));
    }

    [Fact]
    public void AtNightOnlyRedAndTheRestInTheMorning()
    {
        var s = new NoticeState();
        var both = Result([Alert("orange", "wind"), Alert("red")]);
        Assert.Equal(("red", 0), (Next(both, s, hour: 23)[0].Item.Text("level"), 0));
        Assert.Empty(Next(both, s, hour: 6));
        Assert.Equal("wind", Assert.Single(Next(both, s, hour: 7)).Item.Text("type"));
    }

    [Fact]
    public void ForgetsAWarningTwelveHoursAfterItEnded()
    {
        var s = new NoticeState();
        var a = Result([Alert("orange", expires: Now + 90 * Hour)]);
        Assert.Single(Next(a, s));
        Assert.Empty(Next(Result(updatedAt: Now + 5 * Hour), s, Now + 5 * Hour));
        Assert.Empty(Next(a.With(("updatedAt", Now + 6 * Hour)), s, Now + 6 * Hour));
        Assert.Empty(Next(Result(updatedAt: Now + 19 * Hour), s, Now + 19 * Hour));
        Assert.Single(Next(a.With(("updatedAt", Now + 20 * Hour)), s, Now + 20 * Hour));
    }

    [Theory]
    [InlineData(4, 0.1, 24, true)]     // in 20 minutes, 0.6 mm in the half hour
    [InlineData(6, 0.1, 24, true)]     // in 30 minutes
    [InlineData(7, 0.1, 24, false)]    // later than that
    [InlineData(4, 0.05, 24, false)]   // too little
    [InlineData(4, 2.0, 1, false)]     // a single stray 5 minutes
    public void MinuteDataSaysWhenItStarts(int dry, double mm, int wet, bool said) =>
        Assert.Equal(said, Next(Result(minutely: Minutes(dry, mm, wet)), new()).Any(n => n.Kind == NoticeKind.RainSoon));

    [Fact]
    public void RainAboutToStartIsNotRainYet()
    {
        // Fusion/Nowcast already shows rain when the minutes have it within 10 minutes
        Assert.Single(Next(Result(cat: "rain", catFrom: "nowcast", minutely: Minutes(2, 0.3)), new()));
        Assert.Empty(Next(Result(cat: "rain", catFrom: "nowcast", minutely: Minutes(0, 0.3)), new()));
        Assert.Empty(Next(Result(cat: "rain", minutely: Minutes(2, 0.3)), new()));
    }

    [Theory]
    [InlineData(2, 70, "rain", true)]
    [InlineData(4, 70, "snow", true)]
    [InlineData(5, 70, "rain", false)]       // beyond four hours
    [InlineData(2, 69, "rain", false)]       // not likely enough
    [InlineData(2, 70, "overcast", false)]   // the sources do not agree
    public void HourlyForecastSaysInTheNextHours(int first, double pop, string cat, bool said) =>
        Assert.Equal(said, Next(Result(hourly: Hours(first, pop, cat)), new()).Any(n => n.Kind == NoticeKind.RainLater));

    [Fact]
    public void MinuteDataReplacesTheHourlyRule() =>
        Assert.Empty(Next(Result(minutely: Minutes(24, 0), hourly: Hours(1, 90)), new()));

    [Fact]
    public void RainIsNotRepeatedNorSaidAtNightOrBetweenShowers()
    {
        var s = new NoticeState();
        JsonElement At(long t, string cat = "clear") => Result(cat: cat, hourly: [new { t = t + Hour, cat = "rain", pop = 80 }], updatedAt: t);
        Assert.Empty(Next(At(Now), s, hour: 22));
        Assert.Single(Next(At(Now), s));
        Assert.Empty(Next(At(Now + 11 * Hour), s, Now + 11 * Hour));
        Assert.Single(Next(At(Now + 13 * Hour), s, Now + 13 * Hour));
        s = new();
        Assert.Empty(Next(At(Now, "lightRain"), s));
        Assert.Empty(Next(At(Now + Hour), s, Now + Hour));
        Assert.Single(Next(At(Now + 3 * Hour), s, Now + 3 * Hour));
    }

    [Fact]
    public void OldResultsSayNothingAndANewHomeStartsAfresh()
    {
        var s = new NoticeState();
        Assert.Empty(Next(Result([Alert("red")], updatedAt: Now - 3 * Hour), s));
        Assert.Single(Next(Result([Alert("red")]), s));
        Assert.Single(Next(Result([Alert("red")]), s, place: "other"));
    }

    [Fact]
    public async Task RemembersAcrossARestart()
    {
        var dir = Directory.CreateTempSubdirectory("gw-notices-").FullName;
        try
        {
            Assert.Empty(NoticeState.Load(dir).Alerts);
            var s = new NoticeState();
            Next(Result([Alert("orange")], hourly: Hours(1, 80)), s);
            await s.SaveAsync(dir);
            Assert.Empty(Next(Result([Alert("orange")], hourly: Hours(1, 80)), NoticeState.Load(dir)));
            File.WriteAllText(Path.Combine(dir, "notices.json"), "{ broken");
            Assert.Equal(0, NoticeState.Load(dir).RainAt);
        }
        finally { Directory.Delete(dir, true); }
    }
}
