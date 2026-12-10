using System.Globalization;

namespace GlassWeather.Core.Geo;

/// <summary>
/// Which countries a position is in or near (Natural Earth admin-0 1:50m, public domain; grid of tools/geo/countries.py).
/// Warning feeds are chosen by this: a rectangle per country is far too coarse (Russia's covers Xinjiang).
/// </summary>
public static class Countries
{
    private const double Step = 0.1;
    private const int Rows = 1800, Columns = 3600;

    /// <summary>
    /// ISO 3166-1 alpha-2 codes (lower case) of the countries within about <paramref name="reach"/> cells (0.1 degrees each):
    /// near a border both sides count, and so does a territory smaller than a cell (Macao, Sint Maarten), kept as a point.
    /// </summary>
    public static IReadOnlySet<string> Near(double lat, double lon, int reach = 2)
    {
        var row = (int)Math.Floor((lat + 90) / Step);
        var column = (int)Math.Floor((lon + 180) / Step);
        var found = new HashSet<string>();
        // read only the rows needed from the embedded file: it is asked once per refresh, the grid is 340 KB of text
        using var stream = typeof(Countries).Assembly.GetManifestResourceStream("countries.txt")!;
        using var reader = new StreamReader(stream);
        var codes = reader.ReadLine()!["countries ".Length..].Split(',');
        // parts smaller than a cell are points: found within the same reach as the cells
        foreach (var point in reader.ReadLine()!["small ".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = point.Split(':');
            var dLat = Math.Abs(double.Parse(f[1], CultureInfo.InvariantCulture) - lat);
            var dLon = Math.Abs(double.Parse(f[2], CultureInfo.InvariantCulture) - lon);
            if (dLat <= (reach + 1) * Step && Math.Min(dLon, 360 - dLon) <= (reach + 1) * Step) found.Add(f[0]);
        }
        for (var r = 0; r <= Math.Min(Rows - 1, row + reach) && reader.ReadLine() is { } line; r++)
        {
            if (r < row - reach || line.Length == 0) continue;
            foreach (var run in line.AsSpan().Split(','))
            {
                var part = line.AsSpan(run);
                var dash = part.IndexOf('-');
                var colon = part.IndexOf(':');
                int first = int.Parse(part[..dash]), last = int.Parse(part[(dash + 1)..colon]);
                for (var dc = -reach; dc <= reach; dc++)
                {
                    // the grid wraps around at 180 degrees
                    var c = ((column + dc) % Columns + Columns) % Columns;
                    if (c >= first && c <= last) found.Add(codes[int.Parse(part[(colon + 1)..]) - 1]);
                }
            }
        }
        return found;
    }
}
