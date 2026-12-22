using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core;
using GlassWeather.Core.Notify;
using GlassWeather.Core.Text;
using Vortice.Mathematics;

namespace GlassWeather.Widget;

internal sealed record CardPage(WeatherLocationState? Location, int Selected, int Count, long Now)
{
    public JsonElement Result => Location?.Result ?? default;
    public JsonElement Current => Result.Get("current");
    public int Offset => (int)(Result.Num("tzOffset") ?? 28800);
}

internal readonly record struct CardBounds(float X, float Y, float Width, float Height)
{
    public bool Contains(float x, float y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
}

/// <summary>A clickable line of the expanded panel (the attribution a data platform asks for), in panel coordinates.</summary>
internal readonly record struct CardLink(CardBounds Bounds, string Url);

internal sealed record PanelGeometry(CardPage? Page, float Height, CardBounds Hours, int HourCount, float FooterY,
    IReadOnlyList<CardLink>? Links = null)
{
    public const float RefreshX = 262, SettingsX = 298;
    public static PanelGeometry Empty { get; } = new(null, 0, default, 0, 0);
    /// <summary>How far the panel scrolls in a card of this height (CardState.OpenH).</summary>
    public float MaxVertical(float openHeight) => Math.Max(0, Height - (openHeight - CardState.CARD_H_COMPACT));
    public float MaxHorizontal => Math.Max(0, HourCount * 44 - 2 - Hours.Width);
}

internal enum CardAction { None, City, Refresh, Settings, Link }
internal sealed record CardView(CardPage Page, CardPage? Previous, long SwitchedAt, int Direction, bool Hover, int DotHover,
    bool DotsHover, CardAction ButtonHover, float Vertical, float Horizontal, long ToastAt, int LinkHover = -1)
{
    public static CardView Empty { get; } = new(new(null, 0, 0, 0), null, 0, 0, false, -1, false, CardAction.None, 0, 0, 0);
}

internal static class CardContent
{
    private static readonly Regex LabelSuffix = new(" IFS.*| GRAPES");

    /// <summary>Display units; set from config `units` by WidgetWindow (docs/settings-i18n.md 5.7).</summary>
    public static Units Units { get; set; } = Units.From(default);

    /// <summary>A temperature in the display unit, rounded, without the degree sign.</summary>
    public static string Temp(double? celsius) => Units.TempText(celsius);

    /// <summary>The weather words: the fine-grained detail (<see cref="Detail"/>) when there is one, else the fused category.</summary>
    public static string Condition(JsonElement x) =>
        (Detail(x) is { } d ? Tr.Maybe("wx." + d) : null) ?? (x.NonEmpty("cat") is { } c ? Tr.Maybe("wx." + c) : null) ?? x.Text("catZh") ?? "";

    /// <summary>Wind of Beaufort 6 or more (≥ 39 km/h, the fused mean wind of "now") turns a dry sky into 大风: CMA's
    /// blue gale warning starts at a mean of force 6. Display only; forecast hours and days carry no fused wind, so there
    /// windy comes only from the sources that say so (the engine's `windy` detail).</summary>
    public const int WindyScale = 6;

    /// <summary>The engine's `detail`, or `windy` for a sky category (clear … overcast) with a strong fused wind.</summary>
    public static string? Detail(JsonElement x) => x.NonEmpty("detail")
        ?? (x.Text("cat") is "clear" or "few" or "partly" or "overcast" && x.Num("windScale") >= WindyScale ? "windy" : null);

    /// <summary>"东北风" from `windDeg` (eight points); "风" when there is no direction.</summary>
    public static string WindName(JsonElement c) => c.Num("windDeg") is not { } deg || !double.IsFinite(deg) ? Tr.T("card.wind")
        : ((int)Math.Round(((deg % 360) + 360) % 360 / 45) % 8) switch
        {
            0 => Tr.T("wind.n"), 1 => Tr.T("wind.ne"), 2 => Tr.T("wind.e"), 3 => Tr.T("wind.se"),
            4 => Tr.T("wind.s"), 5 => Tr.T("wind.sw"), 6 => Tr.T("wind.w"), _ => Tr.T("wind.nw"),
        };

    /// <summary>Wind speed for the card: the number (with the force for Beaufort) and the small unit after it.</summary>
    public static (string Value, string Unit) Wind(double? kmh)
    {
        if (kmh is not { } v || !double.IsFinite(v)) return ("--", "");
        var round = Tr.Num(Math.Floor(Units.WindValue(v) + 0.5));
        return Units.Wind switch
        {
            "bft" => (Tr.T("card.wind.bft", ("force", Units.BeaufortOf(v)), ("v", round)), "km/h"),
            "ms" => (Tr.Num(Units.WindValue(v), 1), "m/s"),
            "mph" => (round, "mph"),
            "kn" => (round, Tr.T("unit.short.kn")),
            _ => (round, "km/h"),
        };
    }

    /// <summary>AQI category by value (the Chinese and US scales share the breakpoints 50/100/150/200/300).</summary>
    public static string? AqiCategory(JsonElement air) => air.Num("aqi") switch
    {
        null => air.NonEmpty("category"),
        <= 50 => Tr.T("aqi.1"), <= 100 => Tr.T("aqi.2"), <= 150 => Tr.T("aqi.3"),
        <= 200 => Tr.T("aqi.4"), <= 300 => Tr.T("aqi.5"), _ => Tr.T("aqi.6"),
    };

    /// <summary>The category on the compact card: 轻度污染 → 轻度 in Chinese, where the word repeats.</summary>
    public static string AqiShort(JsonElement air) => (AqiCategory(air) ?? "").Replace("污染", "", StringComparison.Ordinal);

    public static string Value(double? number) => number is { } n && double.IsFinite(n)
        ? WeatherJson.Round(n).ToString(CultureInfo.InvariantCulture) : "--";
    public static string LocalHour(long? time, int offset) => time is { } t
        ? Tr.T("card.hour", ("h", LocalTime(t, offset).Hour)) : "--";
    public static string LocalClock(long? time, int offset, string fallback) => time is { } t && t != 0
        ? LocalTime(t, offset).ToString("HH:mm", CultureInfo.InvariantCulture) : fallback;
    public static string Weekday(string? date, int index) => index == 0 ? Tr.T("card.today")
        : DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? Tr.Culture.DateTimeFormat.AbbreviatedDayNames[(int)d.DayOfWeek] : "";
    private static DateTimeOffset LocalTime(long t, int offset) => DateTimeOffset.FromUnixTimeMilliseconds(t + offset * 1000L);
    // Drawings of their own (design/icons.md section 2, 2026-12-14): a detail with one wins over its category (hail and
    // thunder with hail → hail, a tornado, smoke, volcanic ash, squall, wind); then a category with one (小雨, 小雪, 大雪,
    // 暴雪, 冻雨, 暴雨); else the drawing the engine names (WeatherCodes `Icon`).
    private static readonly Dictionary<string, string> DetailIcons = new()
    {
        ["hail"] = "hail", ["thunderHail"] = "hail", ["tornado"] = "tornado", ["smoke"] = "smoke", ["volcanicAsh"] = "ash",
        ["squall"] = "squall", ["windy"] = "windy",
    };
    private static readonly HashSet<string> OwnDrawing = ["lightRain", "lightSnow", "heavySnow", "blizzard", "freezing", "storm"];

    private static string Drawing(string cat) => OwnDrawing.Contains(cat) ? cat : WeatherCodes.Categories[cat].Icon;

    public static string Icon(JsonElement conditions, bool? day = null)
    {
        // A category without a drawing of its own takes the one the engine names (中雨 → rain, 中雪 → snow), never its own
        // name: that used to send six categories to the plain-cloud "unknown" drawing (2026-11-21).
        var cat = conditions.Text("cat");
        var night = (day ?? conditions.Boolean("isDay")) != false ? "" : "-night";
        if (cat == null || !WeatherCodes.Categories.ContainsKey(cat)) return "unknown";
        return (Detail(conditions) is { } d && DetailIcons.TryGetValue(d, out var drawing) ? drawing : Drawing(cat)) + night;
    }

    // A rain chance is shown from this %; the same threshold turns a dry forecast icon into light rain (below)
    public const double ChanceShownFrom = 20;

    // User's choice (2026-11-22): whenever a forecast hour or day shows a rain chance, its icon shows rain. A dry
    // category with a chance ≥ ChanceShownFrom draws the light-rain icon; precipitation categories keep their own (heavy
    // rain, snow …). Display only: the fused category, the rain/no-rain rule (backtest #5) and "现在" are unchanged.
    // This shows rain icons more often than it rains (backtest #5 measured that); the user preferred the consistency.
    // The kind follows the temperature (ChanceKind): at -10 °C a 20 % chance is snow, not rain (2026-12-09).
    public static string ForecastIcon(JsonElement item, bool? day = null)
    {
        var cat = item.Text("cat");
        var wet = cat != null && WeatherCodes.Categories.TryGetValue(cat, out var info) && info.Precipitation;
        if (!wet && item.Num("pop") >= ChanceShownFrom)
            return Drawing(ChanceKind(item)) + ((day ?? item.Boolean("isDay")) != false ? "" : "-night");
        return Icon(item, day);
    }

    // What a chance of precipitation would most likely fall as, from the temperature: an hour's `temp`, or a day's mean of
    // `max` and `min`. Snow at or below 0 °C, sleet below 2 °C, rain above; rain when there is no temperature. A display
    // rule, not a forecast: the fused category, when it says precipitation, keeps its own kind.
    public static string ChanceKind(JsonElement item)
    {
        var temp = item.Num("temp") ?? (item.Num("max") is { } max && item.Num("min") is { } min ? (max + min) / 2 : null);
        return temp switch { <= 0 => "lightSnow", < 2 => "sleet", _ => "lightRain" };
    }

    private static string ChanceWord(JsonElement item) => ChanceKind(item) switch
    {
        "lightSnow" => Tr.T("card.what.snow"), "sleet" => Tr.T("card.what.sleet"), _ => Tr.T("card.what.rain")
    };

    /// <summary>A source's short name for the card (`src.short.{id}`), else the engine's label shortened.</summary>
    public static string SourceShort(JsonElement s) =>
        (s.NonEmpty("source") is { } id ? Tr.Maybe("src.short." + id) : null) ?? ShortLabel(s.Text("label"));

    public static string ShortLabel(string? label)
    {
        var text = label ?? "";
        foreach (var part in new[] { "Open-Meteo ", "天气" })
        {
            var i = text.IndexOf(part, StringComparison.Ordinal);
            if (i >= 0) text = text.Remove(i, part.Length);
        }
        return LabelSuffix.Replace(text, "", 1);
    }

    public static string? SourceTag(JsonElement result)
    {
        if (result.Flag("failed")) return Tr.T("card.offline");
        var missing = result.Get("sources").Rows().Where(s => s.Text("status") is "failed" or "stale").ToArray();
        return missing.Length switch
        {
            0 => null,
            1 => Tr.T("card.source.missing", ("name", SourceShort(missing[0]))),
            _ => Tr.Plural("card.sources.missing", missing.Length)
        };
    }
    public static (string Text, bool Wet) Nowcast(CardPage page)
    {
        var result = page.Result;
        var minutely = result.Get("minutely");
        // QWeather's own sentence is Simplified Chinese (weather requests stay zh); other languages get ours from the minutes
        if (minutely.NonEmpty("summary") is { } summary && Tr.Current.Code == "zh-Hans")
            return (summary, minutely.Get("items").Rows().Any(m => m.Num("precip") > 0));
        if (MinuteText(minutely, page.Now) is { } minuteText) return minuteText;
        if (Falling(page.Current.Text("cat")) is { } falling) return (WhileFalling(page, falling), true);
        var rain = result.Get("hourly").Rows().Skip(1).Take(12).FirstOrDefault(h => h.Num("pop") >= 50);
        if (!rain.HasValue()) return (Tr.T("card.nowcast.dry"), false);
        var time = rain.Epoch("t") ?? page.Now;
        // the hour's own category when it says what falls (小雪, 雷阵雨 …), else the kind its temperature suggests
        var what = Falling(rain.Text("cat")) ?? ChanceWord(rain);
        return (Tr.T("card.nowcast.maybe", ("h", LocalTime(time, page.Offset).Hour), ("what", what),
            ("pop", Value(rain.Num("pop")))), true);
    }
    // Raining or snowing already, and no minute data: when it may stop, not when it may start. Stopped means two dry hours
    // running, since single hours jump around 50 %.
    private static string WhileFalling(CardPage page, string what)
    {
        var hours = page.Result.Get("hourly").Rows().Skip(1).Take(12).ToArray();
        bool Dry(JsonElement h) => !(h.Num("pop") >= 50) && Falling(h.Text("cat")) == null;
        var stop = Array.FindIndex(hours, Dry);
        while (stop >= 0 && stop + 1 < hours.Length && !Dry(hours[stop + 1])) stop = Array.FindIndex(hours, stop + 1, Dry);
        return Cap(stop < 0 ? Tr.T("card.nowcast.lasting", ("what", what))
            : Tr.T("card.nowcast.easing", ("what", what), ("h", LocalTime(hours[stop].Epoch("t") ?? page.Now, page.Offset).Hour)));
    }

    /// <summary>"rain", "snow" or "sleet" when that is what the category is, else null.</summary>
    private static string? Falling(string? cat) =>
        cat == null || !WeatherCodes.Categories.TryGetValue(cat, out var info) || !info.Precipitation ? null
            : Tr.T(info.Icon is "snow" ? "card.what.snow" : info.Icon is "sleet" ? "card.what.sleet" : "card.what.rain");

    private static string Cap(string text) => text.Length > 0 ? char.ToUpper(text[0], Tr.Culture) + text[1..] : text;

    /// <summary>Title and text of a weather notification: the card's own sentences, and which place it is about.</summary>
    public static (string Title, string Text) Notice(Notice notice, CardPage page)
    {
        var place = page.Location?.Location.DisplayName() ?? "";
        var item = notice.Item;
        var time = item.Epoch("t") ?? page.Now;
        if (notice.Kind == NoticeKind.RainSoon)
            return (Cap(Tr.T("card.nowcast.starts", ("what", item.Text("type") == "snow" ? Tr.T("card.what.snow") : Tr.T("card.what.rain")),
                ("m", MinutesUntil(time, page.Now)))), place);
        if (notice.Kind == NoticeKind.RainLater)
            return (Tr.T("card.nowcast.maybe", ("h", LocalTime(time, page.Offset).Hour), ("what", Falling(item.Text("cat")) ?? ChanceWord(item)),
                ("pop", Value(item.Num("pop")))), place);
        var parts = new[] { place, WarningTime(item, page), notice.More > 0 ? Tr.Plural("card.warnings.more", notice.More) : "" };
        return (AlertTitle(item), string.Join(" · ", parts.Where(p => p.Length > 0)));
    }
    private static long MinutesUntil(long time, long now) => Math.Max(5, (long)Math.Round((time - now) / 300_000d) * 5);

    // The next two hours from the minute-by-minute nowcast: starting, stopping, continuing or dry.
    private static (string Text, bool Wet)? MinuteText(JsonElement minutely, long now)
    {
        var items = minutely.Get("items").Rows().Where(m => m.Epoch("t") is { } t && t > now - 5 * 60_000).ToArray();
        if (items.Length < 6) return null;
        var first = Array.FindIndex(items, m => m.Num("precip") > 0);
        if (first < 0) return (Tr.T("card.nowcast.none2h"), false);
        var snowy = items.Where(m => m.Num("precip") > 0).Count(m => m.Text("type") == "snow") * 2 > items.Count(m => m.Num("precip") > 0);
        var what = snowy ? Tr.T("card.what.snow") : Tr.T("card.what.rain");
        long Minutes(JsonElement m) => MinutesUntil(m.Epoch("t") ?? now, now);
        if (first > 0) return (Cap(Tr.T("card.nowcast.starts", ("what", what), ("m", Minutes(items[first])))), true);
        var stop = Array.FindIndex(items, m => !(m.Num("precip") > 0));
        return stop < 0 ? (Cap(Tr.T("card.nowcast.continues", ("what", what))), true)
            : (Cap(Tr.T("card.nowcast.stops", ("what", what), ("m", Minutes(items[stop])))), true);
    }

    // ---- official weather warnings (WeatherService "alerts"): shown only while one is in force ----
    public static JsonElement[] Warnings(CardPage page) => page.Result.Get("alerts").Rows()
        .Where(a => (a.Epoch("expires") ?? (a.Epoch("sent") ?? 0) + 24 * 3_600_000L) > page.Now).ToArray();
    // "至 17:00" today, "至 12日 17:00" later; a warning without an end says when it was issued
    public static string WarningTime(JsonElement alert, CardPage page)
    {
        if (alert.Epoch("expires") is { } end)
        {
            var e = LocalTime(end, page.Offset);
            var time = e.ToString("HH:mm", CultureInfo.InvariantCulture);
            return e.Date == LocalTime(page.Now, page.Offset).Date
                ? Tr.T("card.warning.until", ("time", time))
                : Tr.T("card.warning.untilDay", ("day", e.Day), ("mon", Tr.Culture.DateTimeFormat.GetAbbreviatedMonthName(e.Month)), ("time", time));
        }
        return alert.Epoch("sent") is { } sent
            ? Tr.T("card.warning.issued", ("time", LocalClock(sent, page.Offset, ""))) : "";
    }
    /// <summary>The alert's title: the official one, or "Road icing · Orange" from the CMA type table when the interface is
    /// not Chinese (docs/settings-i18n.md 7.4).</summary>
    public static string AlertTitle(JsonElement alert)
    {
        if (!Tr.Current.Code.StartsWith("zh", StringComparison.Ordinal) && alert.NonEmpty("type") is { } type &&
            Tr.Maybe("alert.type." + type) is { } name)
        {
            if (type.StartsWith("hko.", StringComparison.Ordinal)) return name;
            return alert.NonEmpty("level") is { } level && Tr.Maybe("alert.level." + level) is { } colour
                ? Tr.T("alert.title", ("type", name), ("level", colour)) : name;
        }
        return alert.NonEmpty("title") ?? Tr.T("card.warning.defaultTitle");
    }

    /// <summary>True when the text shown is the issuer's own, in another language than the interface.</summary>
    public static bool AlertInOtherLanguage(JsonElement alert)
    {
        if (alert.NonEmpty("language") is not { } lang) return false;
        var ui = Tr.Current.Code;
        return ui.StartsWith("zh", StringComparison.Ordinal) ? !lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            : !lang.Equals(ui, StringComparison.OrdinalIgnoreCase) && !lang.StartsWith(ui + "-", StringComparison.OrdinalIgnoreCase);
    }

    // who issued it and, when it says more, where: "右玉县气象台", "NWS Little Rock AR · Jackson, AR; Woodruff, AR"
    public static string WarningSource(JsonElement alert)
    {
        var issuer = alert.NonEmpty("issuer") ?? "";
        var area = alert.NonEmpty("area");
        // the CMA's area is the issuer's own county; DWD's is the literal "polygonal event area"
        var original = AlertInOtherLanguage(alert) ? " · " + Tr.T("card.warning.original") : "";
        if (area == null || area.Contains("polygon", StringComparison.OrdinalIgnoreCase) ||
            issuer.StartsWith(area.TrimEnd('县', '区', '市', '旗'), StringComparison.Ordinal)) return issuer + original;
        return (issuer.Length == 0 ? area : issuer + " · " + area) + original;
    }
    public static string Updated(JsonElement result, long now)
    {
        if (result.Epoch("updatedAt") is not { } time || time == 0) return "";
        var min = WeatherJson.Round((now - time) / 60000d);
        return min < 1 ? Tr.T("card.updated.justNow")
            : min < 60 ? Tr.Plural("card.updated.minutes", min)
            : Tr.Plural("card.updated.hours", WeatherJson.Round(min / 60));
    }
    public static float DotsLeft(int count) => CardState.CARD_W - 12 - (count * 14 + 4);
    public static float Progress(long start, int durationMs, long now) =>
        start == 0 ? 1 : Math.Clamp((float)Stopwatch.GetElapsedTime(start, now).TotalMilliseconds / durationMs, 0, 1);

    public static float Ease(float progress, float x1, float y1, float x2, float y2)
    {
        static float Curve(float t, float a, float b) => 3 * (1 - t) * t * ((1 - t) * a + t * b) + t * t * t;
        float lo = 0, hi = 1;
        for (var i = 0; i < 12; i++)
        {
            var mid = (lo + hi) / 2;
            if (Curve(mid, x1, x2) < progress) lo = mid;
            else hi = mid;
        }
        return Curve((lo + hi) / 2, y1, y2);
    }
}
