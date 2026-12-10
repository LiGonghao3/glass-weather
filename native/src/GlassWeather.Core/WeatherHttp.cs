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
    private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly HttpClient SharedClient = CreateClient(allowRedirect: true);
    private static readonly HttpClient AuthenticatedClient = CreateClient(allowRedirect: false);

    private readonly HttpClient? client;
    private readonly TimeSpan attemptTimeout;
    private readonly TimeSpan retryDelay;
    private readonly int maxRetries;

    public WeatherHttp(HttpClient? client = null)
        : this(client, DefaultAttemptTimeout, DefaultRetryDelay, maxRetries: 1) { }

    internal WeatherHttp(HttpClient? client, TimeSpan? attemptTimeout = null, TimeSpan? retryDelay = null, int maxRetries = 1)
    {
        this.client = client;
        this.attemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
        this.retryDelay = retryDelay ?? DefaultRetryDelay;
        this.maxRetries = Math.Max(0, maxRetries);
    }

    private static HttpClient CreateClient(bool allowRedirect) => new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = allowRedirect,
        ConnectTimeout = DefaultConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static bool IsTransientStatus(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    public async Task<WeatherResponse> GetAsync(string url, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(attemptTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers != null)
                foreach (var (key, value) in headers) request.Headers.TryAddWithoutValidation(key, value);

            try
            {
                // HttpClient can forward custom headers on redirects. Keep the API key on its configured host.
                var transport = client ?? (request.Headers.Contains("X-QW-Api-Key") ? AuthenticatedClient : SharedClient);
                using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (IsTransientStatus(response.StatusCode) && attempt < maxRetries && !cancellationToken.IsCancellationRequested)
                {
                    if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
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
                if (attempt < maxRetries)
                {
                    if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new TimeoutException("请求超时", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < maxRetries && !cancellationToken.IsCancellationRequested)
            {
                if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
