using Microsoft.Win32;

namespace GlassWeather.Widget;

// Current-user autostart (main.js applyAutostart): HKCU\...\Run\io.github.glassweather.widget = "<this exe>".
// An isolated run (--profile) never touches it.
internal static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "io.github.glassweather.widget";

    public static bool Enabled(WidgetOptions options)
    {
        if (options.Isolated) return false;
        using var run = Registry.CurrentUser.OpenSubKey(Key);
        return run?.GetValue(Name) is string { Length: > 0 };
    }

    public static void Set(WidgetOptions options, bool on)
    {
        if (options.Isolated || Environment.ProcessPath is not { } exe) return;
        using var run = Registry.CurrentUser.CreateSubKey(Key);
        if (on) run.SetValue(Name, $"\"{exe}\"");
        else run.DeleteValue(Name, throwOnMissingValue: false);
    }
}
