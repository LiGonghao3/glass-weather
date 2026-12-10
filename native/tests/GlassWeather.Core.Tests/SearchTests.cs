using System.Globalization;
using System.Net;
using System.Text.Json;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Text;
using Xunit;

namespace GlassWeather.Core.Tests;

[Collection("Tr")]
public sealed class SearchTests
{
    private static readonly QWeatherCredentials Credentials = new("fixtures.invalid", "k");

    // OpenStreetMap fixtures: Nominatim jsonv2 and Photon, as the services really answer
    private const string NominatimOne = """
        [{"lat":"39.99","lon":"116.30","name":"北京大学","display_name":"北京大学, 颐和园路, 海淀区, 北京市, 中国","category":"amenity","type":"university","address":{"road":"颐和园路","city_district":"海淀区","country":"中国"}}]
        """;

    private const string PhotonOne = """
        {"features":[{"geometry":{"coordinates":[116.30,39.99]},"properties":{"name":"北京大学医学部","osm_key":"amenity","osm_value":"university","city":"北京市","country":"中国"}}]}
        """;

    private const string QWeatherTwoCities = """
        {"code":"200","location":[{"name":"北京","lat":"39.90","lon":"116.40","adm2":"北京","adm1":"北京市","country":"中国"},{"name":"海淀","lat":"39.96","lon":"116.30","adm2":"海淀区","adm1":"北京市","country":"中国"}]}
        """;

    private const string OpenMeteoThree = """
        {"results":[{"name":"Tokyo Tower","latitude":35.68,"longitude":139.69,"feature_code":"PPL","admin1":"Tokyo","country":"Japan"},{"name":"Kyoto","latitude":35.68,"longitude":139.69,"feature_code":"PPLA2","admin1":"Kyoto","country":"Japan"},{"name":"Tokyo","latitude":35.68,"longitude":139.69,"feature_code":"PPLC","admin1":"Tokyo","country":"Japan"}]}
        """;

    [Fact]
    public void NormalizeFoldsCaseWidthPunctuationSpacesAndTraditionalCharacters()
    {
        Assert.Equal("北京大学新燕园校区", PlaceRanking.Normalize("北京大学（新燕园校区）"));
        Assert.Equal("empirestatebuilding", PlaceRanking.Normalize(" Empire State, Building "));
        Assert.Equal("abc1", PlaceRanking.Normalize("ＡＢＣ１"));
        Assert.Equal("东京铁塔", PlaceRanking.Normalize("東京鐵塔"));
        Assert.Equal("台北", PlaceRanking.Normalize("臺北"));
        Assert.Equal("", PlaceRanking.Normalize(null));
    }

    [Fact]
    public void ScoreFollowsNameAndAddressMatchTiers()
    {
        // 4: the name is the query
        Assert.Equal(4.0, PlaceRanking.Score("北京大学", Place("北京大学", "")));

        // 3.5: the name starts with the query
        Assert.Equal(3.5, PlaceRanking.Score("北京大学", Place("北京大学（新燕园校区）", "")));

        // 3.3: several words, the name is the longest word and the address holds the others
        Assert.Equal(3.3, PlaceRanking.Score("上海 万科城市花园",
            Place("万科城市花园", "闵行区 · 上海市 · 中国")));

        // 3.1: several words, the name contains the longest word (and the address the rest)
        Assert.Equal(3.1, PlaceRanking.Score("上海 万科城市花园",
            Place("万科城市花园第三社区", "闵行区 · 上海市")));

        // 3.2: the query is the name plus words of its address (no space in the query)
        Assert.Equal(3.2, PlaceRanking.Score("上海万科城市花园",
            Place("万科城市花园", "闵行区 · 上海市 · 中国")));

        // 3: the name contains the query
        Assert.Equal(3.0, PlaceRanking.Score("北京大学", Place("国立北京大学", "")));

        // 2.5: the query's characters appear in the name in order (traditional name folded first)
        Assert.Equal(2.5, PlaceRanking.Score("东京塔", Place("東京鐵塔", "")));

        // 1 + len(name) / len(query): the name is only part of the query
        Assert.Equal(1.5, PlaceRanking.Score("北京大学", Place("北京", "")));

        // otherwise shared characters / query length: 2 of 8
        Assert.Equal(2.0 / 8.0, PlaceRanking.Score("清华大学附属中学", Place("大学城", "")));

        // empty name or empty query
        Assert.Equal(0.0, PlaceRanking.Score("北京大学", Place("", "")));
        Assert.Equal(0.0, PlaceRanking.Score("", Place("北京大学", "")));
    }

    [Fact]
    public void RankOrdersByScoreWithoutDroppingOrReorderingTies()
    {
        var places = new[]
        {
            Place("国立北京大学", "", 0, 0),   // 3
            Place("北京大学", "", 1, 1),       // 4
            Place("第一北京大学", "", 2, 2),   // 3, tied with the first
            Place("北京", "", 3, 3),           // 1.5
            Place("上海", "", 4, 4),           // 0
            Place("北京大学", "", 5, 5)        // 4, tied with the second
        };

        var ranked = PlaceRanking.Rank("北京大学", places);

        Assert.Equal(places.Length, ranked.Count);
        Assert.Equal(new[] { "北京大学", "北京大学", "国立北京大学", "第一北京大学", "北京", "上海" },
            ranked.Select(p => p.Name));
        // equal scores keep the input order and every item is the very same object
        Assert.Same(places[1], ranked[0]);
        Assert.Same(places[5], ranked[1]);
        Assert.Same(places[0], ranked[2]);
        Assert.Same(places[2], ranked[3]);
        Assert.Same(places[3], ranked[4]);
        Assert.Same(places[4], ranked[5]);
    }

    [Fact]
    public void DedupeKeepsFirstOfCloseContainingNamesButKeepsDistinctPlaces()
    {
        // ~100 m apart, "海珠" is contained in "海珠区" → the first one stays
        var samePlace = PlaceRanking.Dedupe(new[]
        {
            Place("海珠", "", 23.100, 113.300),
            Place("海珠区", "", 23.1005, 113.301)
        });
        var kept = Assert.Single(samePlace);
        Assert.Equal("海珠", kept.Name);

        // a tower and its metro station are close but unrelated → both stay
        var distinct = PlaceRanking.Dedupe(new[]
        {
            Place("广州塔", "", 23.100, 113.320),
            Place("赤岗塔", "", 23.1005, 113.321)
        });
        Assert.Equal(new[] { "广州塔", "赤岗塔" }, distinct.Select(p => p.Name));

        // the same name 0.01° apart is beyond the ~300 m window → both stay
        var farApart = PlaceRanking.Dedupe(new[]
        {
            Place("海珠", "", 23.10, 113.30),
            Place("海珠", "", 23.11, 113.30)
        });
        Assert.Equal(2, farApart.Count);
    }

    [Fact]
    public void OsmKindAndGeoNamesKindLabelFeatures()
    {
        Assert.Equal("university", PlaceRanking.OsmKind("amenity", "university"));
        Assert.Equal("school", PlaceRanking.OsmKind("amenity", "school"));
        Assert.Equal("housingEstate", PlaceRanking.OsmKind("landuse", "residential"));
        Assert.Equal("residentialBuilding", PlaceRanking.OsmKind("building", "apartments"));
        Assert.Equal("building", PlaceRanking.OsmKind("building", "yes"));
        Assert.Equal("city", PlaceRanking.OsmKind("place", "city"));
        Assert.Equal("village", PlaceRanking.OsmKind("place", "village"));
        Assert.Equal("admin", PlaceRanking.OsmKind("boundary", "administrative"));
        Assert.Equal("station", PlaceRanking.OsmKind("railway", "station"));
        Assert.Equal("airport", PlaceRanking.OsmKind("aeroway", "aerodrome"));
        Assert.Equal("attraction", PlaceRanking.OsmKind("tourism", "attraction"));
        Assert.Equal("park", PlaceRanking.OsmKind("leisure", "park"));
        Assert.Equal("tower", PlaceRanking.OsmKind("man_made", "tower"));
        Assert.Null(PlaceRanking.OsmKind("unknown_key", "value"));

        Assert.Equal("city", PlaceRanking.GeoNamesKind("PPLC"));
        Assert.Equal("town", PlaceRanking.GeoNamesKind("PPL"));
        Assert.Equal("admin", PlaceRanking.GeoNamesKind("ADM2"));
        Assert.Null(PlaceRanking.GeoNamesKind(null));
    }

    [Fact]
    public async Task SearchOsmAsyncMergesNominatimThenPhotonAndToleratesOneFailure()
    {
        static bool IsNominatim(string url) =>
            url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal);
        static bool IsPhoton(string url) =>
            url.StartsWith("https://photon.komoot.io/api/?", StringComparison.Ordinal);

        var http = new FixtureHttp(url => IsNominatim(url) ? Ok(NominatimOne)
            : IsPhoton(url) ? Ok(PhotonOne)
            : Unexpected(url));
        var merged = await new PlaceSearch(http).SearchOsmAsync("北京大学", CancellationToken.None);

        Assert.Equal(2, merged.Count);
        Assert.Equal("北京大学", merged[0].Name);
        Assert.Equal(39.99, merged[0].Lat);
        Assert.Equal(116.30, merged[0].Lon);
        Assert.Equal("OSM", merged[0].Source);
        Assert.Equal("university", merged[0].Kind);
        Assert.Equal("北京大学医学部", merged[1].Name);
        Assert.Equal("OSM", merged[1].Source);
        Assert.Equal("university", merged[1].Kind);

        // Nominatim answers HTTP 500 → Photon's results alone
        var nominatim500 = new FixtureHttp(url => IsNominatim(url) ? Status(HttpStatusCode.InternalServerError)
            : IsPhoton(url) ? Ok(PhotonOne)
            : Unexpected(url));
        var photonOnly = await new PlaceSearch(nominatim500).SearchOsmAsync("北京大学", CancellationToken.None);
        Assert.Single(photonOnly);
        Assert.Equal("北京大学医学部", photonOnly[0].Name);
        Assert.Equal("OSM", photonOnly[0].Source);
        Assert.Equal("university", photonOnly[0].Kind);

        // Nominatim throws → Photon's results alone
        var nominatimThrows = new FixtureHttp(url => IsNominatim(url) ? throw new HttpRequestException("fixture offline")
            : IsPhoton(url) ? Ok(PhotonOne)
            : Unexpected(url));
        var photonOnlyAgain = await new PlaceSearch(nominatimThrows).SearchOsmAsync("北京大学", CancellationToken.None);
        Assert.Single(photonOnlyAgain);
        Assert.Equal("北京大学医学部", photonOnlyAgain[0].Name);

        // both answer HTTP 500 → the search reports it cannot reach OpenStreetMap
        var both500 = new FixtureHttp(_ => Status(HttpStatusCode.InternalServerError));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new PlaceSearch(both500).SearchOsmAsync("北京大学", CancellationToken.None));
        Assert.Equal("OpenStreetMap 搜索不可用", error.Message);

        // both throw → the same InvalidOperationException
        var bothThrow = new FixtureHttp(_ => throw new HttpRequestException("fixture offline"));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new PlaceSearch(bothThrow).SearchOsmAsync("北京大学", CancellationToken.None));
    }

    [Fact]
    public async Task SearchAsyncRanksQWeatherAndOsmThenDedupesAndCapsAtTwelve()
    {
        // 30 rows in total: 2 QWeather cities + 8 Nominatim rows + 20 Photon features, one of them a duplicate
        var nominatimRows = new List<(string Name, double Lat, double Lon, string Category, string Type)>
        {
            ("北京大学", 39.99, 116.30, "amenity", "university")
        };
        for (var i = 1; i <= 7; i++)
            nominatimRows.Add(($"Zuerich{i}", 47.0 + i, 8.0 + i, "place", "village"));

        var photonRows = new List<(string Name, double Lon, double Lat, string Key, string Value)>
        {
            // a separate campus a few km from the main one (not within Dedupe's ~300 m window)
            ("北京大学医学部", 116.33, 40.02, "amenity", "university"),
            // the same place Nominatim returned, 0.001° away
            ("北京大学", 116.30, 39.991, "amenity", "university")
        };
        for (var i = 1; i <= 18; i++)
            photonRows.Add(($"ZuerichP{i}", 8.0 + i, 47.0 + i, "place", "village"));

        var http = new FixtureHttp(url =>
            url.StartsWith("https://fixtures.invalid/geo/v2/city/lookup?", StringComparison.Ordinal) ? Ok(QWeatherTwoCities)
            : url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal) ? Ok(NominatimBody(nominatimRows))
            : url.StartsWith("https://photon.komoot.io/api/?", StringComparison.Ordinal) ? Ok(PhotonBody(photonRows))
            : Unexpected(url));

        var results = await new WeatherClient(http).SearchAsync("北京大学", Credentials, CancellationToken.None);

        Assert.Equal(30, nominatimRows.Count + photonRows.Count + 2); // the fixture really holds 30 rows
        Assert.Equal(12, results.Count);
        Assert.Equal(new[] { "北京大学", "北京大学医学部", "北京", "海淀" },
            results.Take(4).Select(p => p.Name));
        Assert.Equal("OSM", results[0].Source);
        Assert.Equal("university", results[0].Kind);
        Assert.Equal("OSM", results[1].Source);
        Assert.Equal("university", results[1].Kind);
        Assert.Equal("和风", results[2].Source);
        Assert.Equal("admin", results[2].Kind);
        Assert.Equal("和风", results[3].Source);
        Assert.Equal("admin", results[3].Kind);
        // the duplicate 北京大学 that Photon returned is gone
        Assert.Single(results, p => p.Name == "北京大学");
        // no fallback needed when both OSM services answered
        Assert.DoesNotContain(http.Requests,
            url => url.StartsWith("https://geocoding-api.open-meteo.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchAsyncFallsBackToOpenMeteoWhenOtherServicesReturnNothing()
    {
        var http = new FixtureHttp(url =>
            url.StartsWith("https://fixtures.invalid/geo/v2/city/lookup?", StringComparison.Ordinal) ? Ok("""{"code":"200","location":[]}""")
            : url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal) ? Ok("[]")
            : url.StartsWith("https://photon.komoot.io/api/?", StringComparison.Ordinal) ? Ok("""{"features":[]}""")
            : url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal) ? Ok(OpenMeteoThree)
            : Unexpected(url));

        var results = await new WeatherClient(http).SearchAsync("Tokyo", Credentials, CancellationToken.None);

        // Open-Meteo's own order is Tokyo Tower, Kyoto, Tokyo; ranking puts the exact name first
        Assert.Equal(new[] { "Tokyo", "Tokyo Tower", "Kyoto" }, results.Select(p => p.Name));
        Assert.All(results, p => Assert.Equal("Open-Meteo", p.Source));
        Assert.Equal("city", results[0].Kind);
        Assert.Equal("town", results[1].Kind);
        Assert.Equal("city", results[2].Kind);
        Assert.Contains(http.Requests,
            url => url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal));
    }

    [Fact]
    public void CrossLanguageScoringAndDedupeMergeNamesAndOsmId()
    {
        var names = new Dictionary<string, string> { ["zh-Hans"] = "北京市", ["zh-Hant"] = "北京市", ["en"] = "Beijing", ["ja"] = "北京", ["ko"] = "베이징시" };
        var osm = new SearchPlace("Beijing", 39.906, 116.391, "China", "OSM", "admin", names, ["Beijing", "北京市", "Peking"], "R912940");
        var qw = new SearchPlace("Beijing", 39.905, 116.390, "Beijing · China", "和风", "admin");

        Assert.True(PlaceRanking.Score("北京", osm) >= 3.0);
        Assert.True(PlaceRanking.Score("베이징시", osm) >= 4.0);

        var deduped = PlaceRanking.Dedupe([qw, osm]);
        var kept = Assert.Single(deduped);
        Assert.Equal("和风", kept.Source);
        Assert.Equal("R912940", kept.OsmId);
        Assert.Equal("北京市", kept.Names!["zh-Hans"]);
    }

    [Fact]
    public void SlashNamesAndDisplayRulesRespectSearchVsCustomLocations()
    {
        Assert.Equal("东京都", PlaceNames.CleanSlashName("东京都/東京都", "zh-Hans"));
        Assert.Equal("東京都", PlaceNames.CleanSlashName("东京都/東京都", "zh-Hant"));
        Assert.Equal("纽约", PlaceNames.CleanSlashName("纽约;紐約", "zh-Hans"));
        Assert.Equal("紐約", PlaceNames.CleanSlashName("纽约;紐約", "zh-Hant"));
        Assert.Equal("大伦敦", PlaceNames.CleanSlashName("大倫敦;大伦敦", "zh-Hans"));
        Assert.Equal("大倫敦", PlaceNames.CleanSlashName("大倫敦;大伦敦", "zh-Hant"));
        Assert.Equal("A / B", PlaceNames.CleanSlashName("A / B", "en"));

        var names = new Dictionary<string, string> { ["zh-Hans"] = "海淀区", ["en"] = "Haidian District", ["ja"] = "海淀区" };
        var searchLoc = new WeatherLocation("1", "海淀区", 39.96, 116.30, Kind: "search", CustomName: false, Names: names);
        var customLoc = new WeatherLocation("2", "My Spot", 39.96, 116.30, Kind: "search", CustomName: true, Names: names);
        var coordLoc = new WeatherLocation("3", "海淀老家", 39.96, 116.30, Kind: "coord", CustomName: false, Names: names);

        Assert.Equal("Haidian District", searchLoc.DisplayName("en"));
        Assert.Equal("Haidian District", searchLoc.DisplayName("es"));   // Latin-script fallback to en when name:es is absent
        Assert.Equal("Haidian District", searchLoc.DisplayName("de"));
        Assert.Equal("Haidian District", searchLoc.DisplayName("fr"));
        Assert.Equal("海淀区", searchLoc.DisplayName("zh-Hant"));         // zh-Hant falls back to zh-Hans
        Assert.Equal("海淀区", searchLoc.DisplayName("ja"));
        Assert.Equal("My Spot", customLoc.DisplayName("es"));
        Assert.Equal("海淀老家", coordLoc.DisplayName("es"));
    }

    [Fact]
    public async Task OpenMeteoLocalizesScriptFallbackHitsViaGeoIdAndResolvesWithoutNominatim()
    {
        var http = new FixtureHttp(url =>
            url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal) && url.Contains("language=es", StringComparison.Ordinal)
                ? Ok("""{"results":[]}""")
            : url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal) && url.Contains("language=zh", StringComparison.Ordinal)
                ? Ok("""{"results":[{"id":1816670,"name":"北京","latitude":39.9075,"longitude":116.3972,"feature_code":"PPLC","population":18960744,"admin1":"北京市","country":"中国"}]}""")
            : url.StartsWith("https://geocoding-api.open-meteo.com/v1/get?", StringComparison.Ordinal) && url.Contains("id=1816670", StringComparison.Ordinal) && url.Contains("language=es", StringComparison.Ordinal)
                ? Ok("""{"id":1816670,"name":"Pekín","latitude":39.9075,"longitude":116.3972,"admin1":"Pekín","country":"China"}""")
            : url.StartsWith("https://geocoding-api.open-meteo.com/v1/get?", StringComparison.Ordinal) && url.Contains("id=1816670", StringComparison.Ordinal) && url.Contains("language=de", StringComparison.Ordinal)
                ? Ok("""{"id":1816670,"name":"Peking","latitude":39.9075,"longitude":116.3972,"admin1":"Peking","country":"China"}""")
            : Status(HttpStatusCode.ServiceUnavailable));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("es");
            var hits = await new OpenMeteo(http).SearchAsync("北京", CancellationToken.None);
            var beijing = Assert.Single(hits);
            Assert.Equal("Pekín", beijing.Name);
            Assert.Equal(1816670, beijing.GeoId);
            Assert.Equal("Pekín", beijing.Names!["es"]);
            Assert.Equal("北京", beijing.Names["zh-Hans"]);

            // Even when Nominatim fails (mainland no-proxy), ResolvePlaceNamesAsync uses Open-Meteo /v1/get
            var client = new WeatherClient(http);
            var resolved = await client.ResolvePlaceNamesAsync(39.9075, 116.3972, "Pekín", null, 1816670, "de", CancellationToken.None);
            Assert.NotNull(resolved);
            Assert.Equal("Peking", resolved!["de"]);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task SearchAsyncPrefersOsmMultilingualMetadataOverQWeatherOnTie()
    {
        const string qwBeijing = """{"code":"200","location":[{"name":"Pekín","lat":"39.90","lon":"116.40","adm2":"Pekín","adm1":"Pekín","country":"China"}]}""";
        const string nomBeijing = """[{"osm_type":"relation","osm_id":912940,"lat":"39.906","lon":"116.391","name":"Pekín","display_name":"Pekín, China","category":"boundary","type":"administrative","address":{"country":"China"},"namedetails":{"name:zh":"北京市","name:en":"Beijing","name:es":"Pekín","name:de":"Peking"}}]""";
        var http = new FixtureHttp(url =>
            url.StartsWith("https://fixtures.invalid/geo/v2/city/lookup?", StringComparison.Ordinal) ? Ok(qwBeijing)
            : url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal) ? Ok(nomBeijing)
            : url.StartsWith("https://photon.komoot.io/api/?", StringComparison.Ordinal) ? Ok("""{"features":[]}""")
            : Unexpected(url));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("es");
            var results = await new WeatherClient(http).SearchAsync("Pekín", Credentials, CancellationToken.None);
            Assert.Equal("OSM", results[0].Source);
            Assert.Equal("R912940", results[0].OsmId);
            Assert.Equal("Pekín", results[0].Names!["es"]);
            Assert.Equal("Peking", results[0].Names!["de"]);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task PhotonSpanishFallbackKeepsTranslatedTopHitAboveUntranslatedSubPois()
    {
        const string photonHaidian = """
            {"features":[
              {"geometry":{"coordinates":[116.29,39.96]},"properties":{"osm_type":"R","osm_id":5505984,"name":"Haidian","osm_key":"place","osm_value":"city","city":"Beijing","country":"China"}},
              {"geometry":{"coordinates":[116.22,40.08]},"properties":{"osm_type":"W","osm_id":1303838289,"name":"海淀区永丰产业基地","osm_key":"landuse","osm_value":"residential","city":"Beijing","country":"China"}}
            ]}
            """;
        var http = new FixtureHttp(url =>
            url.StartsWith("https://photon.komoot.io/api/?", StringComparison.Ordinal) && url.Contains("lang=en", StringComparison.Ordinal)
                ? Ok(photonHaidian)
            : Status(HttpStatusCode.ServiceUnavailable));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("es");
            var results = await new WeatherClient(http).SearchAsync("海淀区", credentials: null, CancellationToken.None);
            Assert.Equal("Haidian", results[0].Name);
            Assert.Equal("R5505984", results[0].OsmId);
            Assert.Equal("Haidian", results[0].Names!["en"]);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task CrossScriptLatinQueryInChineseUiRanksTranslatedCapitalAboveUntranslatedVillages()
    {
        const string omBangkok = """
            {"results":[
              {"id":1609350,"name":"曼谷","latitude":13.754,"longitude":100.501,"feature_code":"PPLC","population":5104476,"admin1":"曼谷","country":"泰国"},
              {"id":1970024,"name":"Bangkok","latitude":-7.18,"longitude":112.40,"feature_code":"PPL","population":0,"admin2":"Kabupaten Lamongan","admin1":"东爪哇省","country":"印度尼西亚"}
            ]}
            """;
        var http = new FixtureHttp(url =>
            url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal) ? Ok(omBangkok)
            : Status(HttpStatusCode.ServiceUnavailable));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("zh-Hans");
            var results = await new WeatherClient(http).SearchAsync("Bangkok", credentials: null, CancellationToken.None);
            Assert.Equal("曼谷", results[0].Name);
            Assert.Equal(1609350, results[0].GeoId);
            Assert.Equal(4.0, PlaceRanking.Score("Bangkok", results[0]));
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task LatinExonymInEuropeanUiRanksMajorCapitalAboveNamesakeTowns()
    {
        const string omLondon = """
            {"results":[
              {"id":2643743,"name":"Londres","latitude":51.5085,"longitude":-0.1257,"feature_code":"PPLC","population":8961989,"admin1":"Inglaterra","country":"Reino Unido"},
              {"id":6058560,"name":"London","latitude":42.9834,"longitude":-81.2330,"feature_code":"PPL","population":346765,"admin1":"Ontario","country":"Canadá"}
            ]}
            """;
        var http = new FixtureHttp(url =>
            url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal) ? Ok(omLondon)
            : Status(HttpStatusCode.ServiceUnavailable));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("es");
            var results = await new WeatherClient(http).SearchAsync("London", credentials: null, CancellationToken.None);
            Assert.Equal("Londres", results[0].Name);
            Assert.Equal(2643743, results[0].GeoId);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task NominatimExtractsMultilingualNamesAndPhotonTimeoutCoolsDown()
    {
        const string nominatimNamed = """
            [{"osm_type":"relation","osm_id":4247312,"lat":"35.658","lon":"139.745","name":"東京タワー","category":"man_made","type":"tower","address":{"city":"港区","country":"日本"},"namedetails":{"name":"東京タワー","name:zh":"東京鐵塔","alt_name:zh":"东京塔","name:en":"Tokyo Tower","name:ja":"東京タワー","name:ko":"도쿄 타워"}}]
            """;
        var photonCalls = 0;
        var http = new HangingPhotonHttp(url =>
        {
            if (url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal)) return Ok(nominatimNamed);
            photonCalls++;
            return null;
        });

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("en");
            var search = new PlaceSearch(http, TimeProvider.System, TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(80));
            var first = await search.SearchOsmAsync("东京塔", CancellationToken.None);
            var hit = Assert.Single(first);
            Assert.Equal("Tokyo Tower", hit.Name);
            Assert.Equal("R4247312", hit.OsmId);
            Assert.Equal("东京铁塔", hit.Names!["zh-Hans"]);
            Assert.Equal("東京鐵塔", hit.Names["zh-Hant"]);
            Assert.Equal("도쿄 타워", hit.Names["ko"]);

            var callsAfterFirst = photonCalls;
            var second = await search.SearchOsmAsync("东京塔", CancellationToken.None);
            Assert.Single(second);
            // Photon entered cooldown after timing out, so the second search skips it completely
            Assert.Equal(callsAfterFirst, photonCalls);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task OpenMeteoRetriesWithQueryScriptLanguageWhenPrimaryLanguageIsEmpty()
    {
        var http = new FixtureHttp(url =>
            url.Contains("language=en", StringComparison.Ordinal) ? Ok("""{"results":[]}""")
            : url.Contains("language=zh", StringComparison.Ordinal) ? Ok("""{"results":[{"name":"北京","latitude":39.91,"longitude":116.40,"feature_code":"PPLC","admin1":"Beijing","country":"China"}]}""")
            : Unexpected(url));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("en");
            var results = await new OpenMeteo(http).SearchAsync("北京", CancellationToken.None);
            var hit = Assert.Single(results);
            Assert.Equal("北京", hit.Name);
            Assert.Contains(http.Requests, u => u.Contains("language=en", StringComparison.Ordinal));
            Assert.Contains(http.Requests, u => u.Contains("language=zh", StringComparison.Ordinal));
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task OpenMeteoUsesChineseCityAliasesAndPopulationOrdering()
    {
        var http = new FixtureHttp(url =>
            url.Contains("name=Tokyo", StringComparison.Ordinal)
                ? Ok("""{"results":[{"name":"Tokyo Village","latitude":-8.4,"longitude":147.2,"feature_code":"PPL","population":0,"country":"PNG"},{"name":"東京","latitude":35.69,"longitude":139.69,"feature_code":"PPLC","population":9733276,"admin1":"Tokyo","country":"Japan"}]}""")
            : Unexpected(url));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("zh-Hans");
            var results = await new OpenMeteo(http).SearchAsync("东京", CancellationToken.None);
            Assert.Equal(2, results.Count);
            Assert.Equal("东京", results[0].Name);
            Assert.Equal(35.69, results[0].Lat);
            Assert.Equal(4.0, PlaceRanking.Score("东京", results[0]));
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task SearchAsyncCoolsDownSlowOsmWhenOpenMeteoAnswersAndSkipsOsmNextTime()
    {
        var osmCalls = 0;
        var http = new HangingPhotonHttp(url =>
        {
            if (url.StartsWith("https://geocoding-api.open-meteo.com/v1/search?", StringComparison.Ordinal))
                return Ok("""{"results":[{"name":"北京","latitude":39.91,"longitude":116.40,"feature_code":"PPLC","population":18960744,"admin1":"Beijing","country":"China"}]}""");
            Interlocked.Increment(ref osmCalls);
            return null;   // both Nominatim & Photon hang (mainland no-proxy)
        });

        var places = new PlaceSearch(http, TimeProvider.System, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(40));
        var client = new WeatherClient(http, TimeProvider.System, places, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(60));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("zh-Hans");
            var first = await client.SearchAsync("北京");
            Assert.Equal("北京", Assert.Single(first).Name);
            Assert.False(places.OsmCoolingDown);   // one slow reply doesn't immediately disable OSM

            var second = await client.SearchAsync("北京");
            Assert.Equal("北京", Assert.Single(second).Name);
            Assert.True(places.OsmCoolingDown);    // two consecutive grace timeouts cool OSM down

            var callsAfterSecond = osmCalls;
            var third = await client.SearchAsync("北京");
            Assert.Equal("北京", Assert.Single(third).Name);
            // Third search skips OSM completely while cooling down
            Assert.Equal(callsAfterSecond, osmCalls);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task SearchAsyncWaitsForNominatimPoiWhenOpenMeteoReturnsEmpty()
    {
        var http = new DelayedHttp(async (url, token) =>
        {
            if (url.StartsWith("https://geocoding-api.open-meteo.com/", StringComparison.Ordinal))
                return Ok("""{"results":[]}""");
            if (url.StartsWith("https://nominatim.openstreetmap.org/search?", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(120), token);
                return Ok(NominatimOne);
            }
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            throw new TimeoutException();
        });

        var places = new PlaceSearch(http, TimeProvider.System, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(40));
        var client = new WeatherClient(http, TimeProvider.System, places, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(50));

        var before = Tr.Current.Code;
        try
        {
            Tr.Use("zh-Hans");
            var results = await client.SearchAsync("北京大学");
            var hit = Assert.Single(results);
            Assert.Equal("北京大学", hit.Name);
            Assert.Equal("OSM", hit.Source);
        }
        finally { Tr.Use(before); }
    }

    [Fact]
    public async Task SearchAsyncReturnsEmptyInsteadOfThrowingWhenOpenMeteoSucceedsWithNoResults()
    {
        var http = new FixtureHttp(url =>
            url.StartsWith("https://geocoding-api.open-meteo.com/", StringComparison.Ordinal)
                ? Ok("""{"results":[]}""")
                : Status(HttpStatusCode.ServiceUnavailable));

        var results = await new WeatherClient(http).SearchAsync("NoSuchPlaceXYZ");
        Assert.Empty(results);
    }

    private static SearchPlace Place(string name, string desc, double lat = 0, double lon = 0) =>
        new(name, lat, lon, desc);

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static WeatherResponse Ok(string body) => new(HttpStatusCode.OK, Json(body));

    private static WeatherResponse Status(HttpStatusCode status) =>
        new(status, Json("""{"error":"fixture offline"}"""));

    private static WeatherResponse Unexpected(string url) =>
        throw new InvalidOperationException("unexpected request " + url);

    private static string NominatimBody(
        IEnumerable<(string Name, double Lat, double Lon, string Category, string Type)> rows) =>
        JsonSerializer.Serialize(rows.Select(row => new
        {
            lat = row.Lat.ToString(CultureInfo.InvariantCulture),
            lon = row.Lon.ToString(CultureInfo.InvariantCulture),
            name = row.Name,
            display_name = row.Name + ", 颐和园路, 海淀区, 北京市, 中国",
            category = row.Category,
            type = row.Type,
            address = new { road = "颐和园路", city_district = "海淀区", country = "中国" }
        }).ToArray());

    private static string PhotonBody(
        IEnumerable<(string Name, double Lon, double Lat, string Key, string Value)> features) =>
        JsonSerializer.Serialize(new
        {
            features = features.Select(feature => new
            {
                geometry = new { coordinates = new[] { feature.Lon, feature.Lat } },
                properties = new
                {
                    name = feature.Name,
                    osm_key = feature.Key,
                    osm_value = feature.Value,
                    city = "北京市",
                    country = "中国"
                }
            }).ToArray()
        });

    private sealed class FixtureHttp(Func<string, WeatherResponse> respond) : IWeatherHttp
    {
        private readonly List<string> requests = [];

        public IReadOnlyList<string> Requests
        {
            get { lock (requests) return requests.ToArray(); }
        }

        public async Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (requests) requests.Add(url);
            await Task.Yield();
            return respond(url);
        }
    }

    private sealed class HangingPhotonHttp(Func<string, WeatherResponse?> respond) : IWeatherHttp
    {
        public async Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            if (respond(url) is { } res) return res;
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            throw new TimeoutException();
        }
    }

    private sealed class DelayedHttp(Func<string, CancellationToken, Task<WeatherResponse>> respond) : IWeatherHttp
    {
        public Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, string>? headers = null) => respond(url, cancellationToken);
    }
}
