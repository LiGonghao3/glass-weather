using System.Net;
using System.Text;
using GlassWeather.Core.Alerts;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class HttpResilienceTests
{
    private sealed class SequenceHandler(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] steps)
        : HttpMessageHandler
    {
        private int index;
        public int Calls => index;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var i = Interlocked.Increment(ref index) - 1;
            return steps[Math.Min(i, steps.Length - 1)](request, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage BytesResponse(HttpStatusCode status, string text) =>
        new(status) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };

    [Fact]
    public async Task WeatherHttpRetriesTransientErrorsAnd5xx()
    {
        var netHandler = new SequenceHandler(
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("reset")),
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"ok\":1}")));
        using var netClient = new HttpClient(netHandler);
        var netHttp = new WeatherHttp(netClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        var netRes = await netHttp.GetAsync("https://example.test/a", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, netRes.Status);
        Assert.Equal(1, netRes.Body.GetProperty("ok").GetInt32());
        Assert.Equal(2, netHandler.Calls);

        var statusHandler = new SequenceHandler(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.ServiceUnavailable, "{}")),
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"ok\":2}")));
        using var statusClient = new HttpClient(statusHandler);
        var statusHttp = new WeatherHttp(statusClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        var statusRes = await statusHttp.GetAsync("https://example.test/b", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, statusRes.Status);
        Assert.Equal(2, statusRes.Body.GetProperty("ok").GetInt32());
        Assert.Equal(2, statusHandler.Calls);
    }

    [Fact]
    public async Task WeatherHttpRetriesPerAttemptTimeoutButNotCallerCancelOr4xx()
    {
        var timeoutHandler = new SequenceHandler(
            async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(5), ct); return JsonResponse(HttpStatusCode.OK, "{}"); },
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"ok\":3}")));
        using var timeoutClient = new HttpClient(timeoutHandler);
        var timeoutHttp = new WeatherHttp(timeoutClient, TimeSpan.FromMilliseconds(40), TimeSpan.Zero, maxRetries: 1);
        var res = await timeoutHttp.GetAsync("https://example.test/t", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(2, timeoutHandler.Calls);

        var notFoundHandler = new SequenceHandler(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}")));
        using var notFoundClient = new HttpClient(notFoundHandler);
        var notFoundHttp = new WeatherHttp(notFoundClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        Assert.Equal(HttpStatusCode.NotFound, (await notFoundHttp.GetAsync("https://example.test/404", CancellationToken.None)).Status);
        Assert.Equal(1, notFoundHandler.Calls);

        var rateHandler = new SequenceHandler(
            (_, _) => Task.FromResult(JsonResponse(HttpStatusCode.TooManyRequests, "{}")));
        using var rateClient = new HttpClient(rateHandler);
        var rateHttp = new WeatherHttp(rateClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await rateHttp.GetAsync("https://example.test/429", CancellationToken.None)).Status);
        Assert.Equal(1, rateHandler.Calls);

        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var cancelHandler = new SequenceHandler(
            async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(5), ct); return JsonResponse(HttpStatusCode.OK, "{}"); });
        using var cancelClient = new HttpClient(cancelHandler);
        var cancelHttp = new WeatherHttp(cancelClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelHttp.GetAsync("https://example.test/c", callerCts.Token));
        Assert.Equal(1, cancelHandler.Calls);
    }

    [Fact]
    public async Task AlertHttpRetriesTransientErrorsAndRespects304And404()
    {
        var timeoutHandler = new SequenceHandler(
            async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(5), ct); return BytesResponse(HttpStatusCode.OK, ""); },
            (_, _) => Task.FromResult(BytesResponse(HttpStatusCode.OK, "<rss/>")));
        using var timeoutClient = new HttpClient(timeoutHandler);
        var timeoutHttp = new AlertHttp(timeoutClient, TimeSpan.FromMilliseconds(40), TimeSpan.Zero, maxRetries: 1);
        var ok = await timeoutHttp.GetAsync("https://example.test/rss.xml", null, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("<rss/>", Encoding.UTF8.GetString(ok.Body));
        Assert.Equal(2, timeoutHandler.Calls);

        var notModHandler = new SequenceHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified)));
        using var notModClient = new HttpClient(notModHandler);
        var notModHttp = new AlertHttp(notModClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        var since = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var notMod = await notModHttp.GetAsync("https://example.test/rss.xml", since, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotModified, notMod.Status);
        Assert.Equal(1, notModHandler.Calls);

        var notFoundHandler = new SequenceHandler(
            (_, _) => Task.FromResult(BytesResponse(HttpStatusCode.NotFound, "")));
        using var notFoundClient = new HttpClient(notFoundHandler);
        var notFoundHttp = new AlertHttp(notFoundClient, TimeSpan.FromSeconds(2), TimeSpan.Zero, maxRetries: 1);
        Assert.Equal(HttpStatusCode.NotFound, (await notFoundHttp.GetAsync("https://example.test/missing.xml", null, CancellationToken.None)).Status);
        Assert.Equal(1, notFoundHandler.Calls);
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FlakyDocAlertHttp(byte[] rss, string targetPart, Func<int, Task<AlertResponse>> targetResponse) : IAlertHttp
    {
        public int TargetCalls { get; private set; }

        public Task<AlertResponse> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken token)
        {
            if (url.EndsWith("rss.xml", StringComparison.Ordinal))
                return Task.FromResult(new AlertResponse(HttpStatusCode.OK, rss, null));
            if (!url.Contains(targetPart, StringComparison.Ordinal))
                return Task.FromResult(new AlertResponse(HttpStatusCode.NotFound, [], null));
            TargetCalls++;
            return targetResponse(TargetCalls);
        }
    }

    [Fact]
    public async Task AlertServiceUsesShortCooldownForTransientDocFailures()
    {
        var baseTime = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
        var rss = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "alerts", "cma-rss.xml"));
        var doc = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "alerts", "cma-update.xml"));
        const string target = "6c266f7aa296c6be81ede774edbd7df5";

        // Transient timeout: skipped within 5 min, retried after 6 min
        var clock1 = new MutableClock(baseTime);
        var http1 = new FlakyDocAlertHttp(rss, target, call => call == 1
            ? Task.FromException<AlertResponse>(new TimeoutException("timeout"))
            : Task.FromResult(new AlertResponse(HttpStatusCode.OK, doc, null)));
        var svc1 = new AlertService(http1, null, clock1, AlertSources.All);
        Assert.Empty((await svc1.FetchAsync(39.99, 112.47)).Alerts);
        Assert.Equal(1, http1.TargetCalls);

        clock1.Now = baseTime.AddMinutes(4);
        Assert.Empty((await svc1.FetchAsync(39.99, 112.47)).Alerts);
        Assert.Equal(1, http1.TargetCalls);

        clock1.Now = baseTime.AddMinutes(6);
        var recovered = await svc1.FetchAsync(39.99, 112.47);
        Assert.Single(recovered.Alerts);
        Assert.Equal(2, http1.TargetCalls);

        // Persistent 404: still skipped at +6 min, retried after +31 min
        var clock2 = new MutableClock(baseTime);
        var http2 = new FlakyDocAlertHttp(rss, target, call => call == 1
            ? Task.FromResult(new AlertResponse(HttpStatusCode.NotFound, [], null))
            : Task.FromResult(new AlertResponse(HttpStatusCode.OK, doc, null)));
        var svc2 = new AlertService(http2, null, clock2, AlertSources.All);
        Assert.Empty((await svc2.FetchAsync(39.99, 112.47)).Alerts);
        Assert.Equal(1, http2.TargetCalls);

        clock2.Now = baseTime.AddMinutes(6);
        Assert.Empty((await svc2.FetchAsync(39.99, 112.47)).Alerts);
        Assert.Equal(1, http2.TargetCalls);

        clock2.Now = baseTime.AddMinutes(31);
        Assert.Single((await svc2.FetchAsync(39.99, 112.47)).Alerts);
        Assert.Equal(2, http2.TargetCalls);
    }
}
