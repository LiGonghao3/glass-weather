using GlassWeather.Core.Text;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWeather.Core.Alerts;

/// <summary>
/// A warning in force at a location, as the card shows it. Level: red, orange, yellow, blue, or null when the service
/// gives none (the colour scale of the CMA, MeteoAlarm and most others; otherwise mapped from CAP severity).
/// </summary>
public sealed record WeatherAlert(string Id, string Source, string SourceName, string Title, string? Level, string? Event,
    string? Severity, string? Headline, string? Description, string? Instruction, string? Issuer, string? Area,
    long? Sent, long? Onset, long? Expires, string? Language = null, string? Type = null,
    string? Web = null);

public sealed record AlertResult(IReadOnlyList<WeatherAlert> Alerts, IReadOnlyList<string> Sources,
    IReadOnlyList<string> FailedSources, IReadOnlyList<string> Errors);

/// <summary>
/// Official weather warnings for a position, from the services of alert-sources.json. Feeds are shared by all locations
/// and asked again at most every few minutes (conditional requests); a CAP document is downloaded once and kept while
/// it may still be in force. Nothing here needs a key or sends more than the position (and that only to the NWS).
/// </summary>
public sealed class AlertService
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    private const long FeedReuse = 4 * Minute;           // locations refreshed together share one download of a feed
    private const long NoExpiryKeep = 24 * Hour;         // CAP without <expires>: in force until updated, cancelled or a day old
    private const long OldItem = 14 * 24 * Hour;         // feed entries older than this are history, not warnings in force
    private const long RetryFailed = 30 * Minute;
    private const long RetryTransientFailed = 5 * Minute;
    private const int MaxNewDocuments = 150;             // per feed and refresh: the first visit of a big national feed
    private const int Parallel = 4;

    private sealed record FeedState(IReadOnlyList<CapFeedItem> Items, DateTimeOffset? LastModified, long FetchedAt);
    private sealed record Cached(CapAlert Alert, string Feed, long SeenAt);

    private readonly IAlertHttp http;
    private readonly IWeatherHttp json;
    private readonly TimeProvider time;
    private readonly IReadOnlyList<AlertSource> sources;
    private readonly ConcurrentDictionary<string, FeedState> feeds = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> feedGates = new();
    private readonly ConcurrentDictionary<string, Cached> documents = new();   // CAP url -> parsed alert
    private readonly ConcurrentDictionary<string, long> failed = new();       // CAP url -> do not ask before

    public AlertService(IAlertHttp? http = null, IWeatherHttp? json = null, TimeProvider? time = null,
        IReadOnlyList<AlertSource>? sources = null)
    {
        this.http = http ?? new AlertHttp();
        this.json = json ?? new WeatherHttp();
        this.time = time ?? TimeProvider.System;
        this.sources = sources ?? AlertSources.All;
    }

    private long Now => time.GetUtcNow().ToUnixTimeMilliseconds();

    public async Task<AlertResult> FetchAsync(double lat, double lon, CancellationToken token = default)
    {
        var use = AlertSources.For(lat, lon, sources);
        var alerts = new List<WeatherAlert>();
        var errors = new List<string>();
        var failedSources = new List<string>();
        await Task.WhenAll(use.Select(async source =>
        {
            try
            {
                var found = source.Match == "nws" ? await NwsAsync(source, lat, lon, token).ConfigureAwait(false)
                    : await FeedAlertsAsync(source, lat, lon, token).ConfigureAwait(false);
                lock (alerts) alerts.AddRange(found);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lock (alerts)
                {
                    failedSources.Add(source.Id);
                    errors.Add($"预警（{source.Name}）: {ex.Message}");
                }
            }
        })).ConfigureAwait(false);
        return new(Sort(alerts), use.Select(s => s.Id).ToArray(), failedSources, errors);
    }

    internal static IReadOnlyList<WeatherAlert> Sort(IEnumerable<WeatherAlert> alerts) =>
        alerts.GroupBy(a => a.Id).Select(g => g.First())
            .OrderByDescending(a => Rank(a.Level)).ThenByDescending(a => a.Sent ?? 0).ToArray();

    private static int Rank(string? level) => level switch { "red" => 4, "orange" => 3, "yellow" => 2, "blue" => 1, _ => 0 };

    // ---- feeds of CAP documents ----

    private async Task<IReadOnlyList<CapFeedItem>> FeedAsync(string url, CancellationToken token)
    {
        var gate = feedGates.GetOrAdd(url, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = Now;
            feeds.TryGetValue(url, out var known);
            if (known != null && now - known.FetchedAt < FeedReuse) return known.Items;
            var response = await http.GetAsync(url, known?.LastModified, token).ConfigureAwait(false);
            if (response.Status == System.Net.HttpStatusCode.NotModified && known != null)
            {
                feeds[url] = known with { FetchedAt = now };
                return known.Items;
            }
            if (!response.Ok) throw new InvalidOperationException($"HTTP {(int)response.Status}");
            var items = Cap.ParseFeed(response.Body);
            feeds[url] = new(items, response.LastModified, now);
            return items;
        }
        finally { gate.Release(); }
    }

    private async Task<IReadOnlyList<WeatherAlert>> FeedAlertsAsync(AlertSource source, double lat, double lon, CancellationToken token)
    {
        var now = Now;
        var counties = source.Match == "cn" ? CnCounties.At(lat, lon) ?? [] : [];
        var url = source.Feeds[0];
        var items = await FeedAsync(url, token).ConfigureAwait(false);
        var current = items.Where(i => (i.Expires ?? long.MaxValue) > now && (i.Published ?? now) > now - OldItem)
            // the CMA's identifiers start with the issuing observatory's code: only nearby observatories can warn here
            .Where(i => source.Match != "cn" || Issuer(i.Guid ?? i.Embedded?.Identifier) is not { } issuer || Concerns(issuer, counties))
            .OrderByDescending(i => i.Published ?? 0).ToArray();

        var alerts = new List<CapAlert>();
        var fetch = new List<string>();
        foreach (var item in current)
        {
            if (item.Embedded != null) alerts.Add(item.Embedded);
            else if (item.Url == null) continue;
            else if (documents.TryGetValue(item.Url, out var cached))
            {
                documents[item.Url] = cached with { SeenAt = now };
                alerts.Add(cached.Alert);
            }
            else if (failed.GetValueOrDefault(item.Url) <= now && fetch.Count < MaxNewDocuments) fetch.Add(item.Url);
        }
        using (var slots = new SemaphoreSlim(Parallel))
            await Task.WhenAll(fetch.Select(async doc =>
            {
                await slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var response = await http.GetAsync(doc, null, token).ConfigureAwait(false);
                    if (!response.Ok)
                    {
                        failed[doc] = now + (WeatherHttp.IsTransientStatus(response.Status) ? RetryTransientFailed : RetryFailed);
                        return;
                    }
                    var alert = Cap.ParseAlert(response.Body);
                    documents[doc] = new(alert, url, now);
                    lock (alerts) alerts.Add(alert);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException)
                {
                    failed[doc] = now + RetryTransientFailed;
                }
                catch (Exception) { failed[doc] = now + RetryFailed; }
                finally { slots.Release(); }
            })).ConfigureAwait(false);

        // A warning that has scrolled out of a busy feed (the CMA's lists about a day) is still in force: keep what was
        // seen before the oldest entry. One that vanished from inside the window was withdrawn.
        // (the whole feed counts here, not just the entries of observatories near this location)
        var oldest = items.Count == 0 ? now : items.Min(i => i.Published ?? now);
        var listed = items.Select(i => i.Url).OfType<string>().ToHashSet();
        foreach (var (doc, cached) in documents)
        {
            if (cached.Feed != url || listed.Contains(doc)) continue;
            if (Expiry(cached.Alert) <= now || now - cached.SeenAt > 3 * 24 * Hour) documents.TryRemove(doc, out _);
            else if ((cached.Alert.Sent ?? 0) < oldest) alerts.Add(cached.Alert);
        }
        foreach (var (doc, until) in failed) if (until <= now) failed.TryRemove(doc, out _);

        return InForce(alerts, now).Where(a => Applies(source, a, lat, lon, counties))
            .Select(a => Describe(source, a, lat: lat, lon: lon)).ToArray();
    }

    /// <summary>Alerts not replaced by an update or cancel, actual, public and not expired.</summary>
    internal static IEnumerable<CapAlert> InForce(IReadOnlyCollection<CapAlert> alerts, long now)
    {
        var replaced = alerts.SelectMany(a => a.References).ToHashSet();
        return alerts.Where(a => !replaced.Contains(a.Identifier) && a.MsgType is not ("Cancel" or "Ack" or "Error") &&
            a.Status is null or "Actual" && a.Scope is null or "Public" && Expiry(a) > now)
            .GroupBy(a => a.Identifier).Select(g => g.First());
    }

    internal static long Expiry(CapAlert alert) =>
        alert.Infos.Select(i => i.Expires).Where(e => e != null).Max()
        ?? (alert.Sent ?? alert.Infos.Select(i => i.Effective).FirstOrDefault(e => e != null) ?? 0) + NoExpiryKeep;

    // ---- where a warning applies ----

    // "14062341600000_20261210165400" -> "140623"
    internal static string? Issuer(string? identifier) =>
        identifier != null && Regex.Match(identifier, @"^(\d{6})\d*_") is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Whether a CMA code (6 or 12 digits) covers one of these county codes: same county, its city, or province.</summary>
    internal static bool Concerns(string code, IReadOnlyList<string> counties)
    {
        if (code.Length < 6 || !code.All(char.IsAsciiDigit)) return false;
        var c = code[..6];
        // a national centre ("10…") or anything else that is not a province code: its areas decide
        if (c[..2] is "10" or "00") return true;
        return counties.Any(k => c[2..] == "0000" ? k[..2] == c[..2] : c[4..] == "00" ? k[..4] == c[..4] : k == c);
    }

    internal static bool Applies(AlertSource source, CapAlert alert, double lat, double lon, IReadOnlyList<string> counties)
    {
        switch (source.Match)
        {
            case "territory":
                return true;
            case "cn":
            {
                var codes = alert.Infos.SelectMany(i => i.Areas).SelectMany(a => a.Geocodes).Select(g => g.Value)
                    .Where(v => v.Length >= 6 && v.All(char.IsAsciiDigit)).ToArray();
                // a township-level area still counts for the whole county: positions are only placed in counties
                return codes.Length > 0 ? codes.Any(c => Concerns(c, counties) && c[..2] is not ("10" or "00"))
                    : Issuer(alert.Identifier) is { } issuer && Concerns(issuer, counties) && issuer[..2] is not ("10" or "00");
            }
            default:
                return alert.Infos.SelectMany(i => i.Areas).Any(a =>
                    a.Polygons.Any(p => Geo.MapOffset.Inside(p, lat, lon)) ||
                    a.Circles.Any(c => Providers.ProviderData.HaversineKm(new(lat, lon), new(c.Lat, c.Lon)) <= c.Km));
        }
    }

    // ---- what the card shows ----

    private static readonly Regex Colour = new(@"(红|紅|red)|(橙|orange)|(黄|黃|amber|yellow)|(蓝|藍|blue)|(黑|black)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? LevelOf(string? text)
    {
        var m = Colour.Match(text ?? "");
        return !m.Success ? null : m.Groups[1].Success || m.Groups[5].Success ? "red" : m.Groups[2].Success ? "orange"
            : m.Groups[3].Success ? "yellow" : "blue";
    }

    private static string? SeverityLevel(string? severity) => severity switch
    {
        "Extreme" => "red", "Severe" => "orange", "Moderate" => "yellow", "Minor" => "blue", _ => null
    };

    // The official text in the interface language when the alert has it, else English, else the issuer's own
    // (docs/settings-i18n.md 7). Chinese: the right script first, then the other one, before English.
    internal static CapInfo? Best(IReadOnlyList<CapInfo> infos, string ui)
    {
        static bool Is(CapInfo i, params string[] tags) => i.Language is { } l &&
            tags.Any(t => l.Equals(t, StringComparison.OrdinalIgnoreCase) || l.StartsWith(t + "-", StringComparison.OrdinalIgnoreCase));
        var mine = ui switch
        {
            "zh-Hans" => infos.FirstOrDefault(i => Is(i, "zh-CN", "zh-SG", "zh-Hans") || string.Equals(i.Language, "zh", StringComparison.OrdinalIgnoreCase)),
            "zh-Hant" => infos.FirstOrDefault(i => Is(i, "zh-TW", "zh-HK", "zh-MO", "zh-Hant")),
            _ => infos.FirstOrDefault(i => Is(i, ui))
        };
        if (ui.StartsWith("zh", StringComparison.Ordinal)) mine ??= infos.FirstOrDefault(i => Is(i, "zh"));
        return mine ?? infos.FirstOrDefault(i => Is(i, "en")) ?? infos.FirstOrDefault();
    }

    // China Meteorological Administration warning types (GB/T 27962), read from the Chinese text: shown translated in
    // other languages as "{type} · {level}" (docs/settings-i18n.md 7.4). Longer names first (雷雨大风 before 大风).
    private static readonly (string Zh, string Code)[] CmaTypes =
    [
        ("雷雨大风", "thunderGust"), ("持续低温", "prolongedCold"), ("道路结冰", "roadIcing"), ("电线积冰", "wireIcing"),
        ("森林火险", "forestFire"), ("森林(草原)火险", "forestFire"), ("森林（草原）火险", "forestFire"), ("草原火险", "grasslandFire"),
        ("强对流", "severeConvection"), ("沙尘暴", "sandstorm"), ("台风", "typhoon"), ("暴雨", "rainstorm"), ("暴雪", "snowstorm"),
        ("寒潮", "coldWave"), ("大风", "gale"), ("高温", "heat"), ("干旱", "drought"), ("雷电", "lightning"), ("冰雹", "hail"),
        ("霜冻", "frost"), ("大雾", "fog"), ("霾", "haze"), ("低温", "lowTemp"), ("寒冷", "cold"), ("臭氧", "ozone"), ("冰冻", "freeze"),
    ];

    internal static string? CmaType(string? zhEvent)
    {
        if (string.IsNullOrEmpty(zhEvent)) return null;
        var e = Regex.Replace(zhEvent, "(红色|橙色|黄色|蓝色)?(预警|預警)(信号|信號)?$", "");
        return CmaTypes.FirstOrDefault(t => e == t.Zh).Code ?? CmaTypes.FirstOrDefault(t => e.StartsWith(t.Zh, StringComparison.Ordinal)).Code;
    }

    // Hong Kong Observatory signals (matched from either Chinese or English CAP `<event>`).
    private static readonly (string Pattern, string Code)[] HkoZhTypes =
    [
        ("十號", "hko.tc10"), ("十号", "hko.tc10"),
        ("九號", "hko.tc9"), ("九号", "hko.tc9"),
        ("八號", "hko.tc8"), ("八号", "hko.tc8"),
        ("三號", "hko.tc3"), ("三号", "hko.tc3"),
        ("一號", "hko.tc1"), ("一号", "hko.tc1"),
        ("黑色暴雨", "hko.rainBlack"), ("紅色暴雨", "hko.rainRed"), ("红色暴雨", "hko.rainRed"), ("黃色暴雨", "hko.rainAmber"), ("黄色暴雨", "hko.rainAmber"),
        ("雷暴", "hko.thunderstorm"), ("強烈季候風", "hko.monsoon"), ("强烈季候风", "hko.monsoon"),
        ("寒冷天氣", "hko.cold"), ("寒冷天气", "hko.cold"), ("酷熱天氣", "hko.veryHot"), ("酷热天气", "hko.veryHot"),
        ("霜凍", "hko.frost"), ("霜冻", "hko.frost"),
        ("紅色火災", "hko.fireRed"), ("红色火灾", "hko.fireRed"), ("黃色火災", "hko.fireYellow"), ("黄色火灾", "hko.fireYellow"),
        ("山泥傾瀉", "hko.landslip"), ("山泥倾泻", "hko.landslip"),
        ("新界北部水浸", "hko.floodingNT"), ("海嘯", "hko.tsunami"), ("海啸", "hko.tsunami"),
    ];

    private static readonly (string Pattern, string Code)[] HkoEnTypes =
    [
        ("No. 10", "hko.tc10"), ("No.10", "hko.tc10"), ("Hurricane Signal", "hko.tc10"),
        ("No. 9", "hko.tc9"), ("No.9", "hko.tc9"),
        ("No. 8", "hko.tc8"), ("No.8", "hko.tc8"),
        ("No. 3", "hko.tc3"), ("No.3", "hko.tc3"),
        ("No. 1", "hko.tc1"), ("No.1", "hko.tc1"), ("Standby Signal", "hko.tc1"),
        ("Black Rainstorm", "hko.rainBlack"), ("Red Rainstorm", "hko.rainRed"), ("Amber Rainstorm", "hko.rainAmber"),
        ("Thunderstorm", "hko.thunderstorm"), ("Strong Monsoon", "hko.monsoon"),
        ("Cold Weather", "hko.cold"), ("Very Hot Weather", "hko.veryHot"), ("Frost", "hko.frost"),
        ("Red Fire Danger", "hko.fireRed"), ("Yellow Fire Danger", "hko.fireYellow"),
        ("Landslip", "hko.landslip"), ("Flooding in the northern New Territories", "hko.floodingNT"), ("Tsunami", "hko.tsunami"),
    ];

    internal static string? HkoType(string? zhEvent, string? enEvent)
    {
        if (!string.IsNullOrEmpty(zhEvent))
            foreach (var (p, code) in HkoZhTypes)
                if (zhEvent.Contains(p, StringComparison.Ordinal)) return code;
        if (!string.IsNullOrEmpty(enEvent))
            foreach (var (p, code) in HkoEnTypes)
                if (enEvent.Contains(p, StringComparison.OrdinalIgnoreCase)) return code;
        return null;
    }

    // "右玉县气象台发布道路结冰橙色预警[Ⅱ级/严重]": issuer 右玉县气象台, signal 道路结冰橙色预警
    private static readonly Regex ChineseIssuer = new(@"^(.{2,20}?(?:气象台|氣象台|气象局|氣象局|天文台|气象中心|氣象中心))");
    private static readonly Regex ChineseVerb = new(@"^(?:继续|繼續|将|已)?(?:发布|發布|发出|發出|更新|升级|升級|降级|降級|变更|變更|改发|改發)");
    private static readonly Regex ChineseSignal = new(@"^(.{1,16}?(?:预警|預警|警告)(?:信号|信號)?)");

    /// <summary>
    /// The web page a click on a warning opens: the service's page of this very warning or place when alert-sources.json has
    /// one ("{id}", "{lat}" and "{lon}" filled in), else the page the warning names, else the service's site. Null: none.
    /// The address comes from the network and is handed to Windows, so only web addresses count.
    /// </summary>
    internal static string? PageOf(AlertSource source, string id, string? web, double lat, double lon)
    {
        static string? Checked(string? text) => Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.Host.Length > 0 && uri.UserInfo.Length == 0
                ? uri.AbsoluteUri : null;
        if (source.Page?.Contains('{') != true) return Checked(web) ?? Checked(source.Page);
        return Checked(source.Page.Replace("{id}", Uri.EscapeDataString(id))
            .Replace("{lat}", Providers.ProviderData.Fixed(lat, 4)).Replace("{lon}", Providers.ProviderData.Fixed(lon, 4)));
    }

    internal static WeatherAlert Describe(AlertSource source, CapAlert alert, string? ui = null, double lat = 0, double lon = 0)
    {
        var info = Best(alert.Infos, ui ?? Tr.Current.Code);
        var headline = info?.Headline;
        string? issuer = null, signal = null;
        if (headline != null && Regex.IsMatch(headline, @"\p{IsCJKUnifiedIdeographs}"))
        {
            var m = ChineseIssuer.Match(headline);
            issuer = m.Success ? m.Groups[1].Value : null;
            var rest = ChineseVerb.Replace(headline[(issuer?.Length ?? 0)..].TrimStart(), "");
            var s = ChineseSignal.Match(rest);
            signal = s.Success ? s.Groups[1].Value : null;
        }
        var parameterLevel = info?.Parameters.Where(p => Regex.IsMatch(p.Name, "awareness_level|colou?r|level", RegexOptions.IgnoreCase))
            .Select(p => LevelOf(p.Value)).FirstOrDefault(l => l != null);
        var level = LevelOf(signal) ?? parameterLevel ?? SeverityLevel(info?.Severity);
        var title = signal ?? (info?.Event is { Length: > 0 } e ? char.ToUpperInvariant(e[0]) + e[1..] : headline ?? "");
        long? expires = alert.Infos.Any(i => i.Expires != null) ? Expiry(alert) : null;
        var zhEvent = alert.Infos.FirstOrDefault(i => i.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true)?.Event;
        var enEvent = alert.Infos.FirstOrDefault(i => i.Language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true)?.Event;
        var type = source.Id == "hk-hko-xx" ? HkoType(zhEvent ?? info?.Event, enEvent ?? info?.Event) : CmaType(zhEvent);
        return new(alert.Identifier, source.Id, source.Name, title, level, info?.Event, info?.Severity, headline,
            info?.Description, info?.Instruction, issuer ?? info?.SenderName ?? source.Name,
            info?.Areas.FirstOrDefault()?.Desc, alert.Sent, info?.Onset ?? info?.Effective, expires, info?.Language, type,
            PageOf(source, alert.Identifier, info?.Web ?? alert.Infos.Select(i => i.Web).FirstOrDefault(w => w != null), lat, lon));
    }

    // ---- US: the NWS answers for a point ----

    private async Task<IReadOnlyList<WeatherAlert>> NwsAsync(AlertSource source, double lat, double lon, CancellationToken token)
    {
        var url = source.Feeds[0].Replace("{lat}", Providers.ProviderData.Fixed(lat, 4))
            .Replace("{lon}", Providers.ProviderData.Fixed(lon, 4));
        var response = await json.GetAsync(url, token, new Dictionary<string, string>
        {
            ["User-Agent"] = Providers.ProviderData.UserAgent, ["Accept"] = "application/geo+json"
        }).ConfigureAwait(false);
        // the boxes are coarse (Toronto is inside the US one): a point the NWS does not cover is answered with 400 / 404
        if ((int)response.Status is 400 or 404) return [];
        if (!response.Ok) throw new InvalidOperationException($"HTTP {(int)response.Status}");
        return ParseNws(source, response.Body, Now, lat, lon);
    }

    internal static IReadOnlyList<WeatherAlert> ParseNws(AlertSource source, JsonElement body, long now,
        double lat = 0, double lon = 0) =>
        body.Get("features").Rows().Select(f => f.Get("properties"))
            .Where(p => p.Text("status") is null or "Actual" && p.Text("messageType") is not "Cancel")
            .Select(p =>
            {
                var expires = WeatherJson.ParseTime(p.Text("ends")) ?? WeatherJson.ParseTime(p.Text("expires"));
                return new WeatherAlert(p.Text("id") ?? "", source.Id, source.Name, p.Text("event") ?? "Weather alert",
                    SeverityLevel(p.Text("severity")), p.Text("event"), p.Text("severity"), p.Text("headline"),
                    p.Text("description"), p.Text("instruction"), p.Text("senderName") ?? source.Name, p.Text("areaDesc"),
                    WeatherJson.ParseTime(p.Text("sent")), WeatherJson.ParseTime(p.Text("onset")) ?? WeatherJson.ParseTime(p.Text("effective")),
                    expires, "en-US", Web: PageOf(source, p.Text("id") ?? "", p.Text("web"), lat, lon));
            })
            .Where(a => (a.Expires ?? long.MaxValue) > now).ToArray();
}
