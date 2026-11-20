using System.Text.Json;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed record LocalProvider(string Id, string Label, string Recommend, string CoverageText, string Homepage,
    IReadOnlyList<ProviderCoverage> Coverage, Func<Coordinates, long, CancellationToken, Task<JsonElement>> Fetch);

public sealed record LocalSelection(IReadOnlyList<LocalProvider> Use, IReadOnlyList<JsonElement> Na);

public sealed class ProviderRegistry
{
    private readonly LocalProvider[] providers;

    public ProviderRegistry(IWeatherHttp http)
    {
        Metar = new Metar(http);
        providers =
        [
            new("hko", HongKongObservatory.Label, "香港（当地推荐）", "香港", "https://www.hko.gov.hk",
                [new(22.13, 22.58, 113.82, 114.45)], new HongKongObservatory(http).FetchAsync),
            new("nws", NationalWeatherService.Label, "美国（当地推荐）", "美国（含阿拉斯加、夏威夷、波多黎各）", "https://www.weather.gov",
                [new(24, 50, -125, -66), new(51, 72, -170, -129), new(18.5, 22.5, -161, -154), new(17.5, 18.6, -67.5, -65)],
                new NationalWeatherService(http).FetchAsync),
            new("dwd", BrightSky.Label, "德国（当地推荐）", "德国", "https://brightsky.dev",
                [new(47.2, 55.1, 5.8, 15.1)], new BrightSky(http).FetchAsync),
            new("metar", Metar.Label, "全球（机场实测）", $"附近 {Metar.MaxKm} km 内有机场的地点", "https://aviationweather.gov/data/api/",
                [new(-90, 90, -180, 180)], Metar.FetchAsync)
        ];
    }

    // shared with the bias learning so both use one station cache
    public Metar Metar { get; }

    private static bool Enabled(JsonElement config, string id) => config.Get(id).Boolean("enabled") != false;

    public LocalSelection Select(Coordinates loc, JsonElement config)
    {
        var use = new List<LocalProvider>();
        var na = new List<JsonElement>();
        foreach (var provider in providers)
        {
            if (!Enabled(config, provider.Id))
                na.Add(Unavailable(provider.Id, provider.Label, provider.Id, "已在设置中停用"));
            else if (!provider.Coverage.Any(box => box.Contains(loc)))
                na.Add(Unavailable(provider.Id, provider.Label, provider.Id, "仅覆盖" + provider.CoverageText));
            else use.Add(provider);
        }
        return new(use, na);
    }

    public ProviderInfo[] PublicInfo(JsonElement config) => providers.Select(p =>
        new ProviderInfo(p.Id, p.Label, p.Recommend, p.CoverageText, "none", p.Homepage,
            p.Coverage.Select(b => b.Bounds).ToArray(), Enabled(config, p.Id))).ToArray();
}
