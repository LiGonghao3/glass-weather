using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GlassWeather.Core.Providers;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Storage;

public sealed record ConfigImportResult(bool Ok, string? Error = null);
public sealed record NativePosition(double X, double Y, int Dpi);

public sealed class ConfigStore : IDisposable
{
    public const int SchemaVersion = 3;
    private const string FileName = "config.json";
    private static readonly HashSet<string> NestedMerge = ["qweather", "apiKeys", "weights", "glass", "providers", "units"];
    private static readonly JsonElement Defaults = JsonDocument.Parse("""
        {
          "schemaVersion": 3,
          "locations": [],
          "homeId": null,
          "qweather": { "host": "", "keyEnc": "" },
          "apiKeys": {},
          "weights": { "qw": 1, "om_best": 1, "om_cma": 1, "om_ecmwf": 1, "om_gfs": 1, "om_icon": 1, "om_jma": 1 },
          "glass": { "blur": 4, "refraction": 1, "dispersion": 0.14, "tint": 0.07, "dark": 0.35, "fadeLocked": true },
          "providers": {},
          "refreshMinutes": 15,
          "positionLocked": false,
          "clickThrough": false,
          "expanded": false,
          "cityIndex": 0,
          "position": null,
          "autostart": false,
          "layer": "desktop",
          "hotkey": "ctrl+alt+w",
          "trayHintShown": false,
          "autoUpdate": true,
          "updateNotified": null,
          "language": "auto",
          "settingsTheme": "auto",
          "units": { "temp": "auto", "wind": "auto", "pressure": "auto" }
        }
        """).RootElement;
    private static readonly JsonSerializerOptions Pretty = new(WeatherJson.Options) { WriteIndented = true };

    private readonly string file;
    private readonly SemaphoreSlim gate = new(1);
    private readonly List<JsonElement> pending = [];
    private readonly CancellationTokenSource shutdown = new();
    private readonly TimeProvider time;
    private readonly NativeLog log;
    private Snapshot snapshot = new(Defaults, false, null);
    private bool watching;
    private int disposed;

    private enum ReadState { Valid, Missing, Unreadable, Corrupt }
    private sealed record ReadResult(ReadState State, JsonObject? Data = null, string? Text = null);
    private sealed record Snapshot(JsonElement Data, bool Fresh, string? Recovery);

    private ConfigStore(string profile, TimeProvider time)
    {
        Profile = Path.GetFullPath(profile);
        file = Path.Combine(Profile, FileName);
        this.time = time;
        log = new NativeLog(Profile, time);
    }

    public string Profile { get; }
    public string? Recovered => Volatile.Read(ref snapshot).Recovery;
    public bool Fresh => Volatile.Read(ref snapshot).Fresh;
    public JsonElement Data => Volatile.Read(ref snapshot).Data;
    public event Action? Changed;
    public event Action<Exception>? SaveFailed;

    public static async Task<ConfigStore> OpenAsync(string profile, TimeProvider? time = null, CancellationToken token = default,
        bool cleanTemps = true)
    {
        var store = new ConfigStore(profile, time ?? TimeProvider.System);
        try
        {
            if (cleanTemps) store.CleanTemporaryFiles();
            var main = await store.ReadAsync(store.file, 12, token).ConfigureAwait(false);
            if (main.State == ReadState.Valid)
            {
                var (data, from, migrated) = MigrateAndMerge(main.Data!);
                if (migrated && main.Data!.Count != 0)
                {
                    await store.BackupVersionAsync(main, from, token).ConfigureAwait(false);
                    await store.WriteAsync(data, main, token).ConfigureAwait(false);
                }
                store.snapshot = new(data, false, null);
            }
            else
            {
                if (main.State == ReadState.Corrupt) store.ArchiveCorrupt();
                var bak = await store.ReadAsync(store.file + ".bak", 12, token).ConfigureAwait(false);
                var data = bak.State == ReadState.Valid ? MigrateAndMerge(bak.Data!).Data : Defaults;
                var fresh = main.State == ReadState.Missing && bak.State == ReadState.Missing;
                var recovery = main.State == ReadState.Unreadable ? "unreadable" :
                    bak.State == ReadState.Valid ? "backup" : fresh ? null : "defaults";
                store.snapshot = new(data, fresh, recovery);
                if (recovery == "backup") await store.WriteAsync(data, main, token).ConfigureAwait(false);
                if (recovery == "unreadable") store.EnsureWatching();
                if (recovery != null) await store.log.TryAppendAsync($"Configuration recovery: {recovery}").ConfigureAwait(false);
            }
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    private void CleanTemporaryFiles()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Profile, FileName + ".tmp-*"))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<ReadResult> ReadAsync(string path, int attempts, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var text = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
                try
                {
                    var node = JsonNode.Parse(text) as JsonObject;
                    return node == null ? new(ReadState.Corrupt) : new(ReadState.Valid, node, text);
                }
                catch (JsonException) { return new(ReadState.Corrupt); }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(ReadState.Missing); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= attempts) return new(ReadState.Unreadable);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(100 * attempt, 400)), time, token).ConfigureAwait(false);
            }
        }
    }

    private void ArchiveCorrupt()
    {
        // If moving the only copy fails, propagate the error instead of replacing it.
        var suffix = time.GetUtcNow().ToUnixTimeMilliseconds();
        var archived = file + ".corrupt-" + suffix.ToString(CultureInfo.InvariantCulture);
        while (File.Exists(archived))
            archived = file + ".corrupt-" + (++suffix).ToString(CultureInfo.InvariantCulture);
        File.Move(file, archived);
    }

    private static JsonObject Object(JsonElement element) => JsonNode.Parse(element.GetRawText())!.AsObject();

    private static void Merge(JsonObject target, JsonObject patch, bool fromDisk = false)
    {
        foreach (var (key, value) in patch)
        {
            if (NestedMerge.Contains(key) && value is JsonObject nested)
            {
                var merged = target[key] as JsonObject;
                if (merged == null)
                {
                    merged = new JsonObject();
                    target[key] = merged;
                }
                foreach (var (name, property) in nested) merged[name] = property?.DeepClone();
            }
            else if (!fromDisk || !NestedMerge.Contains(key)) target[key] = value?.DeepClone();
        }
    }

    private static int Version(JsonObject data) => data["schemaVersion"] is JsonValue node &&
        node.TryGetValue<int>(out var version) ? version : 1;

    private static (JsonObject Data, int From) Migrate(JsonObject input)
    {
        var from = Version(input);
        var data = (JsonObject)input.DeepClone();
        if (from == 1)
        {
            if (!ToJson(data["locations"]).Truthy() && (data.ContainsKey("home") || data.ContainsKey("cities")))
            {
                var locations = new JsonArray();
                if (data["home"] is JsonObject home)
                {
                    var entry = (JsonObject)home.DeepClone();
                    entry["id"] = "home";
                    entry["kind"] = home["desc"]?.ToString() == "手动坐标" ? "coord" : "search";
                    locations.Add(entry);
                    data["homeId"] = "home";
                }
                if (data["cities"] is JsonArray cities)
                    foreach (var city in cities.OfType<JsonObject>())
                    {
                        var entry = (JsonObject)city.DeepClone();
                        entry["kind"] = "search";
                        locations.Add(entry);
                    }
                data["locations"] = locations;
            }
            data.Remove("home");
            data.Remove("cities");
        }
        if (from is 1 or 2 && data.TryGetPropertyValue("locked", out var locked))
        {
            data["clickThrough"] = ToJson(locked).Truthy();
            data.Remove("locked");
        }
        data["schemaVersion"] = Math.Max(from, SchemaVersion);
        return (data, from);
    }

    private static (JsonElement Data, int From, bool Migrated) MigrateAndMerge(JsonObject input)
    {
        var (data, from) = Migrate(input);
        var merged = Object(Defaults);
        Merge(merged, data, fromDisk: true);
        return (ToJson(merged), from, from < SchemaVersion);
    }

    private Task BackupVersionAsync(ReadResult previous, int version, CancellationToken token) =>
        AtomicFile.WriteAsync(file + ".v" + version.ToString(CultureInfo.InvariantCulture) + ".bak", previous.Text!, token);

    private async Task WriteAsync(JsonElement data, ReadResult previous, CancellationToken token)
    {
        Directory.CreateDirectory(Profile);
        if (previous.State == ReadState.Valid)
            await AtomicFile.WriteAsync(file + ".bak", previous.Text!, token).ConfigureAwait(false);
        await AtomicFile.WriteAsync(file, JsonSerializer.Serialize(data, Pretty), token).ConfigureAwait(false);
    }

    public async Task SetAsync(JsonElement patch, CancellationToken token = default)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new ArgumentException("Configuration patch must be an object.", nameof(patch));
        await ApplyAsync(patch, token).ConfigureAwait(false);
    }

    public async Task ReloadAsync(CancellationToken token = default)
    {
        bool changed = false;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref snapshot);
            if (current.Recovery == "unreadable") return;
            var main = await ReadAsync(file, 3, token).ConfigureAwait(false);
            if (main.State != ReadState.Valid) return;
            var (data, _, _) = MigrateAndMerge(main.Data!);
            changed = !JsonElement.DeepEquals(current.Data, data);
            if (changed) Volatile.Write(ref snapshot, new(data, false, null));
        }
        finally { gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    private async Task ApplyAsync(JsonElement patch, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref snapshot);
            if (current.Recovery == "unreadable")
            {
                // Imported credentials are already stripped from the patch. Keep the user's actual key when recovery succeeds.
                pending.Add(patch);
                Volatile.Write(ref snapshot, current with { Data = ApplyPatches(current.Data, [patch]) });
            }
            else
            {
                await using var writeLock = await LockNativeWritersAsync(token).ConfigureAwait(false);
                var onDisk = await ReadAsync(file, 1, token).ConfigureAwait(false);
                if (onDisk.State == ReadState.Unreadable)
                {
                    pending.Add(patch);
                    Volatile.Write(ref snapshot, current with { Data = ApplyPatches(current.Data, [patch]), Recovery = "unreadable" });
                    EnsureWatching();
                }
                else
                {
                    var baseline = current.Data;
                    if (onDisk.State == ReadState.Valid)
                    {
                        var (data, from, migrated) = MigrateAndMerge(onDisk.Data!);
                        baseline = data;
                        if (migrated && onDisk.Data!.Count != 0)
                            await BackupVersionAsync(onDisk, from, token).ConfigureAwait(false);
                    }
                    else if (onDisk.State == ReadState.Corrupt) ArchiveCorrupt();
                    var merged = ApplyPatches(baseline, [patch]);
                    await WriteAsync(merged, onDisk, token).ConfigureAwait(false);
                    Volatile.Write(ref snapshot, current with { Data = merged });
                }
            }
        }
        finally { gate.Release(); }
        Changed?.Invoke();
    }

    private static JsonElement ApplyPatches(JsonElement baseline, IEnumerable<JsonElement> patches)
    {
        var merged = Object(baseline);
        foreach (var patch in patches) Merge(merged, Object(patch));
        return ToJson(merged);
    }

    private async Task<FileStream> LockNativeWritersAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Profile);
        var lockPath = file + ".native-lock";
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // The settings process and the widget both merge patches into the same file.
                // A file handle releases automatically if either process terminates mid-write.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (attempt < 50 && (ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> RetryLoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Recovered != "unreadable") return true;
            await using var writeLock = await LockNativeWritersAsync(token).ConfigureAwait(false);
            var main = await ReadAsync(file, 3, token).ConfigureAwait(false);
            if (main.State != ReadState.Valid) return false;
            var (data, from, migrated) = MigrateAndMerge(main.Data!);
            if (migrated && main.Data!.Count != 0) await BackupVersionAsync(main, from, token).ConfigureAwait(false);
            var merged = ApplyPatches(data, pending);
            if (pending.Count != 0 || (migrated && main.Data!.Count != 0))
                await WriteAsync(merged, main, token).ConfigureAwait(false);
            pending.Clear();
            Volatile.Write(ref snapshot, new(merged, false, null));
        }
        finally { gate.Release(); }
        await log.TryAppendAsync("Configuration readable again.").ConfigureAwait(false);
        Changed?.Invoke();
        return true;
    }

    private void EnsureWatching()
    {
        if (watching) return;
        watching = true;
        _ = WatchAsync(shutdown.Token);
    }

    private async Task WatchAsync(CancellationToken token)
    {
        var since = time.GetTimestamp();
        try
        {
            while (time.GetElapsedTime(since) < TimeSpan.FromMinutes(10))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), time, token).ConfigureAwait(false);
                try { if (await RetryLoadAsync(token).ConfigureAwait(false)) return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveFailed?.Invoke(ex); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { watching = false; }
            finally { gate.Release(); }
        }
    }

    public WeatherPreferences WeatherPreferences()
    {
        var data = Data;
        var locations = data.Get("locations").Rows().Where(l => l.NonEmpty("id") != null &&
            l.Get("lat").ValueKind == JsonValueKind.Number && l.Get("lon").ValueKind == JsonValueKind.Number &&
            l.Num("lat") is >= -90 and <= 90 && l.Num("lon") is >= -180 and <= 180)
            // an old `region` field stays in the file as it is but is no longer read (plan B: no region option)
            .Select(l => new WeatherLocation(l.Text("id")!, l.Text("name") ?? "", l.Num("lat")!.Value,
                l.Num("lon")!.Value, l.Text("kind"), l.Flag("customName"), Geo.PlaceNames.ReadNames(l.Get("names")), l.Text("osmId"),
                l.Num("geoId") is { } gid && gid is > 0 and <= int.MaxValue ? (int)gid : null)).ToArray();
        return new(locations, data.Text("homeId"), data.Num("refreshMinutes") ?? 15, data.Get("providers"), data.Get("weights"));
    }

    public NativePosition? ReadPosition(int dpi)
    {
        var data = Data;
        var native = data.Get("nativePosition");
        if (native.Num("x") is { } x && native.Num("y") is { } y && native.Num("dpi") is > 0 and <= int.MaxValue)
            return new(x, y, (int)native.Num("dpi")!.Value);
        var legacy = data.Get("position");
        return legacy.Num("x") is { } dx && legacy.Num("y") is { } dy
            ? new(Round(dx * dpi / 96), Round(dy * dpi / 96), dpi) : null;
    }

    public Task SetPositionAsync(NativePosition position, CancellationToken token = default) =>
        SetAsync(ToJson(new { nativePosition = position }), token);

    public string GetQWeatherKey() => QWeatherKey.Decode(Data.Get("qweather").Text("keyEnc"), Profile);

    public QWeatherCredentials? QWeatherCredentials()
    {
        var weather = Data.Get("qweather");
        var host = weather.NonEmpty("host");
        var key = QWeatherKey.Decode(weather.Text("keyEnc"), Profile);
        return host != null && key.Length > 0 ? new(host, key) : null;
    }

    // keys of the other API platforms, stored encrypted like QWeather's: apiKeys.{owm|tio|wapi}
    public static readonly string[] ApiKeyIds = ["owm", "tio", "wapi"];

    public string GetApiKey(string id) => QWeatherKey.Decode(Data.Get("apiKeys").Text(id), Profile);

    public ApiKeys ApiKeys()
    {
        string? Key(string id) => GetApiKey(id) is { Length: > 0 } key ? key : null;
        return new(Key("owm"), Key("tio"), Key("wapi"));
    }

    public Task SetApiKeyAsync(string id, string? key, CancellationToken token = default)
    {
        if (!ApiKeyIds.Contains(id)) throw new ArgumentOutOfRangeException(nameof(id));
        return SetAsync(ToJson(new Dictionary<string, object> { ["apiKeys"] = new Dictionary<string, string> { [id] = QWeatherKey.Encode(key) } }), token);
    }

    public Task SetQWeatherKeyAsync(string? key, CancellationToken token = default) =>
        SetAsync(ToJson(new { qweather = new { keyEnc = QWeatherKey.Encode(key) } }), token);

    // A key saved by the old Electron app ("dpapi:" + Chromium OSCrypt, whose AES key lives in "Local State") is
    // re-saved once in the native format, so nothing depends on Chromium's files any more. Returns true if migrated.
    public async Task<bool> MigrateLegacyKeyAsync(CancellationToken token = default)
    {
        var enc = Data.Get("qweather").Text("keyEnc") ?? "";
        if (!enc.StartsWith("dpapi:", StringComparison.Ordinal)) return false;
        var key = GetQWeatherKey();
        if (key.Length == 0) return false;          // cannot be read here: leave it alone
        await SetQWeatherKeyAsync(key, token).ConfigureAwait(false);
        return true;
    }

    public Task SetQWeatherAsync(string host, string? newKey = null, CancellationToken token = default)
    {
        var qweather = new Dictionary<string, string> { ["host"] = host };
        if (newKey != null) qweather["keyEnc"] = QWeatherKey.Encode(newKey);
        return SetAsync(ToJson(new { qweather }), token);
    }

    public JsonElement PublicData()
    {
        var current = Volatile.Read(ref snapshot);
        var weather = current.Data.Get("qweather");
        var apiKeys = current.Data.Get("apiKeys");
        return current.Data.With(("qweather", new { host = weather.Text("host"), hasKey = weather.Flag("keyEnc") }),
            ("apiKeys", ApiKeyIds.ToDictionary(id => id, id => apiKeys.Flag(id))),
            ("recovered", current.Recovery));
    }

    public JsonElement ExportData()
    {
        var data = Object(Data);
        (data["qweather"] as JsonObject)?.Remove("keyEnc");
        data.Remove("apiKeys");
        data.Remove("position");
        data.Remove("nativePosition");
        data["schemaVersion"] = SchemaVersion;
        data["exportedAt"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        data["app"] = "glass-weather";
        return ToJson(data);
    }

    public async Task<ConfigImportResult> ImportAsync(JsonElement incoming, CancellationToken token = default)
    {
        if (incoming.ValueKind != JsonValueKind.Object || incoming.Get("locations").ValueKind != JsonValueKind.Array)
            return new(false, "不是有效的配置文件");
        if (incoming.Get("locations").Rows().Any(l => l.Get("lat").ValueKind != JsonValueKind.Number ||
            l.Get("lon").ValueKind != JsonValueKind.Number || l.Num("lat") is null or < -90 or > 90 ||
            l.Num("lon") is null or < -180 or > 180))
            return new(false, "地点数据有误（经纬度无效）");
        var data = Object(incoming);
        if (Version(data) > SchemaVersion) return new(false, "配置来自更新版本的程序，请先升级");
        var (imported, _) = Migrate(data);
        if (imported["qweather"] is JsonObject qw) qw.Remove("keyEnc");
        else imported.Remove("qweather");
        imported.Remove("apiKeys");
        foreach (var name in new[] { "exportedAt", "app", "position", "nativePosition" }) imported.Remove(name);
        await ApplyAsync(ToJson(imported), token).ConfigureAwait(false);
        return new(true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        shutdown.Cancel();
        shutdown.Dispose();
    }
}
