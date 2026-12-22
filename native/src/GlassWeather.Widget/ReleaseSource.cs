using System.Text.Json;
using GlassWeather.Core;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace GlassWeather.Widget;

/// <summary>
/// Where updates come from, for networks where GitHub is slow, limited or blocked. The feed (releases.win.json: versions
/// and checksums) is read from the latest GitHub release, else from the copy release.ps1 puts on the branch "updates",
/// through jsDelivr. A package comes from its GitHub release, else from the mirrors that copy names ("Mirrors"), so a mirror
/// added later reaches copies already installed. Velopack checks every package against the feed's checksum.
/// Plain addresses only: the GitHub API refuses after 60 anonymous requests an hour from one address. jsDelivr allows no
/// Windows programs or zips, so packages must never be put there.
/// </summary>
internal sealed class ReleaseSource(Action<string> log) : IUpdateSource
{
    private const string Release = "https://github.com/LiGonghao3/glass-weather/releases/latest/download/";
    private const string Package = "https://github.com/LiGonghao3/glass-weather/releases/download/v{version}/{file}";
    private static readonly string[] Copies =
    [
        "https://cdn.jsdelivr.net/gh/LiGonghao3/glass-weather@updates/",
        "https://fastly.jsdelivr.net/gh/LiGonghao3/glass-weather@updates/",
    ];
    // a blocked connection often opens and then sends nothing: give up when no data comes for this long
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(30), FeedTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private string channel = "win";

    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null,
        VelopackAsset? latestLocalRelease = null)
    {
        this.channel = channel;
        var feed = VelopackAssetFeed.FromJson(await ReadFeedAsync([Release, .. Copies]).ConfigureAwait(false));
        // A release lists only its own delta package, made from the release before it (the second full package listed). On
        // any older version it must not be used: files it calls unchanged are kept without a check, so a change made in a
        // skipped version would be lost. Such a copy downloads the full package.
        var from = feed.Assets.Where(a => a.Type == VelopackAssetType.Full).OrderByDescending(a => a.Version).Skip(1).FirstOrDefault();
        return from != null && latestLocalRelease?.Version == from.Version ? feed
            : new VelopackAssetFeed { Assets = feed.Assets.Where(a => a.Type != VelopackAssetType.Delta).ToArray() };
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress,
        CancellationToken cancelToken = default)
    {
        string Address(string template) => template.Replace("{version}", releaseEntry.Version.ToString()).Replace("{file}", releaseEntry.FileName);
        try { await DownloadAsync(Address(Package), localFile, releaseEntry.Size, progress, cancelToken).ConfigureAwait(false); }
        catch (Exception e) when (Failed(e, cancelToken))
        {
            log($"Update package not available from {new Uri(Package).Host}: {e.GetType().Name}");
            foreach (var mirror in await MirrorsAsync().ConfigureAwait(false))
            {
                try
                {
                    await DownloadAsync(Address(mirror), localFile, releaseEntry.Size, progress, cancelToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception m) when (Failed(m, cancelToken)) { log($"Update package not available from {new Uri(mirror).Host}: {m.GetType().Name}"); }
            }
            throw;
        }
    }

    private async Task<string> ReadFeedAsync(IEnumerable<string> places)
    {
        Exception? last = null;
        foreach (var place in places)
        {
            try
            {
                using var limit = new CancellationTokenSource(FeedTimeout);
                var json = await Http.GetStringAsync($"{place}releases.{channel}.json", limit.Token).ConfigureAwait(false);
                using var _ = JsonDocument.Parse(json);   // a sign-in page of a public network also answers 200
                return json;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                last = e;
                log($"Update feed not available from {new Uri(place).Host}: {e.GetType().Name}");
            }
        }
        throw last!;
    }

    private async Task<IReadOnlyList<string>> MirrorsAsync()
    {
        try
        {
            using var copy = JsonDocument.Parse(await ReadFeedAsync(Copies).ConfigureAwait(false));
            return copy.RootElement.Get("Mirrors").Rows().Select(m => m.GetString() ?? "")
                .Where(m => m.StartsWith("https://", StringComparison.Ordinal) && Uri.IsWellFormedUriString(m.Replace("{", "").Replace("}", ""), UriKind.Absolute))
                .ToArray();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException) { return []; }
    }

    private static bool Failed(Exception e, CancellationToken stop) =>
        !stop.IsCancellationRequested && e is (HttpRequestException or OperationCanceledException or IOException);

    private static async Task DownloadAsync(string address, string file, long size, Action<int> progress, CancellationToken stop)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(stop);
        stall.CancelAfter(Stall);
        using var response = await Http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var from = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using var to = new FileStream(file, FileMode.Create, FileAccess.Write);
        var buffer = new byte[81920];
        long done = 0;
        for (int read; (read = await from.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0;)
        {
            stall.CancelAfter(Stall);
            await to.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
            done += read;
            if (size > 0) progress((int)Math.Min(100, done * 100 / size));
        }
        if (size > 0 && done != size) throw new IOException($"got {done} of {size} bytes");
    }
}
