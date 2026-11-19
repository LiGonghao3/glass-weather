using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using GlassWeather.Core.Storage;

namespace GlassWeather.Settings;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var value = args.SingleOrDefault(a => a.StartsWith("--profile=", StringComparison.Ordinal));
        if (value == null) return 2;
        var profile = Path.GetFullPath(value["--profile=".Length..]);
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ToUpperInvariant()))[..12]);
        using var singleton = new Mutex(true, @"Local\GlassWeather.Settings." + id, out var first);
        if (!first) return 0;
        try
        {
            using var config = ConfigStore.OpenAsync(profile, cleanTemps: false).GetAwaiter().GetResult();
            // The window carries its own styles (SettingsTheme.xaml, a port of the original settings.css), so no WPF theme here.
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            return app.Run(new SettingsWindow(config));
        }
        finally { singleton.ReleaseMutex(); }
    }
}
