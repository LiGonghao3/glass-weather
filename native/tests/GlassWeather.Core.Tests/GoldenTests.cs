using System.Net;
using System.Text.Json;
using GlassWeather.Core.Fusion;
using GlassWeather.Core.Providers;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

public sealed class GoldenTests
{
    private static readonly long Now = DateTimeOffset.Parse("2026-11-19T06:00:00Z").ToUnixTimeMilliseconds();
    private static readonly JsonElement[] Cases = Read("golden", "weather.json").Get("cases").Rows().ToArray();
    private static readonly WeatherFusion Fusion = new(FusionPriors.LoadDefault());
    private static readonly ProviderRegistry Registry = new(new FixtureHttp(default));

    public static IEnumerable<object[]> Scenarios() => Cases.Select((scenario, index) =>
        new object[] { index, scenario.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task MatchesNode(int index, string scenario)
    {
        foreach (var call in Cases[index].Get("calls").Rows())
        {
            var args = call.Get("inputs").Rows().Select(input => input.Text("fixture") is { } fixture
                ? Read("fixtures", fixture) : input.GetProperty("value")).ToArray();
            var operation = call.GetProperty("operation").GetString()!;
            var result = await Replay(operation, args);
            AssertJson(call.GetProperty("expected"), result, scenario + " / " + operation);
        }
    }

    private static async Task<JsonElement> Replay(string op, JsonElement[] a)
    {
        long Time(int i) => i < a.Length && a[i].Num() is { } n ? (long)n : Now;
        string? Text(int i) => i < a.Length ? a[i].Text() : null;
        double? Number(int i) => i < a.Length ? a[i].Num() : null;
        return op switch
        {
            "fusion/fuse.fuse" => ToJson(Fusion.Fuse(a[0].Rows(), new(a[1].Epoch("now") ?? Now,
                (int)(a[1].Num("tzOffset") ?? 0), a[1].Get("userWeights"), a[1].Num("elevation"), a[1].NonEmpty("obsWeighting")))),
            "fusion/fuse.fuseNumber" => ToJson(WeatherFusion.FuseNumber(a[0].Rows().Select(v =>
                new NumberVote(v.Num("v"), v.Num("w") ?? 0, v.Text("s"))), Text(1)!)),
            "fusion/fuse.staleFactor" => ToJson(WeatherFusion.StaleFactor(Number(0), Text(1) == "current")),
            "fusion/nowcast.applyNowcast" => Nowcast.Apply(a[0], a[1], Time(2)),
            "providers/hko.parseRhrread" => HongKongObservatory.ParseReadings(a[0], Time(1)),
            "providers/hko.parseFnd" => ToJson(HongKongObservatory.ParseForecast(a[0])),
            "providers/hko.hkoIconToCat" => ToJson(HongKongObservatory.IconToCategory(Number(0))),
            "providers/hko.psrToPop" => ToJson(HongKongObservatory.PsrToPop(Text(0))),
            "providers/nws.parseHourly" => ToJson(NationalWeatherService.ParseHourly(a[0])),
            "providers/nws.aggregateDaily" => ToJson(NationalWeatherService.AggregateDaily(a[0].Rows(), (int)Number(1)!.Value)),
            "providers/nws.parseStations" => ToJson(NationalWeatherService.ParseStations(a[0])),
            "providers/nws.parseLatest" => NationalWeatherService.ParseLatest(a[0], Time(1)),
            "providers/nws.compassToDeg" => ToJson(NationalWeatherService.CompassToDegrees(Text(0))),
            "providers/nws.parseWindSpeed" => ToJson(NationalWeatherService.ParseWindSpeed(Text(0))),
            "providers/nws.shortForecastToCat" => ToJson(NationalWeatherService.ForecastCategory(Text(0))),
            "providers/nws.shortForecastToDetail" => ToJson(NationalWeatherService.ForecastDetail(Text(0))),
            "providers/nws.haversineKm" => ToJson(NationalWeatherService.StationDistance(Coords(a[0]), Coords(a[1]))),
            "providers/brightsky.parseCurrent" => BrightSky.ParseCurrent(a[0], Time(1)),
            "providers/brightsky.parseWeather" => ToJson(BrightSky.ParseWeather(a[0])),
            "providers/brightsky.aggregateDaily" => ToJson(BrightSky.AggregateDaily(a[0].Rows(), (int)Number(1)!.Value)),
            "providers/brightsky.brightskyIconToCat" => ToJson(BrightSky.IconToCategory(Text(0), Text(1))),
            "providers/brightsky.brightskyDetail" => ToJson(BrightSky.Detail(Text(0), Text(1))),
            "providers/registry.localProvidersFor" => SelectLocal(a[0], a[1]),
            "providers/registry.publicInfo" => ToJson(Registry.PublicInfo(a[0])),
            "providers/openmeteo.modelsFor" => ToJson(OpenMeteo.Select(Coords(a[0]))),
            "providers/metar.parseMetar" => Metar.Parse(a[0], Time(1)),
            "providers/metar.metarToCat" => ToJson(Metar.ToCategory(Text(0), Text(1))),
            "providers/metar.metarToDetail" => ToJson(Metar.ToDetail(Text(0))),
            "providers/metar.rhFrom" => ToJson(Metar.RelativeHumidity(Number(0), Number(1))),
            "codes.fromWmo" => ToJson(WeatherCodes.FromWmo(Number(0))),
            "codes.detailFromWmo" => ToJson(WeatherCodes.DetailFromWmo(Number(0))),
            "codes.detailFromQWeather" => ToJson(WeatherCodes.DetailFromQWeather(Number(0))),
            "codes.fromQWeather" => ToJson(WeatherCodes.FromQWeather(Number(0), a.Length > 1 ? Text(1) : null)),
            "fusion/fuse.fuseDetail" => ToJson(WeatherFusion.FuseDetail(a[0].Rows().Select(v => (v.Text("cat"), v.NonEmpty("detail"), v.Num("w") ?? 0)), Text(1))),
            "fusion/fuse.fuseCategory" => ToJson(WeatherFusion.FuseCategory(a[0].Rows().Select(v => (v.Text("cat"), v.Num("w") ?? 0)),
                Number(1) ?? 0.4)),
            "fusion/today.restOfToday" => ToJson(Today.Rest(a[0].Rows().ToArray(), a[1].Epoch("now") ?? Now, (int)(a[1].Num("tzOffset") ?? 0))),
            "codes.restOfDayCat" => ToJson(WeatherCodes.RestOfDayCategory(a[0].Rows().ToArray(), (int)(Number(1) ?? 0))),
            "codes.dailyCat" => ToJson(WeatherCodes.DailyCategory(a[0].Rows(), Text(1), (int)(Number(2) ?? 0))),
            "providers/owm.owmToCat" => ToJson(OpenWeatherMap.ToCategory(Number(0))),
            "providers/owm.parseCurrent" => OpenWeatherMap.ParseCurrent(a[0]),
            "providers/owm.parseForecast" => OpenWeatherMap.ParseForecast(a[0], Number(1)),
            "providers/tomorrow.tomorrowToCat" => ToJson(Tomorrow.ToCategory(Number(0))),
            "providers/tomorrow.parseForecast" => Tomorrow.ParseForecast(a[0], (int)(Number(1) ?? 0), Time(2)),
            "providers/weatherapi.weatherApiToCat" => ToJson(WeatherApi.ToCategory(Number(0))),
            "providers/weatherapi.parseForecast" => WeatherApi.ParseForecast(a[0]),
            "providers/metar.metarWet" => ToJson(Metar.Wet(a.Length > 0 ? a[0] : default)),
            "provider.fetch" => await Fetch(a),
            _ => throw new InvalidOperationException("Unmapped operation " + op)
        };
    }

    private static JsonElement SelectLocal(JsonElement coords, JsonElement config)
    {
        var selected = Registry.Select(Coords(coords), config);
        Assert.All(selected.Use, p => Assert.NotNull(p.Fetch));
        return ToJson(new { use = selected.Use.Select(p => p.Id), na = selected.Na });
    }

    private static async Task<JsonElement> Fetch(JsonElement[] args)
    {
        var http = new FixtureHttp(args[^1]);
        var coords = Coords(args[1]);
        var now = (long)args[2].GetDouble();
        var result = args[0].Text() switch
        {
            "HKO full fetch" => await new HongKongObservatory(http).FetchAsync(coords, now, default),
            "NWS full fetch" => await new NationalWeatherService(http).FetchAsync(coords, now, default),
            "Bright Sky full fetch" => await new BrightSky(http).FetchAsync(coords, now, default),
            "METAR full fetch" => await new Metar(http).FetchAsync(coords, now, default),
            "Open-Meteo full fetch" => ToJson(await new OpenMeteo(http).FetchModelsAsync(
                args[3].Rows().Select(k => k.GetString()!).ToArray(), coords, now, default)),
            "QWeather full forecast" => await new QWeather(http).FetchForecastAsync(new("fixtures.invalid", "fixture-key"),
                coords, args[3].GetInt32(), now, default),
            "QWeather minutely" => await new QWeather(http).FetchMinutelyAsync(new("fixtures.invalid", "fixture-key"),
                coords, now, default),
            "QWeather air quality" => await new QWeather(http).FetchAirAsync(new("fixtures.invalid", "fixture-key"),
                coords, default),
            _ => throw new InvalidOperationException("Unmapped provider " + args[0].Text())
        };
        Assert.Equal(args[^1].GetArrayLength(), http.RequestCount);
        return result;
    }

    private static Coordinates Coords(JsonElement value) => new(value.GetProperty("lat").GetDouble(), value.GetProperty("lon").GetDouble());

    private sealed class FixtureHttp(JsonElement requests) : IWeatherHttp
    {
        private int requestCount;
        public int RequestCount => requestCount;

        public Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            var match = requests.Rows().FirstOrDefault(r => url.Contains(r.Text("contains")!, StringComparison.Ordinal));
            Assert.True(match.HasValue(), "Unexpected fixture request " + url);
            if (url.StartsWith("https://fixtures.invalid/", StringComparison.Ordinal))
                Assert.Equal("fixture-key", headers!["X-QW-Api-Key"]);
            Interlocked.Increment(ref requestCount);
            return Task.FromResult(new WeatherResponse(HttpStatusCode.OK, match.Text("fixture") is { } fixture
                ? Read("fixtures", fixture) : match.GetProperty("body")));
        }
    }

    private static JsonElement Read(string folder, string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, folder, name)));
        return doc.RootElement.Clone();
    }

    private static void AssertJson(JsonElement expected, JsonElement actual, string path)
    {
        Assert.True(expected.ValueKind == actual.ValueKind, $"{path}: expected {expected.ValueKind}, got {actual.ValueKind}");
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = expected.EnumerateObject().ToArray();
                Assert.True(fields.Length == actual.EnumerateObject().Count(), $"{path}: expected fields [{string.Join(", ",
                    fields.Select(f => f.Name))}], got [{string.Join(", ", actual.EnumerateObject().Select(f => f.Name))}]");
                foreach (var field in fields)
                {
                    Assert.True(actual.TryGetProperty(field.Name, out var value), $"{path}.{field.Name} is missing");
                    AssertJson(field.Value, value, path + "." + field.Name);
                }
                break;
            case JsonValueKind.Array:
                Assert.True(expected.GetArrayLength() == actual.GetArrayLength(),
                    $"{path}: expected {expected.GetArrayLength()} items, got {actual.GetArrayLength()}");
                for (var i = 0; i < expected.GetArrayLength(); i++) AssertJson(expected[i], actual[i], $"{path}[{i}]");
                break;
            case JsonValueKind.Number:
                var wanted = expected.GetDouble();
                var observed = actual.GetDouble();
                Assert.True(Math.Abs(wanted - observed) <= 1e-9, $"{path}: expected {wanted:R}, got {observed:R}");
                break;
            case JsonValueKind.String:
                Assert.True(expected.GetString() == actual.GetString(), $"{path}: expected {expected.GetString()}, got {actual.GetString()}");
                break;
        }
    }
}
