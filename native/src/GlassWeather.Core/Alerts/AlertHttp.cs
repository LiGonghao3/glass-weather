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
    private static readonly HttpClient Client = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public async Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", Providers.ProviderData.UserAgent);
        if (ifModifiedSince is { } since) request.Headers.IfModifiedSince = since;
        try
        {
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified) return new(response.StatusCode, [], ifModifiedSince);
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
            throw new TimeoutException("请求超时", ex);
        }
    }
}
