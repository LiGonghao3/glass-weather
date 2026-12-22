using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GlassWeather.Core.Storage;
using Xunit;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Tests;

public sealed class ConfigTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("gw-native-config-").FullName;
    private string FilePath(string name = "config.json") => Path.Combine(profile, name);
    private Task<ConfigStore> OpenAsync() => ConfigStore.OpenAsync(profile);
    private void Write(string text, string name = "config.json") => File.WriteAllText(FilePath(name), text);
    private JsonElement Read(string name = "config.json") => Parse(File.ReadAllText(FilePath(name)));
    private static JsonElement Parse(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
    private static object Location(string id) => new { id, name = id, lat = 39.90, lon = 116.40, region = "CN", kind = "coord" };
    private static JsonElement Locations(string id) => ToJson(new { locations = new[] { Location(id) } });

    [Fact]
    public async Task FreshProfileWritesOnlyAfterChange()
    {
        using var config = await OpenAsync();
        Assert.Empty(config.Data.Get("locations").Rows());
        Assert.Null(config.Recovered);
        Assert.False(File.Exists(FilePath()));
        await config.SetAsync(Locations("a"));
        Assert.Equal("a", Read().Get("locations").At(0).Text("id"));
        Assert.Equal(ConfigStore.SchemaVersion, Read().Num("schemaVersion"));
    }

    [Fact]
    public async Task SecondSaveRollsBackupAndLeavesNoTemporaryFile()
    {
        using var config = await OpenAsync();
        await config.SetAsync(Locations("a"));
        Assert.False(File.Exists(FilePath("config.json.bak")));
        await config.SetAsync(ToJson(new { homeId = "a" }));
        Assert.Equal(JsonValueKind.Null, Read("config.json.bak").Get("homeId").ValueKind);
        using var reopened = await OpenAsync();
        Assert.Equal("a", reopened.Data.Text("homeId"));
        Assert.Empty(Directory.EnumerateFiles(profile, "*.tmp-*"));
    }

    [Fact]
    public async Task CorruptConfigIsKeptAndBackupIsRestored()
    {
        using var config = await OpenAsync();
        await config.SetAsync(Locations("a"));
        await config.SetAsync(ToJson(new { homeId = "a" }));
        const string corrupt = """{"locations": [ {"id": "a", """;
        Write(corrupt);
        using var recovered = await OpenAsync();
        Assert.Equal("backup", recovered.Recovered);
        Assert.Equal("a", recovered.Data.Get("locations").At(0).Text("id"));
        Assert.Equal("a", Read().Get("locations").At(0).Text("id"));
        Assert.Equal(corrupt, File.ReadAllText(Assert.Single(Directory.GetFiles(profile, "config.json.corrupt-*"))));
    }

    [Fact]
    public async Task CorruptionWithoutBackupKeepsOriginalAndWaitsToWrite()
    {
        Write("garbage");
        using var config = await OpenAsync();
        Assert.Equal("defaults", config.Recovered);
        Assert.Empty(config.Data.Get("locations").Rows());
        Assert.False(File.Exists(FilePath()));
        Assert.Equal("garbage", File.ReadAllText(Assert.Single(Directory.GetFiles(profile, "config.json.corrupt-*"))));
    }

    [Fact]
    public async Task MissingConfigWithBackupIsRestoredAndMigrated()
    {
        Write("""{"schemaVersion":2,"locations":[{"id":"b"}],"homeId":"b"}""", "config.json.bak");
        using var config = await OpenAsync();
        Assert.Equal("backup", config.Recovered);
        Assert.Equal("b", config.Data.Text("homeId"));
        Assert.Equal(3, Read().Num("schemaVersion"));
    }

    [Fact]
    public async Task LegacyHomeAndCitiesMigrateAndOriginalIsRetained()
    {
        const string original = """
            {"home":{"name":"家","lat":39.90,"lon":116.40,"region":"CN","desc":"手动坐标"},
             "cities":[{"id":"c1","name":"成都","lat":30.66,"lon":104.06,"region":"CN"}],"locked":true}
            """;
        Write(original);
        using var config = await OpenAsync();
        Assert.Equal(new (string?, string?)[] { ("home", "coord"), ("c1", "search") },
            config.Data.Get("locations").Rows().Select(l => (l.Text("id"), l.Text("kind"))));
        Assert.Equal("home", config.Data.Text("homeId"));
        Assert.True(config.Data.Flag("clickThrough"));
        var disk = Read();
        Assert.Equal(ConfigStore.SchemaVersion, disk.Num("schemaVersion"));
        Assert.Equal(JsonValueKind.Undefined, disk.Get("home").ValueKind);
        Assert.Equal(JsonValueKind.Undefined, disk.Get("locked").ValueKind);
        Assert.Equal(original, File.ReadAllText(FilePath("config.json.v1.bak")));
    }

    [Fact]
    public async Task ExistingLocationsWithoutAVersionSurviveMigration()
    {
        Write("""{"locations":[{"id":"a"}],"homeId":"a"}""");
        using var config = await OpenAsync();
        Assert.Equal(ConfigStore.SchemaVersion, Read().Num("schemaVersion"));
        Assert.Equal("a", config.Data.Text("homeId"));
    }

    [Fact]
    public async Task NewerSchemaAndUnknownFieldsSurviveSaves()
    {
        Write("""{"schemaVersion":99,"locations":[{"id":"a"}],"futureThing":{"x":1},"glass":{"future":2}}""");
        using var config = await OpenAsync();
        await config.SetAsync(Parse("""{"positionLocked":true,"glass":{"blur":2}}"""));
        Assert.Equal(99, Read().Num("schemaVersion"));
        Assert.Equal(1, Read().Get("futureThing").Num("x"));
        Assert.Equal(2, Read().Get("glass").Num("future"));
        Assert.Equal(0.35, Read().Get("glass").Num("dark"));
    }

    [Fact]
    public async Task ImportValidatesCoordinatesAndVersionAndPreservesLocalKeyAndPositions()
    {
        using var config = await OpenAsync();
        var key = "plain:" + Convert.ToBase64String("fixture-key"u8);
        await config.SetAsync(ToJson(new
        {
            locations = new[] { Location("a") }, homeId = "a", qweather = new { keyEnc = key, host = "fixtures.invalid" },
            position = new { x = -4, y = 11 }, glass = new { dark = 0.2 }
        }));
        Assert.Equal(new NativePosition(-6, 17, 144), config.ReadPosition(144));
        await config.SetAsync(ToJson(new { nativePosition = new NativePosition(250, 290, 144) }));
        Assert.Equal(new NativePosition(250, 290, 144), config.ReadPosition(96));

        var exported = config.ExportData();
        Assert.False(exported.Get("qweather").Get("keyEnc").HasValue());
        Assert.False(exported.Get("position").HasValue());
        Assert.False(exported.Get("nativePosition").HasValue());
        Assert.DoesNotContain(key, exported.GetRawText());
        Assert.False((await config.ImportAsync(Parse("""{"locations":"x"}"""))).Ok);
        Assert.False((await config.ImportAsync(Parse("""{"locations":[{"lat":"north","lon":1}]}"""))).Ok);
        Assert.False((await config.ImportAsync(Parse("""{"locations":[{"lat":91,"lon":1}]}"""))).Ok);
        Assert.False((await config.ImportAsync(Parse("""{"schemaVersion":4,"locations":[]}"""))).Ok);
        Assert.True((await config.ImportAsync(Parse("""
            {"locations":[{"id":"z","lat":35.7,"lon":139.7}],"homeId":"z",
             "qweather":{"keyEnc":"foreign"},"position":{"x":50,"y":50},"nativePosition":{"x":1,"y":2,"dpi":96}}
            """))).Ok);
        using var reopened = await OpenAsync();
        Assert.Equal("z", reopened.Data.Text("homeId"));
        Assert.Equal("fixture-key", reopened.GetQWeatherKey());
        Assert.Equal("fixtures.invalid", reopened.QWeatherCredentials()!.Host);
        Assert.Equal(-4, reopened.Data.Get("position").Num("x"));
        Assert.Equal(new NativePosition(250, 290, 144), reopened.ReadPosition(96));
        Assert.Equal(0.2, reopened.Data.Get("glass").Num("dark"));
    }

    [Fact]
    public async Task UnreadableConfigQueuesChangesWithoutOverwritingAndRecovers()
    {
        const string good = """{"schemaVersion":3,"locations":[{"id":"a"}],"homeId":"a","locked":true}""";
        Write("""{"schemaVersion":3,"locations":[{"id":"a"}],"homeId":"a"}""", "config.json.bak");
        Directory.CreateDirectory(FilePath());
        using var config = await ConfigStore.OpenAsync(profile, new AcceleratedClock());
        Assert.Equal("unreadable", config.Recovered);
        Assert.False(config.Fresh);
        Assert.Equal("a", config.Data.Text("homeId"));
        await config.SetAsync(ToJson(new { cityIndex = 1 }));
        Assert.True(Directory.Exists(FilePath()));
        Assert.Equal("unreadable", config.Recovered);
        Assert.False(await config.RetryLoadAsync());
        Directory.Delete(FilePath());
        Write(good);
        Assert.True(await config.RetryLoadAsync());
        Assert.True(config.Data.Flag("locked"));
        Assert.Equal(1, config.Data.Num("cityIndex"));
        Assert.Equal(1, Read().Num("cityIndex"));
    }

    [Fact]
    public async Task OnlyMissingPrimaryAndBackupCountAsFresh()
    {
        using var fresh = await OpenAsync();
        Assert.True(fresh.Fresh);
        Write("""{"schemaVersion":2,"locations":[]}""");
        using var existing = await OpenAsync();
        Assert.False(existing.Fresh);
    }

    [Fact]
    public async Task VersionTwoLockBecomesClickThrough()
    {
        Write("""{"schemaVersion":2,"locations":[{"id":"a"}],"homeId":"a","locked":true}""");
        using var config = await OpenAsync();
        Assert.True(config.Data.Flag("clickThrough"));
        Assert.False(config.Data.Flag("positionLocked"));
        Assert.Equal(JsonValueKind.Undefined, config.Data.Get("locked").ValueKind);
        Assert.True(File.Exists(FilePath("config.json.v2.bak")));
    }

    [Fact]
    public async Task Utf8BomLoadsAndStaleTempFileIsCleaned()
    {
        Write("\uFEFF{\"schemaVersion\":2,\"locations\":[{\"id\":\"a\"}],\"homeId\":\"a\",\"layer\":\"top\"}");
        Write("stale", "config.json.tmp-deadbeef");
        using var config = await OpenAsync();
        Assert.Null(config.Recovered);
        Assert.Equal("top", config.Data.Text("layer"));
        Assert.Equal("a", config.Data.Text("homeId"));
        Assert.False(File.Exists(FilePath("config.json.tmp-deadbeef")));
    }

    [Fact]
    public async Task ChromiumV10KeySurvivesSaveAndCanBeReplacedWithNativeDpapi()
    {
        if (!OperatingSystem.IsWindows()) return;
        var aesKey = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plaintext = "fixture-chromium-key"u8.ToArray();
        var encrypted = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(aesKey, tag.Length))
            aes.Encrypt(nonce, plaintext, encrypted, tag);
        var v10 = "dpapi:" + Convert.ToBase64String([.."v10"u8, ..nonce, ..encrypted, ..tag]);
        var localState = Convert.ToBase64String([.."DPAPI"u8, ..WindowsKeyProtection.Protect(aesKey)]);
        Write(JsonSerializer.Serialize(new { os_crypt = new { encrypted_key = localState } }), "Local State");
        Write(JsonSerializer.Serialize(new { schemaVersion = 3, qweather = new { keyEnc = v10 } }));
        using var config = await OpenAsync();
        Assert.Equal("fixture-chromium-key", config.GetQWeatherKey());
        await config.SetAsync(ToJson(new { cityIndex = 1 }));
        Assert.Equal(v10, Read().Get("qweather").Text("keyEnc"));
        await config.SetQWeatherKeyAsync("fixture-native-key");
        Assert.StartsWith("dpapi-u:", Read().Get("qweather").Text("keyEnc"));
        Assert.Equal("fixture-native-key", config.GetQWeatherKey());
    }

    [Fact]
    public async Task DiagnosticsExcludeCredentialsAndLocationsAndLogKeepsItsTail()
    {
        using var config = await OpenAsync();
        await config.SetAsync(Parse("""
            {"locations":[{"id":"a","name":"private-name","lat":21.1234,"lon":31.5678}],
             "qweather":{"host":"private-host","keyEnc":"private-key"}}
            """));
        var diagnostics = NativeLog.Diagnostics(config);
        foreach (var value in new[] { "private-name", "21.1234", "31.5678", "private-host", "private-key" })
            Assert.DoesNotContain(value, diagnostics);

        var log = new NativeLog(profile);
        await log.AppendAsync("first " + new string('a', 700_000));
        await log.AppendAsync("last " + new string('b', 700_000));
        var path = FilePath("native.log");
        Assert.True(new FileInfo(path).Length <= 1_048_576);
        Assert.Contains("last bb", File.ReadAllText(path));
        Assert.DoesNotContain("first aa", File.ReadAllText(path));
    }

    [Fact]
    public async Task WidgetAndSettingsMergeSeparateEditsAndReloadChanges()
    {
        using var widget = await OpenAsync();
        await widget.SetAsync(Locations("a"));
        using var settings = await ConfigStore.OpenAsync(profile, cleanTemps: false);
        await Task.WhenAll(
            widget.SetAsync(ToJson(new { nativePosition = new NativePosition(51, 80, 96) })),
            settings.SetAsync(Parse("""{"glass":{"blur":8},"locations":[{"id":"a","name":"Renamed","lat":39.9,"lon":116.4}]}""")));
        await widget.ReloadAsync();
        Assert.Equal(new NativePosition(51, 80, 96), widget.ReadPosition(96));
        Assert.Equal(8, widget.Data.Get("glass").Num("blur"));
        Assert.Equal("Renamed", Assert.Single(widget.WeatherPreferences().Locations).Name);
    }

    private sealed class AcceleratedClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime <= TimeSpan.FromMilliseconds(400) && dueTime > TimeSpan.Zero
                ? TimeSpan.FromMilliseconds(1) : dueTime, period);
    }

    public void Dispose() => Directory.Delete(profile, recursive: true);
}
