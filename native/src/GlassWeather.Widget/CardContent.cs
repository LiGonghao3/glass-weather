using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core;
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

internal sealed record PanelGeometry(CardPage? Page, float Height, CardBounds Hours, int HourCount, float FooterY)
{
    public const float FooterButtonWidth = 28, RefreshX = 262, SettingsX = 298;
    public static PanelGeometry Empty { get; } = new(null, 0, default, 0, 0);
    public float MaxVertical => Math.Max(0, Height - (CardState.CARD_H_MAX - CardState.CARD_H_COMPACT));
    public float MaxHorizontal => Math.Max(0, HourCount * 44 - 2 - Hours.Width);
}

internal enum CardAction { None, City, Refresh, Settings }
internal sealed record CardView(CardPage Page, CardPage? Previous, long SwitchedAt, int Direction, bool Hover, int DotHover,
    bool DotsHover, CardAction ButtonHover, float Vertical, float Horizontal, long ToastAt)
{
    public static CardView Empty { get; } = new(new(null, 0, 0, 0), null, 0, 0, false, -1, false, CardAction.None, 0, 0, 0);
}

internal static class CardContent
{
    private static readonly (int Temperature, uint Color)[] TemperatureStops =
    [
        (-10, 0x5e5ce6), (0, 0x5ac8fa), (12, 0x64d2a0), (20, 0xffd60a), (28, 0xff9f0a), (36, 0xff453a)
    ];
    private static readonly Regex LabelSuffix = new(" IFS.*| GRAPES");

    /// <summary>Display units; set from config `units` by WidgetWindow (docs/settings-i18n.md 5.7).</summary>
    public static Units Units { get; set; } = Units.From(default);

    /// <summary>A temperature in the display unit, rounded, without the degree sign.</summary>
    public static string Temp(double? celsius) => Units.TempText(celsius);

    /// <summary>The weather words: the fine-grained `detail` when the engine has one, else the fused category.</summary>
    public static string Condition(JsonElement x) =>
        (x.NonEmpty("detail") is { } d ? Tr.Maybe("wx." + d) : null) ?? (x.NonEmpty("cat") is { } c ? Tr.Maybe("wx." + c) : null) ?? x.Text("catZh") ?? "";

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
    public static Color4 Aqi(double? aqi) => Color(aqi switch
    {
        null => 0x999999, <= 50 => 0x4cd964, <= 100 => 0xffd60a, <= 150 => 0xff9f0a,
        <= 200 => 0xff453a, <= 300 => 0xbf5af2, _ => 0xa2324a
    });
    public static Color4 Color(uint rgb, float alpha = 1) =>
        new(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha);
    public static Color4 TemperatureColor(double t)
    {
        if (t <= TemperatureStops[0].Temperature) return Color(TemperatureStops[0].Color);
        for (var i = 1; i < TemperatureStops.Length; i++)
        {
            var (lo, a) = TemperatureStops[i - 1];
            var (hi, b) = TemperatureStops[i];
            if (t > hi) continue;
            var k = (t - lo) / (hi - lo);
            uint Channel(int shift) => (uint)WeatherJson.Round(((a >> shift) & 255) * (1 - k) + ((b >> shift) & 255) * k);
            return Color((Channel(16) << 16) | (Channel(8) << 8) | Channel(0));
        }
        return Color(TemperatureStops[^1].Color);
    }
    public static string Icon(JsonElement conditions, bool? day = null)
    {
        // Each category names the drawing it uses (codes.js / WeatherCodes `icon`): 小雨 → rain, 暴雨 → heavyRain,
        // 冻雨 → sleet, 小雪/大雪/暴雪 → snow. Using the category name itself (as the Electron renderer did) sent those six to
        // the plain-cloud "unknown" drawing: a cloud with a rain chance but no drops, and since backtest #5 maps the models'
        // small-amount codes to 小雨, that was most rainy hours (2026-11-21).
        var cat = conditions.Text("cat");
        return cat == null || !WeatherCodes.Categories.TryGetValue(cat, out var info) ? "unknown"
            : info.Icon + ((day ?? conditions.Boolean("isDay")) != false ? "" : "-night");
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
            return WeatherCodes.Categories[ChanceKind(item)].Icon + ((day ?? item.Boolean("isDay")) != false ? "" : "-night");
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
        var rain = result.Get("hourly").Rows().Skip(1).Take(12).FirstOrDefault(h => h.Num("pop") >= 50);
        if (!rain.HasValue()) return (Tr.T("card.nowcast.dry"), false);
        var time = rain.Epoch("t") ?? page.Now;
        // the hour's own category when it says what falls (小雪, 雷阵雨 …), else the kind its temperature suggests
        var cat = rain.Text("cat");
        var what = cat != null && WeatherCodes.Categories.TryGetValue(cat, out var info) && info.Precipitation
            ? (info.Icon is "snow" ? Tr.T("card.what.snow") : info.Icon is "sleet" ? Tr.T("card.what.sleet") : Tr.T("card.what.rain")) : ChanceWord(rain);
        return (Tr.T("card.nowcast.maybe", ("h", LocalTime(time, page.Offset).Hour), ("what", what),
            ("pop", Value(rain.Num("pop")))), true);
    }
    // The next two hours from the minute-by-minute nowcast: starting, stopping, continuing or dry.
    private static (string Text, bool Wet)? MinuteText(JsonElement minutely, long now)
    {
        var items = minutely.Get("items").Rows().Where(m => m.Epoch("t") is { } t && t > now - 5 * 60_000).ToArray();
        if (items.Length < 6) return null;
        var first = Array.FindIndex(items, m => m.Num("precip") > 0);
        if (first < 0) return (Tr.T("card.nowcast.none2h"), false);
        var snowy = items.Where(m => m.Num("precip") > 0).Count(m => m.Text("type") == "snow") * 2 > items.Count(m => m.Num("precip") > 0);
        var what = snowy ? Tr.T("card.what.snow") : Tr.T("card.what.rain");
        long Minutes(JsonElement m) => Math.Max(5, (long)Math.Round(((m.Epoch("t") ?? now) - now) / 300_000d) * 5);
        string Cap(string text) => text.Length > 0 ? char.ToUpper(text[0], Tr.Culture) + text[1..] : text;
        if (first > 0) return (Cap(Tr.T("card.nowcast.starts", ("what", what), ("m", Minutes(items[first])))), true);
        var stop = Array.FindIndex(items, m => !(m.Num("precip") > 0));
        return stop < 0 ? (Cap(Tr.T("card.nowcast.continues", ("what", what))), true)
            : (Cap(Tr.T("card.nowcast.stops", ("what", what), ("m", Minutes(items[stop])))), true);
    }

    // ---- official weather warnings (WeatherService "alerts"): shown only while one is in force ----
    public static JsonElement[] Warnings(CardPage page) => page.Result.Get("alerts").Rows()
        .Where(a => (a.Epoch("expires") ?? (a.Epoch("sent") ?? 0) + 24 * 3_600_000L) > page.Now).ToArray();
    public static Color4 WarningColor(string? level, float alpha = 1) => Color(level switch
    {
        "red" => 0xff453a, "orange" => 0xff9f0a, "yellow" => 0xffd60a, "blue" => 0x3b9dff, _ => 0x8e8e93
    }, alpha);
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
