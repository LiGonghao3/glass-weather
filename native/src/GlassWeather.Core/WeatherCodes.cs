using System.Text.RegularExpressions;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core;

public static class WeatherCodes
{
    public sealed record Category(string Zh, int Severity, bool Precipitation, string Icon);

    public static IReadOnlyDictionary<string, Category> Categories { get; } = new Dictionary<string, Category>
    {
        ["clear"] = new("晴", 0, false, "clear"),
        ["few"] = new("少云", 1, false, "few"),
        ["partly"] = new("多云", 2, false, "partly"),
        ["overcast"] = new("阴", 3, false, "overcast"),
        ["fog"] = new("雾", 4, false, "fog"),
        ["haze"] = new("霾", 4, false, "haze"),
        ["dust"] = new("沙尘", 5, false, "dust"),
        ["drizzle"] = new("毛毛雨", 6, true, "drizzle"),
        ["shower"] = new("阵雨", 7, true, "shower"),
        ["lightRain"] = new("小雨", 7, true, "rain"),
        ["rain"] = new("中雨", 8, true, "rain"),
        ["heavyRain"] = new("大雨", 9, true, "heavyRain"),
        ["storm"] = new("暴雨", 10, true, "heavyRain"),
        ["thunder"] = new("雷阵雨", 10, true, "thunder"),
        ["freezing"] = new("冻雨", 9, true, "sleet"),
        ["sleet"] = new("雨夹雪", 9, true, "sleet"),
        ["lightSnow"] = new("小雪", 8, true, "snow"),
        ["snow"] = new("中雪", 9, true, "snow"),
        ["heavySnow"] = new("大雪", 10, true, "snow"),
        ["blizzard"] = new("暴雪", 11, true, "snow")
    };

    public static string FromWmo(double? code) => code switch
    {
        0 => "clear", 1 => "few", 2 => "partly", 3 => "overcast", 45 or 48 => "fog",
        // 51/53/55: the models' small-amount codes, not a drizzle forecast (backtest #5 section 5) → light rain
        >= 51 and <= 55 => "lightRain", 56 or 57 or 66 or 67 => "freezing",
        61 => "lightRain", 63 => "rain", 65 => "heavyRain", 71 or 77 or 85 => "lightSnow",
        73 => "snow", 75 or 86 => "heavySnow", 80 or 81 => "shower", 82 => "storm",
        >= 95 => "thunder", _ => "overcast"
    };

    // codes.js DETAIL_ORDER / detailFromWmo / detailFromQWeather: finer words under the categories, display only
    // (docs/settings-i18n.md 6.1). Each comes with its category from the same code; ordered mild → severe for tie-breaks.
    // windy, smoke, squall, hail, volcanicAsh, tornado (2026-12-14): phenomena some sources name that have no category of
    // their own; each rides on its source's category.
    public static IReadOnlyList<string> DetailOrder { get; } =
    [
        "windy", "mist", "moderateHaze", "floatingDust", "lightShower", "snowGrains", "freezingDrizzle", "denseFog", "freezingFog",
        "heavyHaze", "smoke", "blowingSand", "sleetShower", "snowShower", "heavyShower", "severeFog", "severeHaze", "sandstorm",
        "squall", "heavyThunder", "hail", "thunderHail", "volcanicAsh", "severeSandstorm", "heavyStorm", "severeStorm",
        "extremeRain", "tornado"
    ];

    public static string? DetailFromWmo(double? code) => code switch
    {
        48 => "freezingFog", 56 or 57 => "freezingDrizzle", 77 => "snowGrains", 80 => "lightShower", 82 => "heavyShower",
        85 or 86 => "snowShower", 96 or 99 => "thunderHail", _ => null
    };

    public static string? DetailFromQWeather(double? code) => code switch
    {
        301 or 351 => "heavyShower", 303 => "heavyThunder", 304 => "thunderHail", 308 => "extremeRain", 311 => "heavyStorm",
        312 => "severeStorm", 406 or 456 => "sleetShower", 407 or 457 => "snowShower", 500 => "mist", 509 => "denseFog",
        510 or 515 => "severeFog", 511 => "moderateHaze", 512 => "heavyHaze", 513 => "severeHaze", 503 => "blowingSand",
        504 => "floatingDust", 507 => "sandstorm", 508 => "severeSandstorm", _ => null
    };

    // codes.js fromQWeather. 900 热 / 901 冷 are temperature notes: no category (2026-12-14)
    public static string? FromQWeather(double? code, string? text) => code switch
    {
        900 or 901 => null,
        100 or 150 => "clear",
        102 or 152 => "few",
        101 or 103 or 151 or 153 => "partly",
        104 => "overcast",
        300 or 301 or 350 or 351 => "shower",
        >= 302 and <= 304 => "thunder",
        309 => "drizzle",
        305 or 314 or 399 => "lightRain",
        306 or 315 => "rain",
        307 or 316 => "heavyRain",
        308 or (>= 310 and <= 312) or 317 or 318 => "storm",
        313 => "freezing",
        (>= 404 and <= 406) or 456 => "sleet",
        400 or 407 or 408 or 457 or 499 => "lightSnow",
        401 or 409 => "snow",
        402 or 410 => "heavySnow",
        403 => "blizzard",
        502 or (>= 511 and <= 513) => "haze",
        500 or 501 or (>= 509 and <= 515) => "fog",
        >= 503 and <= 508 => "dust",
        _ => FromText(text)
    };

    private static readonly (string Pattern, string Category)[] TextCategories =
    [
        ("雷", "thunder"), ("暴雪", "blizzard"), ("雨夹雪|雨雪", "sleet"), ("冻雨", "freezing"),
        ("大雪", "heavySnow"), ("中雪", "snow"), ("雪", "lightSnow"), ("暴雨", "storm"),
        ("大雨", "heavyRain"), ("中雨", "rain"), ("阵雨", "shower"), ("毛毛雨", "drizzle"),
        ("雨", "lightRain"), ("沙|尘", "dust"), ("霾", "haze"), ("雾", "fog"), ("阴", "overcast"),
        ("少云", "few"), ("云", "partly"), ("晴", "clear")
    ];

    public static string FromText(string? text) =>
        TextCategories.FirstOrDefault(entry => Regex.IsMatch(text ?? "", entry.Pattern)).Category ?? "overcast";

    private static readonly string[] WindNames = ["北", "东北", "东", "东南", "南", "西南", "西", "西北"];
    private static readonly int[] BeaufortThresholds = [1, 6, 12, 20, 29, 39, 50, 62, 75, 89, 103, 118];

    // codes.js dailyCat — daily category of ONE source from its own hourly categories (docs/backtest-4.md section 5):
    // any precipitation hour in the local day → the day's most severe precipitation (first one on ties); otherwise the
    // median sky level of the daytime hours 08–18 local (clear 0, few 1, partly 2, overcast 3; fog, haze, dust count as
    // overcast), the clearer middle on an even count; fewer than 9 daytime hours → null (callers fall back). A day used
    // to be its single worst hour, so one overcast hour made it overcast (daily hit rate 37 % → 51 %).
    private static readonly Dictionary<string, int> SkyRank = new()
    {
        ["clear"] = 0, ["few"] = 1, ["partly"] = 2, ["overcast"] = 3, ["fog"] = 3, ["haze"] = 3, ["dust"] = 3
    };
    private static readonly string[] SkyOfRank = ["clear", "few", "partly", "overcast"];

    // Rain/snow (backtest #5): with >= precipCall.dailyMinHours hourly amounts (`precip`, mm) the day is wet only when the
    // total is >= precipCall.dailyWetMm (named after the most severe precipitation hour, or FromWmo(51) when no hour has
    // a precipitation category); a dry day's daytime precipitation hours count as overcast. Fewer amounts (NWS, HKO):
    // any precipitation hour makes the day wet, as before.
    // Snow level (backtest #8): with enough amounts, a day whose most severe precipitation is snow takes its level from the
    // total of its snow hours (precipCall.snowDayMm); rain keeps its most severe hour.
    private static readonly string[] SnowLevels = ["lightSnow", "snow", "heavySnow", "blizzard"];
    private static readonly Lazy<Fusion.PrecipCallParameters> PrecipCall = new(() =>
    {
        try { return Fusion.FusionPriors.LoadDefault().PrecipCall; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return Fusion.PrecipCallParameters.Old;
        }
    });

    public static string? DailyCategory(IEnumerable<System.Text.Json.JsonElement> hourly, string? date, int tzOffset) =>
        CategoryOfHours(hourly.Where(h => h.Epoch("t") is { } t && WeatherJson.LocalDate(t, tzOffset) == date), tzOffset,
            PrecipCall.Value.DailyMinHours, (day, _) => day.Count < 9 ? [] : day);

    // codes.js restOfDayCat: the same rules for the hours that are left of a day (Fusion/Today.cs): amounts count when the
    // same share of the hours has one; the sky is the median of the daytime hours left, in the evening of all hours left.
    public static string? RestOfDayCategory(IReadOnlyCollection<System.Text.Json.JsonElement> hours, int tzOffset) =>
        CategoryOfHours(hours, tzOffset, hours.Count * PrecipCall.Value.DailyMinHours / 24d, (day, all) => day.Count > 0 ? day : all);

    private static string? CategoryOfHours(IEnumerable<System.Text.Json.JsonElement> hours, int tzOffset, double minAmounts,
        Func<List<int>, List<int>, List<int>> skyHours)
    {
        string? wet = null;
        int amounts = 0;
        double total = 0, snowMm = 0;
        List<int> day = [], all = [];
        foreach (var h in hours)
        {
            if (h.Get("precip").ValueKind == System.Text.Json.JsonValueKind.Number && h.Num("precip") is { } mm)
            {
                amounts++;
                total += mm;
                if (SnowLevels.Contains(h.Text("cat"))) snowMm += mm;
            }
            if (h.Text("cat") is not { } cat || !Categories.TryGetValue(cat, out var info)) continue;
            if (info.Precipitation && (wet == null || info.Severity > Categories[wet].Severity)) wet = cat;
            var rank = 3;
            if (!info.Precipitation && !SkyRank.TryGetValue(cat, out rank)) continue;
            all.Add(rank);
            if (DateTimeOffset.FromUnixTimeMilliseconds(h.Epoch("t")!.Value + tzOffset * 1000L).Hour is >= 8 and <= 18) day.Add(rank);
        }
        var rule = PrecipCall.Value;
        if (rule.DailyWetMm is { } wetMm && amounts > 0 && amounts >= minAmounts)
        {
            if (total >= wetMm - 1e-9)
                return rule.SnowDayMm is { } limits && SnowLevels.Contains(wet)
                    ? SnowLevels[limits.Count(mm => snowMm >= mm - 1e-9)] : wet ?? FromWmo(51);
        }
        else if (wet != null) return wet;
        var sky = skyHours(day, all);
        if (sky.Count == 0) return null;
        sky.Sort();
        return SkyOfRank[sky[(sky.Count - 1) / 2]];
    }

    public static string WindDirection(double? deg) =>
        deg is { } d && double.IsFinite(d) ? WindNames[(int)Round((d % 360 + 360) % 360 / 45) % 8] + "风" : "";

    public static int? Beaufort(double? kmh) =>
        kmh is { } speed ? BeaufortThresholds.Count(threshold => speed >= threshold) : null;

    public static string AqiCategory(double? aqi) => aqi switch
    {
        null => "", <= 50 => "优", <= 100 => "良", <= 150 => "轻度污染",
        <= 200 => "中度污染", <= 300 => "重度污染", _ => "严重污染"
    };
}
