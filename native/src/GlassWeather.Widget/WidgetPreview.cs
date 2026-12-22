using System.Text.Json;
using GlassWeather.Core;

namespace GlassWeather.Widget;

internal sealed class WidgetPreview
{
    private readonly JsonElement root;
    /// <summary>The built-in demo weather, or preview.json in the profile when there is one (design/tools/readme-shots.py).</summary>
    public WidgetPreview(string profile)
    {
        var own = Path.Combine(profile, "preview.json");
        using Stream stream = File.Exists(own) ? File.OpenRead(own) : typeof(WidgetPreview).Assembly.GetManifestResourceStream("GlassWeather.Widget.Assets.Preview.json")!;
        using var doc = JsonDocument.Parse(stream);
        root = doc.RootElement.Clone();
    }

    public JsonElement Config => root.GetProperty("config");
    public long Time => root.GetProperty("now").GetInt64();

    public IReadOnlyList<WeatherLocationState> State() => Config.Get("locations").Rows().Select(l =>
    {
        var location = l.Deserialize<WeatherLocation>(WeatherJson.Options)!;
        return new WeatherLocationState(location, location.Id == Config.Text("homeId"), root.Get("cache").Get(location.Id), false);
    }).ToArray();
}
