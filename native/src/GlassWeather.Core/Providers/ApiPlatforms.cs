using System.Text.Json;
using static GlassWeather.Core.WeatherJson;

namespace GlassWeather.Core.Providers;

// Keys of the API platforms other than QWeather (QWeather also needs a host, see QWeatherCredentials). Null = not used.
public sealed record ApiKeys(string? OpenWeatherMap = null, string? Tomorrow = null, string? WeatherApi = null)
{
    public static readonly ApiKeys None = new();
    public bool Any => OpenWeatherMap != null || Tomorrow != null || WeatherApi != null;
}

public sealed class ApiPlatformException(string message, int status) : InvalidOperationException(message)
{
    public int Status { get; } = status;
}

internal static class ApiPlatform
{
    public static async Task<JsonElement> GetAsync(IWeatherHttp http, string label, string? key, string url, CancellationToken token)
    {
        if (string.IsNullOrEmpty(key)) throw new ApiPlatformException($"未配置 {label} Key", 0);
        var response = await http.GetAsync(url, token).ConfigureAwait(false);
        if (!response.Ok) throw new ApiPlatformException($"{label} 返回 HTTP {(int)response.Status}", (int)response.Status);
        return response.Body;
    }

    public static double? Kmh(double? metresPerSecond) => metresPerSecond * 3.6;

    // the category pair as the engine returns it: [cat, detail]
    public static string?[] Pair(string? cat, string? detail = null) => [cat, detail];
}
