using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using GlassWeather.Core.Storage;

namespace GlassWeather.Settings;

internal static class Program
{
    // GlassWeather.Settings.exe [--profile=<dir>] [--page=<id>] [--uninstall]
    // The widget passes its profile; Windows' "Uninstall" (Installed apps) starts it with --uninstall only, on the default profile.
    [STAThread]
    private static int Main(string[] args)
    {
        string? Arg(string name) => args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
        var profile = Path.GetFullPath(Arg("--profile") is { Length: > 0 } p ? p : Installation.DefaultProfile);
        var uninstall = args.Contains("--uninstall");
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ToUpperInvariant()))[..12]);
        // the uninstall dialog may open while the settings window is already open
        using var singleton = new Mutex(true, @"Local\GlassWeather.Settings." + id + (uninstall ? ".uninstall" : ""), out var first);
        if (!first) return 0;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception error) return;
            CrashReport.From(error, "settings", DateTimeOffset.Now).Save(profile);
            try { new NativeLog(profile).AppendAsync("Settings crashed: " + error).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
        try
        {
            using var config = ConfigStore.OpenAsync(profile, cleanTemps: false).GetAwaiter().GetResult();
            // The window carries its own styles (SettingsTheme.xaml, a port of the original settings.css), so no WPF theme here.
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var window = new SettingsWindow(config, page: uninstall ? "general" : Arg("--page"));
            if (uninstall) window.UninstallOnOpen();
            return app.Run(window);
        }
        finally { singleton.ReleaseMutex(); }
    }
}
