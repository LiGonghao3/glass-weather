using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using GlassWeather.Core.Providers;

namespace GlassWeather.Core.Geo;

// Order and label place-search results. Every service is treated the same: a result is ranked by how well ITS NAME
// matches what the user typed, not by which service returned it. Before (2026-11-21), QWeather's city lookup answered
// "北京大学" with every district of Beijing (a partial match on "北京") and those ten rows came first, burying the
// university that OpenStreetMap had found; "万科城市花园" brought Japanese cities named ...城市.
public static class PlaceRanking
{
    private static readonly Regex Separators = new(@"[\s\p{P}\p{S}]+", RegexOptions.CultureInvariant);

    // lower case, simplified Chinese, no spaces or punctuation: "北京大学（新燕园校区）" → "北京大学新燕园校区",
    // "東京鐵塔" → "东京铁塔" (OpenStreetMap often names places in Hong Kong, Taiwan and Japan in traditional characters)
    public static string Normalize(string? text) =>
        Separators.Replace(Simplified((text ?? "").ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormKC)), "");

    private const uint LCMAP_SIMPLIFIED_CHINESE = 0x02000000;
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string src, int srcLen, char[]? dest, int destLen,
        nint version, nint reserved, nint param);

    // Windows' own traditional → simplified mapping; the text unchanged where it is not available
    private static string Simplified(string text)
    {
        if (text.Length == 0 || !OperatingSystem.IsWindows()) return text;
        try
        {
            var buffer = new char[text.Length * 2 + 8];
            var n = LCMapStringEx("zh-CN", LCMAP_SIMPLIFIED_CHINESE, text, text.Length, buffer, buffer.Length, 0, 0, 0);
            return n > 0 ? new string(buffer, 0, n) : text;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return text; }
    }

    // 4 same name · 3.5 name starts with the query · 3.3/3.1 several words, the name holds the main one and the address
    // the rest ("上海 万科城市花园") · 3.2 the query is the name plus words of its address · 3 name contains the query ·
    // 2.5 the query's characters appear in the name in order ("东京塔" in "东京铁塔") · 1–2 the name is only part of the
    // query ("北京" for "北京大学") · below 1: shared characters only.
    public static double Score(string query, SearchPlace place)
    {
        var q = Normalize(query);
        var n = Normalize(place.Name);
        if (q.Length == 0 || n.Length == 0) return 0;
        if (n == q) return 4;
        if (n.StartsWith(q, StringComparison.Ordinal)) return 3.5;
        if (n.Contains(q, StringComparison.Ordinal)) return 3;
        // several words ("上海 万科城市花园"): the name holds the longest word and the address or name holds the others
        var words = Regex.Split(query.Trim(), @"\s+").Select(Normalize).Where(w => w.Length > 0).ToArray();
        if (words.Length > 1)
        {
            var main = words.OrderByDescending(w => w.Length).First();
            var all = n + Normalize(place.Desc);
            if (n.Contains(main, StringComparison.Ordinal) && words.All(w => all.Contains(w, StringComparison.Ordinal)))
                return n == main ? 3.3 : 3.1;
        }
        if (q.Contains(n, StringComparison.Ordinal))
        {
            var rest = q.Replace(n, "", StringComparison.Ordinal);
            var desc = Normalize(place.Desc);
            return rest.Length > 0 && desc.Contains(rest, StringComparison.Ordinal) ? 3.2 : 1 + (double)n.Length / q.Length;
        }
        var at = 0;
        foreach (var c in n)
            if (at < q.Length && c == q[at]) at++;
        if (at == q.Length) return 2.5;
        var pool = n.ToList();
        var shared = 0;
        foreach (var c in q)
            if (pool.Remove(c)) shared++;
        return (double)shared / q.Length;
    }

    // best match first; equal scores keep the order the services returned them in
    public static IReadOnlyList<SearchPlace> Rank(string query, IEnumerable<SearchPlace> places) =>
        places.Select((p, i) => (p, i, s: Score(query, p))).OrderByDescending(x => x.s).ThenBy(x => x.i).Select(x => x.p).ToArray();

    // The same place from two services: within ~300 m and one name contains the other ("海珠" / "海珠区"). Different
    // places close together (a tower and its metro station) are kept. The first one (the better ranked) stays.
    public static IReadOnlyList<SearchPlace> Dedupe(IEnumerable<SearchPlace> places)
    {
        var result = new List<SearchPlace>();
        foreach (var place in places)
        {
            var n = Normalize(place.Name);
            if (!result.Any(other => Math.Abs(other.Lat - place.Lat) < 0.003 && Math.Abs(other.Lon - place.Lon) < 0.003 &&
                    (Normalize(other.Name) is var o && (o.Contains(n, StringComparison.Ordinal) || n.Contains(o, StringComparison.Ordinal)))))
                result.Add(place);
        }
        return result;
    }

    // OpenStreetMap feature (Nominatim category/type, Photon osm_key/osm_value) → a place-kind code (shown as `place.kind.{code}`), or null
    public static string? OsmKind(string? key, string? value)
    {
        value ??= "";
        return key switch
        {
            "amenity" => value switch
            {
                "university" => "university", "college" => "college", "school" => "school", "kindergarten" => "kindergarten",
                "hospital" => "hospital", "clinic" or "doctors" => "clinic", "library" => "library", "townhall" => "government",
                "police" => "police", "bus_station" => "busStation", "ferry_terminal" => "ferry", "marketplace" => "market",
                "place_of_worship" => "worship", "restaurant" or "fast_food" or "cafe" => "food", "bank" => "bank",
                "parking" => "parking", "community_centre" => "communityCentre", _ => "facility"
            },
            "building" => value switch
            {
                "university" => "university", "college" => "college", "school" => "school", "hospital" => "hospital",
                "residential" or "apartments" or "house" or "dormitory" => "residentialBuilding", "train_station" => "station",
                "commercial" or "office" or "retail" => "commercialBuilding", _ => "building"
            },
            "landuse" when value == "residential" => "housingEstate",
            "place" => value switch
            {
                "city" => "city", "town" => "town", "village" or "hamlet" => "village", "suburb" or "quarter" => "suburb",
                "neighbourhood" or "residential" => "neighbourhood", "county" or "district" or "municipality" => "county",
                "state" or "province" or "region" => "state", "country" => "country", "island" or "islet" => "island",
                _ => "place"
            },
            "boundary" when value == "administrative" => "admin",
            "railway" => value is "station" or "halt" or "stop" or "subway_entrance" or "tram_stop" ? "station" : null,
            "public_transport" => value is "station" or "stop_position" or "platform" ? "station" : null,
            "aeroway" => value is "aerodrome" or "terminal" ? "airport" : null,
            "tourism" => value switch
            {
                "hotel" or "hostel" or "guest_house" or "apartment" => "hotel", "museum" => "museum",
                "attraction" or "viewpoint" or "theme_park" or "zoo" => "attraction", _ => "tourism"
            },
            "leisure" => value switch
            {
                "park" or "garden" => "park", "stadium" or "sports_centre" => "sports", _ => "leisure"
            },
            "shop" => "shop",
            "office" => "office",
            "man_made" => value is "tower" ? "tower" : "building",
            "historic" => "historic",
            "natural" => value switch { "peak" or "volcano" => "peak", "water" or "bay" => "water", "beach" => "beach", _ => "natural" },
            "highway" => "road",
            "waterway" => "waterway",
            _ => null
        };
    }

    // Open-Meteo (GeoNames) feature code → place-kind code
    public static string? GeoNamesKind(string? code) => code switch
    {
        null or "" => null,
        "PPLC" or "PPLA" or "PPLA2" => "city",
        _ when code.StartsWith("PPL", StringComparison.Ordinal) => "town",
        _ when code.StartsWith("ADM", StringComparison.Ordinal) => "admin",
        _ => "place"
    };
}
