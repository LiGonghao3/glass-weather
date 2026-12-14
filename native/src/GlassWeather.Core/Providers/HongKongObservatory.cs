using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core.Fusion;
using static GlassWeather.Core.WeatherJson;
using static GlassWeather.Core.Providers.ProviderData;

namespace GlassWeather.Core.Providers;

public sealed class HongKongObservatory(IWeatherHttp http)
{
    public const string Label = "香港天文台";
    private const string Endpoint = "https://data.weather.gov.hk/weatherAPI/opendata/weather.php?lang=sc&dataType=";

    public static double? Median(IEnumerable<double?> values)
    {
        var finite = values.OfType<double>().Where(double.IsFinite).ToArray();
        return finite.Length == 0 ? null : WeatherFusion.Median(finite);
    }

    private static double? PickValue(JsonElement data)
    {
        var rows = data.Rows().Where(d => d.Num("value") != null).ToArray();
        return rows.FirstOrDefault(d => d.Text("place") == Label).Num("value") ?? Median(rows.Select(d => d.Num("value")));
    }

    // hko.js hkoIconToCat. 80 大风 / 81 干燥 / 82 潮湿 / 90–93 炎热 暖 凉 寒冷 are wind, humidity and temperature notes,
    // not the sky: no category, so the Observatory has no vote on the weather (2026-12-14)
    public static string? IconToCategory(double? code) => code switch
    {
        50 or (>= 70 and <= 77) => "clear",
        80 or 81 or 82 or (>= 90 and <= 93) => null,
        51 => "few", 52 => "partly", 53 or 54 => "shower",
        62 => "lightRain", 63 => "rain", 64 => "heavyRain", 65 => "thunder",
        83 or 84 => "fog", 85 => "haze", _ => "overcast"
    };

    public static int? PsrToPop(string? psr) => psr?.Trim() switch
    {
        "高" => 80, "中高" => 60, "中" => 45, "中低" => 25, "低" => 10, _ => null
    };

    public static JsonElement ParseReadings(JsonElement json, long now)
    {
        var temperature = json.Get("temperature");
        var temp = PickValue(temperature.Get("data"));
        if (temp == null) return Null;
        var icon = json.Get("icon");
        if (icon.ValueKind == JsonValueKind.Array) icon = icon.At(0);
        return ToJson(new
        {
            time = ParseTime(json.NonEmpty("updateTime") ?? temperature.Text("recordTime")) ?? now, temp,
            feels = (double?)null, humidity = PickValue(json.Get("humidity").Get("data")), wind = (double?)null,
            windDeg = (double?)null, gust = (double?)null, pressure = (double?)null, precip = (double?)null,
            cat = IconToCategory(icon.Num()), isDay = (bool?)null
        });
    }

    public static JsonElement[] ParseForecast(JsonElement json) => json.Get("weatherForecast").Rows().Select(f =>
    {
        var raw = f.Text("forecastDate") ?? "";
        var date = Regex.IsMatch(raw, @"^\d{8}$") ? $"{raw[..4]}-{raw[4..6]}-{raw[6..]}" : raw;
        return ToJson(new
        {
            date, max = f.Get("forecastMaxtemp").Num("value"), min = f.Get("forecastMintemp").Num("value"),
            cat = IconToCategory(f.Num("ForecastIcon")), pop = PsrToPop(f.Text("PSR")),
            sunrise = (long?)null, sunset = (long?)null, uv = (double?)null
        });
    }).Where(d => Regex.IsMatch(d.Text("date")!, @"^\d{4}-\d{2}-\d{2}$") &&
        d.Num("max") != null && d.Num("min") != null).ToArray();

    private async Task<JsonElement> GetAsync(string type, CancellationToken token)
    {
        var response = await RequestLocal(http, Endpoint + type, "香港天文台暂时无法连接", token).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException($"香港天文台返回 HTTP {(int)response.Status}");
        if (response.Body.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            throw new InvalidOperationException("香港天文台返回了无法解析的数据");
        return response.Body;
    }

    public async Task<JsonElement> FetchAsync(Coordinates loc, long now, CancellationToken token)
    {
        var parts = await Task.WhenAll(GetAsync("rhrread", token), GetAsync("fnd", token)).ConfigureAwait(false);
        return ToJson(new
        {
            source = "hko", label = Label, upstream = "hko", observed = true,
            obs = new { station = Label, distKm = HaversineKm(loc, new(22.3019, 114.1742)), elev = 32 },
            current = ParseReadings(parts[0], now), hourly = Empty, daily = ParseForecast(parts[1]), tzOffset = 28800
        });
    }
}
