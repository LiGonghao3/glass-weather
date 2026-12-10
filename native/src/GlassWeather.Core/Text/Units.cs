using System.Globalization;
using System.Text.Json;

namespace GlassWeather.Core.Text;

/// <summary>Display units (docs/settings-i18n.md 5.7). The engine is metric; conversion happens only when showing a value.</summary>
public sealed record Units(string Temp, string Wind, string Pressure)
{
    public static readonly string[] TempUnits = ["c", "f"];
    public static readonly string[] WindUnits = ["kmh", "ms", "mph", "kn", "bft"];
    public static readonly string[] PressureUnits = ["hpa", "inhg", "mmhg"];

    // °F: the United States and the places that follow it (CLDR "temperature" preference)
    private static readonly HashSet<string> Fahrenheit = ["US", "AS", "GU", "MP", "PR", "UM", "VI", "LR", "MM", "PW", "FM", "MH", "BS", "BZ", "KY"];
    private static readonly HashSet<string> Mph = ["US", "AS", "GU", "MP", "PR", "UM", "VI", "LR", "MM", "PW", "FM", "MH", "GB", "IM", "JE", "GG"];
    private static readonly HashSet<string> InHg = ["US", "AS", "GU", "MP", "PR", "UM", "VI"];
    private static readonly HashSet<string> Beaufort = ["CN", "HK", "MO", "TW"];

    /// <summary>What `auto` means for a two-letter region code.</summary>
    public static Units ForRegion(string region)
    {
        var r = region.ToUpperInvariant();
        return new(Fahrenheit.Contains(r) ? "f" : "c", Mph.Contains(r) ? "mph" : Beaufort.Contains(r) ? "bft" : "kmh", InHg.Contains(r) ? "inhg" : "hpa");
    }

    public static string CurrentRegion()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName; }
        catch (ArgumentException) { return "US"; }
    }

    /// <summary>The units for config `units` ({ temp, wind, pressure }, each a unit or `auto`).</summary>
    public static Units From(JsonElement config, string? region = null)
    {
        var auto = ForRegion(region ?? CurrentRegion());
        string Pick(string key, string[] allowed, string fallback) =>
            config.Text(key) is { } v && allowed.Contains(v) ? v : fallback;
        return new(Pick("temp", TempUnits, auto.Temp), Pick("wind", WindUnits, auto.Wind), Pick("pressure", PressureUnits, auto.Pressure));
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

    /// <summary>Wind speed with unit: "12 km/h", "3.3 m/s", "F3 · 12 km/h" (bft keeps km/h beside the force).</summary>
    public string WindText(double? kmh)
    {
        if (kmh is not { } v || !double.IsFinite(v)) return "--";
        var kmhText = Tr.T("unit.wind.kmh", ("v", Tr.Num(Math.Floor(v + 0.5))));
        return Wind switch
        {
            "bft" => Tr.T("unit.wind.bft", ("force", BeaufortOf(v)), ("speed", kmhText)),
            "ms" => Tr.T("unit.wind.ms", ("v", Tr.Num(WindValue(v), 1))),
            "kmh" => kmhText,
            _ => Tr.T("unit.wind." + Wind, ("v", Tr.Num(Math.Floor(WindValue(v) + 0.5)))),
        };
    }

    /// <summary>Pressure number and unit separately (the card puts the unit on the second line).</summary>
    public (string Value, string Unit) PressureText(double? hpa) => hpa is { } v && double.IsFinite(v)
        ? (Tr.Num(PressureValue(v), Pressure == "inhg" ? 2 : 0), Tr.T("unit.pressure." + Pressure))
        : ("--", Tr.T("unit.pressure." + Pressure));

    public string DistanceText(double km) => Tr.T("unit.distance." + Distance, ("v", Tr.Num(DistanceValue(km), DistanceValue(km) < 10 ? 1 : 0)));
}
