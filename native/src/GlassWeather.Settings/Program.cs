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
            // WPF's built-in Fluent system theme is opt-in on .NET 10.
#pragma warning disable WPF0001
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose, ThemeMode = ThemeMode.System };
#pragma warning restore WPF0001
            return app.Run(new SettingsWindow(config));
        }
        finally { singleton.ReleaseMutex(); }
    }
}
