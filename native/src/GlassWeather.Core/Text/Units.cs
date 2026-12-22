using System.Globalization;
using System.Text.Json;

namespace GlassWeather.Core.Text;

/// <summary>Display units (docs/settings-i18n.md 5.7). The engine is metric; conversion happens only when showing a value.</summary>
public sealed record Units(string Temp, string Wind, string Pressure, string Clock = "24")
{
    public static readonly string[] TempUnits = ["c", "f"];
    public static readonly string[] WindUnits = ["kmh", "ms", "mph", "kn", "bft"];
    public static readonly string[] PressureUnits = ["hpa", "inhg", "mmhg"];
    public static readonly string[] Clocks = ["12", "24"];

    // °F: the United States and the places that follow it (CLDR "temperature" preference)
    private static readonly HashSet<string> Fahrenheit = ["US", "AS", "GU", "MP", "PR", "UM", "VI", "LR", "MM", "PW", "FM", "MH", "BS", "BZ", "KY"];
    private static readonly HashSet<string> Mph = ["US", "AS", "GU", "MP", "PR", "UM", "VI", "LR", "MM", "PW", "FM", "MH", "GB", "IM", "JE", "GG"];
    private static readonly HashSet<string> InHg = ["US", "AS", "GU", "MP", "PR", "UM", "VI"];
    private static readonly HashSet<string> Beaufort = ["CN", "HK", "MO", "TW"];

    // the 12-hour clock in the countries a language stands for; Windows' own region goes by Windows' time format instead
    private static readonly HashSet<string> TwelveHours = ["US", "KR", "TW"];

    /// <summary>What `auto` means for a two-letter region code.</summary>
    public static Units ForRegion(string region)
    {
        var r = region.ToUpperInvariant();
        return new(Fahrenheit.Contains(r) ? "f" : "c", Mph.Contains(r) ? "mph" : Beaufort.Contains(r) ? "bft" : "kmh", InHg.Contains(r) ? "inhg" : "hpa",
            TwelveHours.Contains(r) ? "12" : "24");
    }

    public static string CurrentRegion()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName; }
        catch (ArgumentException) { return "US"; }
    }

    /// <summary>
    /// What `auto` means for config `language`. A language chosen by hand that is not Windows' own: the habits of the country
    /// it stands for (English → the United States). Otherwise Windows' region and Windows' time format.
    /// </summary>
    public static Units Auto(string? language) => Auto(language, Languages.Detect(Languages.PreferredUiLanguages()).Code, CurrentRegion(),
        CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern);

    internal static Units Auto(string? language, string windowsLanguage, string windowsRegion, string windowsTime) =>
        Languages.All.FirstOrDefault(l => l.Code == language) is { } chosen && chosen.Code != windowsLanguage
            ? ForRegion(chosen.Culture[^2..])
            : ForRegion(windowsRegion) with { Clock = windowsTime.Contains('H') ? "24" : "12" };

    /// <summary>The units for config `units` ({ temp, wind, pressure, clock }, each a unit or `auto`); auto: see <see cref="Auto(string?)"/>.</summary>
    public static Units From(JsonElement config, Units auto)
    {
        string Pick(string key, string[] allowed, string fallback) =>
            config.Text(key) is { } v && allowed.Contains(v) ? v : fallback;
        return new(Pick("temp", TempUnits, auto.Temp), Pick("wind", WindUnits, auto.Wind), Pick("pressure", PressureUnits, auto.Pressure),
            Pick("clock", Clocks, auto.Clock));
    }

    /// <summary>Distances follow the wind unit: miles with mph.</summary>
    public string Distance => Wind == "mph" ? "mi" : "km";

    public double TempValue(double c) => Temp == "f" ? c * 9 / 5 + 32 : c;

    /// <summary>A temperature difference (spread, bias): no offset.</summary>
    public double TempDelta(double c) => Temp == "f" ? c * 9 / 5 : c;

    public double WindValue(double kmh) => Wind switch
    {
        "ms" => kmh / 3.6,
        "mph" => kmh / 1.609344,
        "kn" => kmh / 1.852,
        _ => kmh,
    };

    public double PressureValue(double hpa) => Pressure switch
    {
        "inhg" => hpa * 0.0295299830714,
        "mmhg" => hpa * 0.750061683,
        _ => hpa,
    };

    public double DistanceValue(double km) => Distance == "mi" ? km / 1.609344 : km;

    /// <summary>Beaufort force for km/h (same table as src/core/codes.js beaufort).</summary>
    public static int BeaufortOf(double kmh)
    {
        ReadOnlySpan<double> t = [1, 6, 12, 20, 29, 39, 50, 62, 75, 89, 103, 118];
        var i = 0;
        while (i < t.Length && kmh >= t[i]) i++;
        return i;
    }

    // ---- display ----

    /// <summary>Rounded temperature number without the degree sign ("23", "-4"); "--" when missing.</summary>
    public string TempText(double? c) => c is { } v && double.IsFinite(v) ? Tr.Num(Math.Floor(TempValue(v) + 0.5)) : "--";

    /// <summary>Pressure number and unit separately (the card puts the unit on the second line).</summary>
    public (string Value, string Unit) PressureText(double? hpa) => hpa is { } v && double.IsFinite(v)
        ? (Tr.Num(PressureValue(v), Pressure == "inhg" ? 2 : 0), Tr.T("unit.pressure." + Pressure))
        : ("--", Tr.T("unit.pressure." + Pressure));

    private static int Twelve(int hour) => hour % 12 == 0 ? 12 : hour % 12;

    /// <summary>A time of day: "16:05", "4:05 PM", "下午 4:05".</summary>
    public string TimeText(DateTimeOffset t)
    {
        if (Clock != "12") return t.ToString("HH:mm", CultureInfo.InvariantCulture);
        var time = Twelve(t.Hour).ToString(CultureInfo.InvariantCulture) + t.ToString(":mm", CultureInfo.InvariantCulture);
        return t.Hour < 12 ? Tr.T("time.am", ("t", time)) : Tr.T("time.pm", ("t", time));
    }

    /// <summary>A full hour inside a sentence: "16:00", "4 PM", "下午 4 点".</summary>
    public string HourText(int hour) => Clock != "12" ? Tr.T("time.hour", ("h", hour))
        : hour < 12 ? Tr.T("time.hour.am", ("h", Twelve(hour))) : Tr.T("time.hour.pm", ("h", Twelve(hour)));

    /// <summary>A full hour above a narrow column of the card: "16时", "4 PM", "下午4时".</summary>
    public string HourShort(int hour) => Clock != "12" ? Tr.T("card.hour", ("h", hour))
        : hour < 12 ? Tr.T("card.hour.am", ("h", Twelve(hour))) : Tr.T("card.hour.pm", ("h", Twelve(hour)));

    public string DistanceText(double km) => Tr.T("unit.distance." + Distance, ("v", Tr.Num(DistanceValue(km), DistanceValue(km) < 10 ? 1 : 0)));
}
