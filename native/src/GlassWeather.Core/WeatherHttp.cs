using System.Net;
using System.Text.Json;

namespace GlassWeather.Core;

public sealed record WeatherResponse(HttpStatusCode Status, JsonElement Body)
{
    public bool Ok => (int)Status is >= 200 and < 300;
}

public interface IWeatherHttp
{
    Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null);
}

public sealed class WeatherHttp : IWeatherHttp
{
    private static readonly HttpClient SharedClient = CreateClient(allowRedirect: true);
    private static readonly HttpClient AuthenticatedClient = CreateClient(allowRedirect: false);

    private readonly HttpClient? client;

    public WeatherHttp(HttpClient? client = null) => this.client = client;

    private static HttpClient CreateClient(bool allowRedirect) => new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = allowRedirect
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers != null)
            foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);

        try
        {
            // HttpClient can forward custom headers on redirects. Keep the API key on its configured host.
            var transport = client ?? (request.Headers.Contains("X-QW-Api-Key") ? AuthenticatedClient : SharedClient);
            using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
                return new(response.StatusCode, json.RootElement.Clone());
            }
            catch (JsonException)
            {
                return new(response.StatusCode, WeatherJson.ToJson<object?>(null));
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("请求超时", ex);
        }
    }
}
