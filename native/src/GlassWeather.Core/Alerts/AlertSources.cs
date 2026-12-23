using System.Text.Json;

namespace GlassWeather.Core.Alerts;

/// <summary>
/// An official warning service from WMO's register of CAP feeds (alert-sources.json, made by tools/geo/alertsources.py).
/// Match says how its warnings name their area: "polygon", "cn" (county codes), "territory" (all of it), "nws" (point API).
/// Countries (where the service warns) only decide which feeds are downloaded for a position; the warning's own area
/// decides whether it applies. Page: what a click on a warning opens, see <see cref="AlertService.PageOf"/>.
/// </summary>
public sealed record AlertSource(string Id, string Name, string Country, string Match, string[] Feeds, string[] Countries,
    string? Page = null);

public static class AlertSources
{
    private sealed record File(AlertSource[] Sources);

    public static readonly IReadOnlyList<AlertSource> All = Load();

    private static AlertSource[] Load()
    {
        using var stream = typeof(AlertSources).Assembly.GetManifestResourceStream("alert-sources.json")!;
        return JsonSerializer.Deserialize<File>(stream, WeatherJson.Options)!.Sources;
    }

    /// <summary>The services whose feeds can have warnings for this position.</summary>
    public static IReadOnlyList<AlertSource> For(double lat, double lon, IReadOnlyList<AlertSource>? sources = null)
    {
        var near = Geo.Countries.Near(lat, lon);
        return (sources ?? All).Where(s => s.Countries.Any(near.Contains) && s.Match switch
        {
            // near the borders of Hong Kong and Macao both sides count: the county grid and the border decide
            "cn" => CnCounties.At(lat, lon) != null,
            "territory" when s.Country == "hk" => Geo.MapOffset.InHongKong(lat, lon),
            _ => true
        }).ToArray();
    }
}
