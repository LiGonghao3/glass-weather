namespace GlassWeather.Core.Alerts;

/// <summary>
/// The county (GB/T 2260 code) of a position in mainland China, from the grid of tools/geo/cnzones.py. The China
/// Meteorological Administration's warnings name no shapes, only these codes, so this is how they are placed.
/// Grid data: (c) OpenStreetMap contributors, ODbL; codes from Wikidata (CC0).
/// </summary>
public static class CnCounties
{
    private const double South = 18, West = 73, Step = 0.02;
    private const int Rows = 1800, Columns = 3125;

    // The grid is 1.5 MB of text and a location needs a few of its 1800 rows, once per refresh: read those rows from the
    // embedded file each time instead of keeping it all in the widget's memory.
    private static (string[] Header, Dictionary<int, string> Rows) Read(int firstRow, int lastRow)
    {
        using var stream = typeof(CnCounties).Assembly.GetManifestResourceStream("cn-counties.txt")!;
        using var reader = new StreamReader(stream);
        var header = reader.ReadLine()!["codes ".Length..].Split(',');
        var rows = new Dictionary<int, string>();
        // ReadLine accepts LF and CRLF (git may convert the file on checkout); a row without land is an empty line
        for (var row = 0; row <= lastRow && reader.ReadLine() is { } line; row++)
            if (row >= firstRow) rows[row] = line;
        return (header, rows);
    }

    private static int Cell(Dictionary<int, string> rows, int row, int column)
    {
        if (!rows.TryGetValue(row, out var text) || column < 0 || column >= Columns) return 0;
        foreach (var run in text.AsSpan().Split(','))
        {
            var part = text.AsSpan(run);
            if (part.IsEmpty) continue;
            var dash = part.IndexOf('-');
            var colon = part.IndexOf(':');
            var first = int.Parse(part[..dash]);
            if (first > column) break;
            if (column <= int.Parse(part[(dash + 1)..colon])) return int.Parse(part[(colon + 1)..]);
        }
        return 0;
    }

    /// <summary>
    /// The codes of the county at this position (old and new: the CMA still uses some codes of renamed counties), or
    /// null outside mainland China. A coastal position whose cell is sea takes the nearest county within about 6 km.
    /// </summary>
    public static IReadOnlyList<string>? At(double lat, double lon)
    {
        if (Geo.MapOffset.InHongKong(lat, lon) || Geo.MapOffset.InMacao(lat, lon)) return null;
        var row = (int)Math.Floor((lat - South) / Step);
        var column = (int)Math.Floor((lon - West) / Step);
        const int reach = 3;
        if (row < -reach || row >= Rows + reach || column < -reach || column >= Columns + reach) return null;
        var (header, rows) = Read(row - reach, row + reach);
        for (var ring = 0; ring <= reach; ring++)
            for (var dr = -ring; dr <= ring; dr++)
                for (var dc = -ring; dc <= ring; dc++)
                {
                    if (Math.Max(Math.Abs(dr), Math.Abs(dc)) != ring) continue;
                    var index = Cell(rows, row + dr, column + dc);
                    if (index > 0) return header[index - 1].Split('|');
                }
        return null;
    }
}
