using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace GlassWeather.Core.Alerts;

/// <summary>One entry of an RSS or Atom feed of CAP warnings. Embedded: the CAP alert itself, when the feed carries it.</summary>
public sealed record CapFeedItem(string? Url, string? Guid, long? Published, long? Expires, CapAlert? Embedded);

public sealed record CapArea(string? Desc, IReadOnlyList<(double Lat, double Lon)[]> Polygons,
    IReadOnlyList<(double Lat, double Lon, double Km)> Circles, IReadOnlyList<(string Name, string Value)> Geocodes);

public sealed record CapInfo(string? Language, string? Event, string? Severity, string? Urgency, string? Certainty,
    long? Effective, long? Onset, long? Expires, string? SenderName, string? Headline, string? Description,
    string? Instruction, IReadOnlyList<(string Name, string Value)> Parameters, IReadOnlyList<CapArea> Areas,
    string? Web = null);

public sealed record CapAlert(string Identifier, string? Sender, long? Sent, string? Status, string? MsgType, string? Scope,
    IReadOnlyList<string> References, IReadOnlyList<CapInfo> Infos);

/// <summary>Reads CAP 1.1 / 1.2 alerts (OASIS) and the RSS / Atom feeds that list them. Namespaces are ignored.</summary>
public static class Cap
{
    // no DTDs, no external entities: the documents come from the network
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, CheckCharacters = false
    };

    // the bytes go to the XML reader as they are, so the encoding the document declares is the one used
    public static XElement Load(byte[] body)
    {
        using var stream = new MemoryStream(body);
        using var reader = XmlReader.Create(stream, Settings);
        return XElement.Load(reader);
    }

    private static IEnumerable<XElement> Kids(this XElement e, string name) => e.Elements().Where(x => x.Name.LocalName == name);
    private static XElement? Kid(this XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name);
    private static string? Val(this XElement e, string name) => e.Kid(name)?.Value.Trim() is { Length: > 0 } v ? v : null;

    /// <summary>RSS pubDate ("Thu, 10 Dec 2026 09:23:09 +0000" or "GMT") and ISO 8601 times, as Unix ms.</summary>
    public static long? Time(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            return time.ToUnixTimeMilliseconds();
        // RFC 822 zones as "+0000" or names; .NET only reads "+00:00"
        var m = System.Text.RegularExpressions.Regex.Match(text, @"^(.*\d{1,2}:\d{2}(?::\d{2})?)\s*([+-]\d{2})(\d{2})$");
        if (m.Success && DateTimeOffset.TryParse($"{m.Groups[1].Value} {m.Groups[2].Value}:{m.Groups[3].Value}",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            return time.ToUnixTimeMilliseconds();
        return null;
    }

    public static IReadOnlyList<CapFeedItem> ParseFeed(byte[] body)
    {
        var root = Load(body);
        if (root.Name.LocalName == "alert") return [new(null, null, null, null, ParseAlert(root))];
        var items = new List<CapFeedItem>();
        foreach (var e in root.Descendants().Where(x => x.Name.LocalName is "item" or "entry"))
        {
            string? url = null;
            foreach (var link in e.Kids("link"))
            {
                var href = link.Attribute("href")?.Value ?? link.Value.Trim();
                if (string.IsNullOrEmpty(href)) continue;
                var type = link.Attribute("type")?.Value;
                var rel = link.Attribute("rel")?.Value;
                // Atom: the CAP document's link, not the web page or the "related" region page
                if (type is "application/cap+xml" or "application/xml" or "text/xml") { url = href; break; }
                if (rel is null or "alternate" && url == null && type == null) url = href;
            }
            var embedded = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "alert" && x.Kid("identifier") != null);
            var guid = e.Val("guid") ?? e.Val("id") ?? e.Val("identifier");
            var published = Time(e.Val("pubDate") ?? e.Val("published") ?? e.Val("updated") ?? e.Val("sent") ?? e.Val("date"));
            items.Add(new(url, guid, published, Time(e.Val("expires")), embedded == null ? null : ParseAlert(embedded)));
        }
        return items;
    }

    public static CapAlert ParseAlert(byte[] body) => ParseAlert(Load(body));

    public static CapAlert ParseAlert(XElement root)
    {
        if (root.Name.LocalName != "alert") root = root.Descendants().First(x => x.Name.LocalName == "alert");
        // references: "sender,identifier,sent" triples separated by spaces
        var references = (root.Val("references") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Split(',')).Where(p => p.Length >= 2).Select(p => p[1]).ToArray();
        var infos = root.Kids("info").Select(i => new CapInfo(
            i.Val("language"), i.Val("event"), i.Val("severity"), i.Val("urgency"), i.Val("certainty"),
            Time(i.Val("effective")), Time(i.Val("onset")), Time(i.Val("expires")), i.Val("senderName"),
            i.Val("headline"), i.Val("description"), i.Val("instruction"),
            i.Kids("parameter").Select(Pair).Where(p => p.Name.Length > 0).ToArray(),
            i.Kids("area").Select(a => new CapArea(a.Val("areaDesc"),
                a.Kids("polygon").Select(p => Points(p.Value)).Where(p => p.Length >= 3).ToArray(),
                a.Kids("circle").Select(c => Circle(c.Value)).OfType<(double, double, double)>().ToArray(),
                a.Kids("geocode").Select(Pair).Where(p => p.Name.Length > 0).ToArray())).ToArray(), i.Val("web"))).ToArray();
        return new(root.Val("identifier") ?? "", root.Val("sender"), Time(root.Val("sent")), root.Val("status"),
            root.Val("msgType"), root.Val("scope"), references, infos);
    }

    private static (string Name, string Value) Pair(XElement e) => (e.Val("valueName") ?? "", e.Val("value") ?? "");

    // CAP: "lat,lon lat,lon ..." (WGS 84)
    internal static (double Lat, double Lon)[] Points(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(','))
            .Where(p => p.Length >= 2 && Number(p[0]) != null && Number(p[1]) != null)
            .Select(p => (Number(p[0])!.Value, Number(p[1])!.Value)).ToArray();

    // CAP: "lat,lon radius-in-km"
    private static (double, double, double)? Circle(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;
        var center = Points(parts[0]);
        return center.Length == 1 && Number(parts[1]) is { } km ? (center[0].Lat, center[0].Lon, km) : null;
    }

    private static double? Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
}
