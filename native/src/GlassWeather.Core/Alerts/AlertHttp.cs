using System.Net;

namespace GlassWeather.Core.Alerts;

/// <summary>Body as bytes (XML declares its own encoding); NotModified when the feed did not change.</summary>
public sealed record AlertResponse(HttpStatusCode Status, byte[] Body, DateTimeOffset? LastModified)
{
    public bool Ok => (int)Status is >= 200 and < 300;
}

public interface IAlertHttp
{
    Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token);
}

public sealed class AlertHttp : IAlertHttp
{
    private const int MaxBytes = 8 * 1024 * 1024;   // the largest national feeds are under 1 MB
    private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = DefaultConnectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient? client;
    private readonly TimeSpan attemptTimeout;
    private readonly TimeSpan retryDelay;
    private readonly int maxRetries;

    public AlertHttp(HttpClient? client = null)
        : this(client, DefaultAttemptTimeout, DefaultRetryDelay, maxRetries: 1) { }

    internal AlertHttp(HttpClient? client, TimeSpan? attemptTimeout = null, TimeSpan? retryDelay = null, int maxRetries = 1)
    {
        this.client = client;
        this.attemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
        this.retryDelay = retryDelay ?? DefaultRetryDelay;
        this.maxRetries = Math.Max(0, maxRetries);
    }

    public async Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token)
    {
        var transport = client ?? SharedClient;
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(attemptTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", Providers.ProviderData.UserAgent);
            if (ifModifiedSince is { } since) request.Headers.IfModifiedSince = since;
            try
            {
                using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotModified) return new(response.StatusCode, [], ifModifiedSince);
                if (WeatherHttp.IsTransientStatus(response.StatusCode) && attempt < maxRetries && !token.IsCancellationRequested)
                {
                    if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, token).ConfigureAwait(false);
                    continue;
                }
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxBytes) throw new InvalidOperationException("预警数据过大");
                    buffer.Write(chunk, 0, read);
                }
                return new(response.StatusCode, buffer.ToArray(), response.Content.Headers.LastModified);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
            {
                if (attempt < maxRetries)
                {
                    if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, token).ConfigureAwait(false);
                    continue;
                }
                throw new TimeoutException("请求超时", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt < maxRetries && !token.IsCancellationRequested)
            {
                if (retryDelay > TimeSpan.Zero) await Task.Delay(retryDelay, token).ConfigureAwait(false);
            }
        }
    }
}
