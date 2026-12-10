using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core.Text;

namespace GlassWeather.Core.Geo;

/// <summary>
/// Extracts multilingual OSM place names from Nominatim `namedetails` and chooses which name to display.
/// Only locations added from search (`kind == "search"` and not manually renamed) translate with the interface language;
/// user-named / coordinate locations stay as entered.
/// </summary>
public static class PlaceNames
{
    private static readonly string[] AliasTags =
    [
        "name", "int_name", "official_name", "short_name", "alt_name",
        "name:zh", "name:zh-Hans", "name:zh-Hant", "name:zh-CN", "name:zh-TW", "name:zh-HK",
        "alt_name:zh", "alt_name:zh-Hans", "alt_name:zh-Hant",
        "name:en", "alt_name:en", "official_name:en",
        "name:ja", "name:ko", "name:de", "name:fr", "name:es"
    ];

    private static readonly Regex CjkIdeograph = new(@"\p{IsCJKUnifiedIdeographs}", RegexOptions.CultureInvariant);

    /// <summary>
    /// Nominatim sometimes returns bilingual CJK names joined by `/` or `;` (e.g. "东京都/東京都", "纽约;紐約").
    /// Split and pick the form matching Simplified vs. Traditional Chinese when every part contains CJK ideographs.
    /// </summary>
    public static string CleanSlashName(string raw, string lang)
    {
        if (string.IsNullOrEmpty(raw) || raw.IndexOfAny(['/', ';']) < 0) return raw;
        var parts = raw.Split(['/', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts.All(p => CjkIdeograph.IsMatch(p))) return raw;
        if (lang == "zh-Hant")
            return parts.FirstOrDefault(p => !string.Equals(p, PlaceRanking.SimplifyChinese(p), StringComparison.Ordinal)) ?? parts[^1];
        if (lang == "zh-Hans")
            return parts.FirstOrDefault(p => string.Equals(p, PlaceRanking.SimplifyChinese(p), StringComparison.Ordinal)) ?? parts[0];
        return parts[0];
    }

    /// <summary>Extracts localized names (for the 8 UI languages) and search aliases from Nominatim `namedetails`.</summary>
    public static (Dictionary<string, string> Names, string[] Aliases) ExtractFromNominatim(JsonElement namedetails, string? fallbackName = null)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var aliases = new List<string>();
        void AddAlias(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (var part in text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (!aliases.Contains(part, StringComparer.Ordinal)) aliases.Add(part);
        }

        if (namedetails.ValueKind == JsonValueKind.Object)
        {
            string? Tag(params string[] keys)
            {
                foreach (var k in keys)
                    if (namedetails.NonEmpty(k) is { } v) return v;
                return null;
            }

            if (Tag("name:zh-Hans", "name:zh-CN") is { } hans) names["zh-Hans"] = CleanSlashName(hans, "zh-Hans");
            else if (Tag("name:zh") is { } zh) names["zh-Hans"] = PlaceRanking.SimplifyChinese(CleanSlashName(zh, "zh-Hans"));

            if (Tag("name:zh-Hant", "name:zh-TW", "name:zh-HK", "name:zh-MO") is { } hant) names["zh-Hant"] = CleanSlashName(hant, "zh-Hant");
            else if (Tag("name:zh") is { } zh2) names["zh-Hant"] = CleanSlashName(zh2, "zh-Hant");

            if (Tag("name:en", "int_name") is { } en) names["en"] = en;
            foreach (var code in new[] { "ja", "ko", "de", "fr", "es" })
                if (Tag("name:" + code) is { } v) names[code] = v;

            foreach (var tag in AliasTags) AddAlias(namedetails.NonEmpty(tag));
            // Also include any slash-split halves as aliases for matching
            foreach (var v in names.Values) AddAlias(v);
        }

        AddAlias(fallbackName);
        return (names, aliases.ToArray());
    }

    public static IReadOnlyDictionary<string, string>? ReadNames(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
            if (prop.Value.Text() is { Length: > 0 } v) dict[prop.Name] = v;
        return dict.Count > 0 ? dict : null;
    }

    private static string Pick(Func<string, string?> get, string fallback, string code)
    {
        if (get(code) is { Length: > 0 } exact) return exact;
        if (code is "es" or "fr" or "de" && get("en") is { Length: > 0 } en) return en;
        if (code == "zh-Hant" && get("zh-Hans") is { Length: > 0 } hans) return hans;
        if (code == "zh-Hans" && get("zh-Hant") is { Length: > 0 } hant) return PlaceRanking.SimplifyChinese(hant);
        return fallback;
    }

    public static string Display(WeatherLocation location, string? lang = null)
    {
        if (location.CustomName || location.Kind != "search" || location.Names == null) return location.Name;
        var code = lang ?? Tr.Current.Code;
        return Pick(k => location.Names.TryGetValue(k, out var v) ? v : null, location.Name, code);
    }

    public static string Display(JsonElement location, string? lang = null)
    {
        var fallback = location.Text("name") ?? "";
        if (location.Flag("customName") || location.Text("kind") != "search") return fallback;
        var code = lang ?? Tr.Current.Code;
        var names = location.Get("names");
        return Pick(k => names.NonEmpty(k), fallback, code);
    }

    public static bool NeedsLookup(JsonElement location, string? lang = null) =>
        location.Text("kind") == "search" && !location.Flag("customName") &&
        location.Get("names").NonEmpty(lang ?? Tr.Current.Code) == null;
}
