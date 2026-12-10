using GlassWeather.Core.Providers;

namespace GlassWeather.Core.Geo;

/// <summary>
/// Maps in mainland China (Amap, Tencent, WeChat, Google's street map …) show every place 250–620 m away from its real
/// position: the GCJ-02 offset. Coordinates people copy there are almost always of that kind, so a typed coordinate in
/// mainland China is moved back to the real (GPS) position without asking. A coordinate that was real already ends up
/// about 500 m off, which does not matter for weather (docs/backtest-7.md). Search results are real positions and are
/// never passed through here.
/// </summary>
public static class MapOffset
{
    // the grid of tools/geo/mainland.py
    private const double South = 18, West = 73, Step = 0.1;
    private static readonly Lazy<(int First, int Last)[][]> Rows = new(() =>
    {
        using var stream = typeof(MapOffset).Assembly.GetManifestResourceStream("mainland.txt")!;
        using var reader = new StreamReader(stream);
        return ParseRows(reader.ReadToEnd());
    });

    // the file may have LF or CRLF line ends (git converts it on checkout); a row without land is an empty line
    internal static (int First, int Last)[][] ParseRows(string text) =>
        text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => line.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(run =>
        {
            var ends = run.Split('-');
            return (int.Parse(ends[0]), int.Parse(ends[1]));
        }).ToArray()).ToArray();

    // Hong Kong and Macao use real positions: their borders, as (lat, lon)
    private static readonly (double Lat, double Lon)[] HongKong =
    [
        (22.13, 113.82), (22.40, 113.86), (22.46, 113.93), (22.505, 114.00), (22.506, 114.03), (22.515, 114.055), (22.519, 114.075),
        (22.533, 114.09), (22.534, 114.115), (22.541, 114.13), (22.543, 114.155), (22.558, 114.165), (22.556, 114.18),
        (22.551, 114.21), (22.551, 114.225), (22.565, 114.29), (22.565, 114.46), (22.13, 114.46),
    ];
    private static readonly (double Lat, double Lon)[] Macao =
    [
        (22.2165, 113.546), (22.2165, 113.5535), (22.205, 113.565), (22.18, 113.605), (22.105, 113.605), (22.105, 113.553),
        (22.125, 113.546), (22.15, 113.5455), (22.18, 113.529), (22.205, 113.5315), (22.213, 113.541),
    ];

    /// <summary>Whether maps of this position are drawn with the offset.</summary>
    public static bool Applies(double lat, double lon)
    {
        var row = (int)Math.Floor((lat - South) / Step);
        var column = (int)Math.Floor((lon - West) / Step);
        return row >= 0 && row < Rows.Value.Length && Rows.Value[row].Any(run => column >= run.First && column <= run.Last) &&
            !Inside(HongKong, lat, lon) && !Inside(Macao, lat, lon);
    }

    /// <summary>The real position of a coordinate copied from such a map; unchanged elsewhere.</summary>
    public static Coordinates ToReal(double lat, double lon)
    {
        if (!Applies(lat, lon)) return new(lat, lon);
        // the offset is known at real positions: guess, compare, correct (converges to below a millimetre in a few steps)
        var (realLat, realLon) = (lat, lon);
        for (var i = 0; i < 10; i++)
        {
            var (dLat, dLon) = Offset(realLat, realLon);
            (realLat, realLon) = (lat - dLat, lon - dLon);
        }
        return new(realLat, realLon);
    }

    // the published GCJ-02 formula: how far (degrees) the map shows a real position away from itself
    internal static (double Lat, double Lon) Offset(double lat, double lon)
    {
        const double a = 6378245.0, ee = 0.00669342162296594323, pi = Math.PI;
        var x = lon - 105;
        var y = lat - 35;
        var common = (20 * Math.Sin(6 * x * pi) + 20 * Math.Sin(2 * x * pi)) * 2 / 3;
        var north = -100 + 2 * x + 3 * y + 0.2 * y * y + 0.1 * x * y + 0.2 * Math.Sqrt(Math.Abs(x)) + common +
            (20 * Math.Sin(y * pi) + 40 * Math.Sin(y / 3 * pi)) * 2 / 3 +
            (160 * Math.Sin(y / 12 * pi) + 320 * Math.Sin(y * pi / 30)) * 2 / 3;
        var east = 300 + x + 2 * y + 0.1 * x * x + 0.1 * x * y + 0.1 * Math.Sqrt(Math.Abs(x)) + common +
            (20 * Math.Sin(x * pi) + 40 * Math.Sin(x / 3 * pi)) * 2 / 3 +
            (150 * Math.Sin(x / 12 * pi) + 300 * Math.Sin(x / 30 * pi)) * 2 / 3;
        var radians = lat / 180 * pi;
        var magic = 1 - ee * Math.Pow(Math.Sin(radians), 2);
        var root = Math.Sqrt(magic);
        return (north * 180 / (a * (1 - ee) / (magic * root) * pi), east * 180 / (a / root * Math.Cos(radians) * pi));
    }

    /// <summary>Hong Kong and Macao have their own weather services (and no GCJ-02 offset).</summary>
    public static bool InHongKong(double lat, double lon) => Inside(HongKong, lat, lon);
    public static bool InMacao(double lat, double lon) => Inside(Macao, lat, lon);

    internal static bool Inside(IReadOnlyList<(double Lat, double Lon)> polygon, double lat, double lon)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            if (polygon[i].Lat > lat != polygon[j].Lat > lat &&
                lon < (polygon[j].Lon - polygon[i].Lon) * (lat - polygon[i].Lat) / (polygon[j].Lat - polygon[i].Lat) + polygon[i].Lon)
                inside = !inside;
        return inside;
    }
}
