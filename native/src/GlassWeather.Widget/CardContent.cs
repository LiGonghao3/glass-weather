using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core;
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
    private static readonly string[] Week = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
    private static readonly (int Temperature, uint Color)[] TemperatureStops =
    [
        (-10, 0x5e5ce6), (0, 0x5ac8fa), (12, 0x64d2a0), (20, 0xffd60a), (28, 0xff9f0a), (36, 0xff453a)
    ];
    private static readonly Regex LabelSuffix = new(" IFS.*| GRAPES");

    public static string Value(double? number) => number is { } n && double.IsFinite(n)
        ? WeatherJson.Round(n).ToString(CultureInfo.InvariantCulture) : "--";
    public static string LocalHour(long? time, int offset) => time is { } t
        ? LocalTime(t, offset).Hour.ToString(CultureInfo.InvariantCulture) + "时" : "--";
    public static string LocalClock(long? time, int offset, string fallback) => time is { } t && t != 0
        ? LocalTime(t, offset).ToString("HH:mm", CultureInfo.InvariantCulture) : fallback;
    public static string Weekday(string? date, int index) => index == 0 ? "今天"
        : DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? Week[(int)d.DayOfWeek] : "";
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
        "lightSnow" => "雪", "sleet" => "雨夹雪", _ => "雨"
    };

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
        if (result.Flag("failed")) return "离线";
        var missing = result.Get("sources").Rows().Where(s => s.Text("status") is "failed" or "stale").ToArray();
        return missing.Length switch
        {
            0 => null,
            1 => ShortLabel(missing[0].Text("label")) + "未采集到",
            _ => $"{missing.Length} 个源未采集到"
        };
    }
    public static (string Text, bool Wet) Nowcast(CardPage page)
    {
        var result = page.Result;
        var minutely = result.Get("minutely");
        if (minutely.NonEmpty("summary") is { } summary)
            return (summary, minutely.Get("items").Rows().Any(m => m.Num("precip") > 0));
        var rain = result.Get("hourly").Rows().Skip(1).Take(12).FirstOrDefault(h => h.Num("pop") >= 50);
        if (!rain.HasValue()) return ("未来 12 小时降水概率较低", false);
        var time = rain.Epoch("t") ?? page.Now;
        // the hour's own category when it says what falls (小雪, 雷阵雨 …), else the kind its temperature suggests
        var cat = rain.Text("cat");
        var what = cat != null && WeatherCodes.Categories.TryGetValue(cat, out var info) && info.Precipitation
            ? (info.Icon is "snow" ? "雪" : info.Icon is "sleet" ? "雨夹雪" : "雨") : ChanceWord(rain);
        return ($"{LocalTime(time, page.Offset).Hour} 点前后可能有{what}（{Value(rain.Num("pop"))}%）", true);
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
            return "至 " + (e.Date == LocalTime(page.Now, page.Offset).Date ? "" : e.Day.ToString(CultureInfo.InvariantCulture) + "日 ") +
                e.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        return alert.Epoch("sent") is { } sent ? LocalClock(sent, page.Offset, "") + " 发布" : "";
    }
    // who issued it and, when it says more, where: "右玉县气象台", "NWS Little Rock AR · Jackson, AR; Woodruff, AR"
    public static string WarningSource(JsonElement alert)
    {
        var issuer = alert.NonEmpty("issuer") ?? "";
        var area = alert.NonEmpty("area");
        // the CMA's area is the issuer's own county; DWD's is the literal "polygonal event area"
        if (area == null || area.Contains("polygon", StringComparison.OrdinalIgnoreCase) ||
            issuer.StartsWith(area.TrimEnd('县', '区', '市', '旗'), StringComparison.Ordinal)) return issuer;
        return issuer.Length == 0 ? area : issuer + " · " + area;
    }
    public static string Updated(JsonElement result, long now)
    {
        if (result.Epoch("updatedAt") is not { } time || time == 0) return "";
        var min = WeatherJson.Round((now - time) / 60000d);
        return (min < 1 ? "刚刚" : min < 60 ? $"{min} 分钟前" : $"{Value(min / 60)} 小时前") + "更新";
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
