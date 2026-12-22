using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using Velopack;
using Velopack.Sources;

namespace GlassWeather.Widget;

// Updates of a Velopack install (setup or portable zip), from the places in ReleaseSource: checked a minute after start and then
// once a day (six hours after a failure) while autoUpdate is on, or when the settings window asks; a new version is
// downloaded in the background and announced once (Ready). It is applied when the user chooses "update and restart" in the settings window, or at the next
// start (Velopack applies a downloaded update in VelopackApp.Run). The state is written to <profile>\update.json for
// the settings window.
internal sealed class Updater : IDisposable
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1), Interval = TimeSpan.FromDays(1), Retry = TimeSpan.FromHours(6);

    private readonly UpdateManager manager;
    private readonly string stateFile;
    private readonly Func<bool> automatic;
    private readonly Action<string> log;
    private readonly Timer timer;
    private readonly SemaphoreSlim busy = new(1);
    private readonly CancellationTokenSource stop = new();

    /// <summary>A new version is downloaded and ready to apply (raised on a worker thread).</summary>
    public event Action<string>? Ready;

    private Updater(UpdateManager manager, string profile, Func<bool> automatic, Action<string> log)
    {
        this.manager = manager;
        this.automatic = automatic;
        this.log = log;
        stateFile = Path.Combine(profile, "update.json");
        Write("idle", null);
        timer = new Timer(_ => _ = CheckOnScheduleAsync(), null, FirstCheck, Timeout.InfiniteTimeSpan);
    }

    private async Task CheckOnScheduleAsync()
    {
        var next = !automatic() || await CheckAsync().ConfigureAwait(false) ? Interval : Retry;
        try { timer.Change(next, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Null for a build or an install.ps1 copy: nothing to update.</summary>
    public static Updater? Create(string profile, Func<bool> automatic, Action<string> log)
    {
        if (Installation.Kind == InstallKind.None) return null;
        // GLASSWEATHER_UPDATE_FEED: a local folder of packages, to test updates without publishing
        IUpdateSource source = Environment.GetEnvironmentVariable("GLASSWEATHER_UPDATE_FEED") is { Length: > 0 } feed
            ? new SimpleFileSource(new DirectoryInfo(feed)) : new ReleaseSource(log);
        try
        {
            var manager = new UpdateManager(source);
            return manager.IsInstalled ? new Updater(manager, profile, automatic, log) : null;
        }
        catch (Exception e)
        {
            log("Updates unavailable: " + e.GetType().Name);
            return null;
        }
    }

    /// <summary>False when the check or the download failed.</summary>
    public Task<bool> CheckAsync() => Task.Run(async () =>
    {
        if (!await busy.WaitAsync(0).ConfigureAwait(false)) return true;
        string? found = null;
        try
        {
            if (manager.UpdatePendingRestart is { } pending)
            {
                Write("ready", pending.Version.ToString());
                Ready?.Invoke(pending.Version.ToString());
                return true;
            }
            Write("checking", null);
            var info = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info == null) { Write("latest", null); return true; }
            var version = found = info.TargetFullRelease.Version.ToString();
            await manager.DownloadUpdatesAsync(info, null, stop.Token).ConfigureAwait(false);
            Write("ready", version);
            Ready?.Invoke(version);
            return true;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return true; }
        catch (Exception e)
        {
            log("Update check failed: " + e.GetType().Name + ": " + e.Message);
            Write(found == null ? "failed" : "notDownloaded", found);
            return false;
        }
        finally { busy.Release(); }
    });

    /// <summary>
    /// Hands a downloaded update to Velopack's updater, which waits for this process to exit (the caller closes the
    /// widget right after), stops the settings window if it is open, replaces the files and starts the new version.
    /// </summary>
    public bool Apply()
    {
        if (manager.UpdatePendingRestart is not { } pending) return false;
        manager.WaitExitThenApplyUpdates(pending, true, true, []);
        return true;
    }

    private void Write(string state, string? available)
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                state, available, current = manager.CurrentVersion?.ToString(), kind = Installation.Kind.ToString().ToLowerInvariant(),
                at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, WeatherJson.Options);
            var temp = stateFile + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, stateFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        stop.Cancel();
        timer.Dispose();
        stop.Dispose();
    }
}
