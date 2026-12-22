using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Notify;
using GlassWeather.Core.Storage;
using Velopack;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

internal static class Program
{
    [DllImport("shell32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string? id);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint length, char[]? name);

    // True when this process runs with a packaged (MSIX) app's identity, e.g. started from inside the Claude desktop
    // app. Windows then redirects writes under %APPDATA% into that package's private LocalCache while deletes still
    // reach the real folder, so the widget would keep a hidden copy of the settings that the normal, autostarted
    // widget never sees (this lost two locations and the QWeather key once).
    private static bool InsidePackage()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, null) != 15700;   // APPMODEL_ERROR_NO_PACKAGE
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // Velopack first: run as an install / update / uninstall hook, it does its job and exits here; on a normal start it
        // applies an update downloaded earlier and restarts into it.
        VelopackApp.Build()
            .OnAfterUpdateFastCallback(_ => Quietly(Installation.PointUninstallAtSettings))
            .OnBeforeUninstallFastCallback(_ => Quietly(Installation.RemoveStartupAndShortcuts))
            .Run();
        var code = 0;
        NativeLog? log = null;
        WidgetOptions? options = null;
        RunMarker? run = null;
        try
        {
            options = WidgetOptions.Parse(args);
            log = new NativeLog(options.Profile);
            if (options.Unknown.Count > 0) SafeLog(log, "Ignored arguments: " + string.Join(' ', options.Unknown));
            using var instance = options.Shots == null ? new InstanceChannel(options) : null;
            if (instance?.Primary == false)
            {
                instance.ForwardAsync(args).GetAwaiter().GetResult();
                return 0;
            }
            if (instance != null && !options.Isolated && InsidePackage() && Environment.ProcessPath is { } self)
            {
                // restart outside the package: explorer.exe launches it in the normal user context
                SafeLog(log, "Started inside a packaged app; restarting through explorer.exe so settings go to the real data folder.");
                instance.Dispose();
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{self}\"") { UseShellExecute = false })?.Dispose();
                return 0;
            }
            // Velopack has just given the process an id of its own. Windows heads a notification with the raw id unless a
            // Start menu shortcut carries it, and that shortcut can be switched off: without an id it takes the program
            // file's icon and description ("Glass Weather").
            SetCurrentProcessExplicitAppUserModelID(null);
            if (!options.Isolated)
            {
                // Velopack's own uninstall is silent: send Windows' "Uninstall" to the settings window's dialog instead
                Quietly(Installation.PointUninstallAtSettings);
                Quietly(Installation.AdoptStartupAndShortcuts);
            }
            if (options.Shots == null)
            {
                // any thread; the process ends right after this
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    if (e.ExceptionObject is not Exception error) return;
                    CrashReport.From(error, CrashName, DateTimeOffset.Now).Save(options.Profile);
                    SafeLog(log, "Crashed: " + error);
                };
                run = new RunMarker(options.Profile, Environment.ProcessId, DateTimeOffset.Now);
            }
            Run(options, instance, log, run);
            code = Environment.ExitCode;
            if (failure != null) CouldNotStart(options, log, failure);
        }
        catch (Exception ex)
        {
            if (log != null) SafeLog(log, "Widget could not start: " + ex);
            else Console.Error.WriteLine(ex.Message);
            if (log != null && options is { Shots: null }) CouldNotStart(options, log, ex);
            code = 1;
        }
        run?.Finished();
        return code;
    }

    private const string CrashName = "widget";
    private static volatile Exception? failure;   // what ended the render thread

    // No card and no tray icon to say so: the settings window shows the report, once for each kind of failure.
    private static void CouldNotStart(WidgetOptions options, NativeLog log, Exception error)
    {
        if (options.Shots != null) return;
        CrashReport.From(error, CrashName, DateTimeOffset.Now).Save(options.Profile);
        if (CrashReport.Read(options.Profile, DateTimeOffset.Now) is not { Notified: false } report) return;
        CrashReport.MarkNotified(options.Profile, report);
        OpenSettings(options, log, "about");
    }

    // At the start after a crash: complete the report with what Windows recorded, and say it once.
    private static void TellLastCrash(WidgetOptions options, RunMarker? run, WidgetWindow window)
    {
        var now = DateTimeOffset.Now;
        var report = CrashReport.Read(options.Profile, now);
        if (run?.Unfinished is { } last && !(report?.Program == CrashName && report.Time >= last.Started) &&
            WindowsCrashLog.Find(last.Pid, last.Started, CrashName, last.Version) is { } native)
        {
            native.Save(options.Profile);
            report = CrashReport.Read(options.Profile, now);
        }
        if (report is { Notified: false } && window.NotifyCrash()) CrashReport.MarkNotified(options.Profile, report);
    }

    [DllImport("ntdll")] private static extern void RtlFillMemory(nint at, nint length, byte value);
    private static void CrashNow(string kind, WidgetWindow window)
    {
        if (kind == "start") throw new InvalidOperationException("--crash=start");
        if (kind == "ui") window.Dispatch(() => throw new InvalidOperationException("--crash=ui"));
        if (kind == "thread") new Thread(() => throw new InvalidOperationException("--crash=thread")).Start();
        if (kind == "native") new Thread(() => RtlFillMemory(0x100000, 1, 0)).Start();
    }

    // registry and shortcut chores of an installed copy: never a reason for the widget not to start or a hook to fail
    private static void Quietly(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or
            System.Runtime.InteropServices.COMException or InvalidOperationException) { }
    }

    private static void SafeLog(NativeLog log, string message)
    {
        try { log.AppendAsync(message).GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Run(WidgetOptions options, InstanceChannel? instance, NativeLog log, RunMarker? run)
    {
        Directory.CreateDirectory(options.Profile);
        var preview = options.Preview ? new WidgetPreview(options.Profile) : null;
        using var stop = new CancellationTokenSource();
        using var config = ConfigStore.OpenAsync(options.Profile, token: stop.Token).GetAwaiter().GetResult();
        if (options.Shots == null && !options.Preview && config.MigrateLegacyKeyAsync(stop.Token).GetAwaiter().GetResult())
            SafeLog(log, "QWeather key re-saved in the native format.");
        using var weather = preview != null || options.Shots != null ? null :
            new WeatherService(options.Profile, config.WeatherPreferences, config.QWeatherCredentials, getApiKeys: config.ApiKeys);
        var settings = preview?.Config ?? config.Data;
        if (options.Language is { Length: > 0 } overrideLang) settings = settings.With(("language", overrideLang));
        var card = new CardState();
        card.SetExpanded(options.Expanded ?? settings.Flag("expanded"), immediate: true);
        GraphicsHost? graphics = null;
        using var window = new WidgetWindow(options, card, () => graphics?.Wake(), settings);
        using var host = new GraphicsHost(window, card, options, s => SafeLog(log, s), ex => failure = ex);
        graphics = host;
        window.SetLocations(preview?.State() ?? weather?.State() ?? CachedLocations(config),
            (int)(settings.Num("cityIndex") ?? 0), preview?.Time);
        Task writes = Task.CompletedTask;
        var previousConfig = config.Data;
        using var age = new Timer(_ => window.Dispatch(window.RefreshAge), null, Timeout.Infinite, Timeout.Infinite);

        void ScheduleAge()
        {
            if (!options.Preview && card.Expanded && window.IsVisible)
                age.Change(TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
            else age.Change(Timeout.Infinite, Timeout.Infinite);
        }

        void Observe(Task task)
        {
            _ = task.ContinueWith(t => SafeLog(log, $"Background operation failed: {t.Exception!.GetBaseException().GetType().Name}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        void Persist(JsonElement patch)
        {
            if (preview != null || options.Shots != null) return;
            writes = writes.ContinueWith(_ => config.SetAsync(patch), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            Observe(writes);
        }

        window.Persist += Persist;
        window.PositionChanged += pos => Persist(WeatherJson.ToJson(new { nativePosition = pos }));
        window.OpenSettings += () => OpenSettings(options, log);
        window.OpenUpdate += () => OpenSettings(options, log, "about");
        using var updater = preview != null || options.Shots != null ? null :
            Updater.Create(options.Profile, () => config.Data.Boolean("autoUpdate") != false, s => SafeLog(log, s));
        if (updater != null)
            updater.Ready += version => window.Dispatch(() =>
            {
                // announced once per version
                if (config.Data.Text("updateNotified") == version) return;
                window.NotifyUpdate(version);
                Persist(WeatherJson.ToJson(new { updateNotified = version }));
            });
        window.AgeChanged += ScheduleAge;
        var attemptedNames = new HashSet<string>(StringComparer.Ordinal);
        void BackfillLocationNames(JsonElement data)
        {
            if (weather == null || preview != null || options.Shots != null) return;
            var lang = GlassWeather.Core.Text.Tr.Current.Code;
            foreach (var l in data.Get("locations").Rows())
            {
                if (!GlassWeather.Core.Geo.PlaceNames.NeedsLookup(l, lang) || l.Text("id") is not { Length: > 0 } id) continue;
                if (!attemptedNames.Add(id + ":" + lang)) continue;
                if (l.Num("lat") is not { } lat || l.Num("lon") is not { } lon) continue;
                var name = l.Text("name") ?? "";
                var osmId = l.Text("osmId");
                var geoId = l.Num("geoId") is { } gid && gid is > 0 and <= int.MaxValue ? (int)gid : (int?)null;
                Observe(Task.Run(async () =>
                {
                    // the settings window may be looking the same place up right now
                    using var claim = GlassWeather.Core.Geo.PlaceNameClaims.TryClaim(options.Profile, id, lang);
                    if (claim == null) return;
                    var resolved = await weather.ResolvePlaceNamesAsync(lat, lon, name, osmId, geoId, lang, stop.Token).ConfigureAwait(false);
                    if (resolved is not { Count: > 0 } || stop.IsCancellationRequested) return;
                    await config.SetAsync(WeatherJson.ToJson(new
                    {
                        locations = config.Data.Get("locations").Rows().Select(row =>
                        {
                            if (row.Text("id") != id || row.Flag("customName")) return row;
                            var merged = new Dictionary<string, string>(GlassWeather.Core.Geo.PlaceNames.ReadNames(row.Get("names")) ?? new Dictionary<string, string>());
                            foreach (var (k, v) in resolved) merged[k] = v;
                            return row.With(("names", merged));
                        }).ToArray()
                    }), stop.Token).ConfigureAwait(false);
                }));
            }
        }

        if (weather != null)
        {
            window.Refresh += () => Observe(Task.Run(() => weather.RefreshAllAsync(true, stop.Token)));
            window.ViewLocation += id => Observe(Task.Run(() => weather.RefreshIfStaleAsync(id, token: stop.Token)));
            window.Resume += () => Observe(Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stop.Token).ConfigureAwait(false);
                await weather.RefreshAllAsync(true, stop.Token).ConfigureAwait(false);
            }));
            var said = NoticeState.Load(options.Profile);
            var saidAt = 0L;
            weather.Updated += () => window.Dispatch(() =>
            {
                var state = weather.State();
                window.SetLocations(state);
                // each fresh result of the home location is looked at once
                if (config.Data.Boolean("notify") == false || state.FirstOrDefault(l => l.IsHome) is not { } home ||
                    home.Result.Epoch("updatedAt") is not { } at || at == saidAt) return;
                saidAt = at;
                foreach (var notice in WeatherNotices.Next(home.Result, home.Location.Id, said,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), DateTime.Now.Hour)) window.NotifyWeather(notice);
                Observe(said.SaveAsync(options.Profile));
            });
            BackfillLocationNames(settings);
        }

        config.Changed += () => window.Dispatch(() =>
        {
            if (preview != null || options.Shots != null) return;
            var data = config.Data;
            window.ApplyConfig(data);
            if (weather != null)
            {
                var changedLocations = Different("locations", "homeId");
                var coordsChanged = !LocationsSameGeometry(previousConfig, data) || Different("homeId");
                if (changedLocations) window.SetLocations(weather.State());
                if (changedLocations || Different("refreshMinutes")) weather.ConfigurationChanged();
                // 清除学习数据 in the settings window: forget the bias stores, then refresh without the correction
                if (Different("biasClearedAt"))
                    Observe(Task.Run(async () =>
                    {
                        await weather.ClearLearningAsync().ConfigureAwait(false);
                        await weather.RefreshAllAsync(true, stop.Token).ConfigureAwait(false);
                    }));
                else if (Different("qweather", "apiKeys", "weights", "providers") || coordsChanged)
                    Observe(Task.Run(() => weather.RefreshAllAsync(true, stop.Token)));
                BackfillLocationNames(data);
            }
            previousConfig = data;
            bool Different(params string[] keys) => keys.Any(key => !Equal(previousConfig.Get(key), data.Get(key)));
            static bool LocationsSameGeometry(JsonElement a, JsonElement b)
            {
                var ra = a.Get("locations").Rows().Select(l => (l.Text("id"), l.Num("lat"), l.Num("lon"))).ToArray();
                var rb = b.Get("locations").Rows().Select(l => (l.Text("id"), l.Num("lat"), l.Num("lon"))).ToArray();
                return ra.AsSpan().SequenceEqual(rb);
            }
        });

        using var reload = new Timer(_ => Observe(config.ReloadAsync(stop.Token)), null, Timeout.Infinite, Timeout.Infinite);
        using var watcher = preview != null || options.Shots != null ? null : new FileSystemWatcher(options.Profile, "config.json");
        if (watcher != null)
        {
            void Changed(object _, FileSystemEventArgs e) => reload.Change(160, Timeout.Infinite);
            watcher.Created += Changed;
            watcher.Changed += Changed;
            watcher.Renamed += Changed;
            watcher.EnableRaisingEvents = true;
        }
        instance?.Listen(command =>
        {
            var parsed = WidgetOptions.Parse(command);
            if (parsed.Quit) { window.Close(); return; }
            if (parsed.CheckUpdate) { if (updater != null) Observe(updater.CheckAsync()); return; }
            if (parsed.ApplyUpdate) { window.Dispatch(() => { if (updater?.Apply() == true) window.Close(); }); return; }
            var snapshot = parsed.Snapshot;
            window.Dispatch(() =>
            {
                if (snapshot) host.Snapshot(Path.Combine(options.Profile, "widget.bmp"));
                window.ApplyCommands(parsed, requestShow: !snapshot);
            });
        }, s => SafeLog(log, s));

        window.Initialize(config.ReadPosition((int)MathF.Round(window.Scale * 96)));
        if (options.Shots == null)
        {
            window.ApplyCommands(options, requestShow: false);
            if (options.Snapshot && window.IsVisible) host.Snapshot(Path.Combine(options.Profile, "widget.bmp"));
            if (config.Fresh && !options.Isolated)
                Observe(Task.Delay(800, stop.Token).ContinueWith(t => { if (!t.IsCanceled) window.Dispatch(() => OpenSettings(options, log)); }, TaskScheduler.Default));
        }
        host.Start();
        weather?.Start();
        if (options.Shots == null)
            Observe(Task.Delay(3000, stop.Token).ContinueWith(t => { if (!t.IsCanceled) TellLastCrash(options, run, window); }, TaskScheduler.Default));
        if (options.Crash is { } crash) CrashNow(crash, window);
        if (options.Shots == null && !options.Preview) window.ShowTrayHintOnce(settings.Flag("trayHintShown"));
        using var end = options.ExitAfterSeconds == 0 ? null : new Timer(_ => window.Close(), null,
            TimeSpan.FromSeconds(options.ExitAfterSeconds), Timeout.InfiniteTimeSpan);
        while (GetMessage(out var msg, 0, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }
        if (watcher != null) watcher.EnableRaisingEvents = false;
        weather?.Stop();
        stop.Cancel();
        try { writes.GetAwaiter().GetResult(); }
        catch (Exception ex) { SafeLog(log, $"Final configuration save failed: {ex.GetType().Name}"); }
    }

    private static bool Equal(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind &&
        (a.ValueKind == JsonValueKind.Undefined || JsonElement.DeepEquals(a, b));

    private static IReadOnlyList<WeatherLocationState> CachedLocations(ConfigStore config)
    {
        var settings = config.WeatherPreferences();
        var cache = default(JsonElement);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(config.Profile, "weather-cache.json")));
            cache = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return settings.Locations.Select(loc => new WeatherLocationState(loc, loc.Id == settings.HomeId, cache.Get(loc.Id), false)).ToArray();
    }

    private static void OpenSettings(WidgetOptions options, NativeLog log, string? page = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "GlassWeather.Settings.exe");
        if (!File.Exists(path))
        {
            SafeLog(log, "Could not find GlassWeather.Settings.exe.");
            return;
        }
        var start = new ProcessStartInfo(path) { UseShellExecute = false };
        start.ArgumentList.Add("--profile=" + options.Profile);
        if (page != null) start.ArgumentList.Add("--page=" + page);
        try { using var process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _ = Task.Run(() => SafeLog(log, $"Could not start settings (Win32 {ex.NativeErrorCode})."));
        }
    }
}
