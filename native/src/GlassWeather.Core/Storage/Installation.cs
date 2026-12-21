using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace GlassWeather.Core.Storage;

/// <summary>How this copy got onto the machine.</summary>
public enum InstallKind
{
    /// <summary>A build, or native/tools/install.ps1: nothing to update or uninstall.</summary>
    None,
    /// <summary>The Velopack setup: root\Update.exe, root\current\(app files), an entry in Installed apps.</summary>
    Installed,
    /// <summary>The Velopack portable zip: the same layout plus root\.portable, no entry in Installed apps.</summary>
    Portable,
}

/// <summary>
/// The installed copy as both programs see it: where it lives, its entry in Windows' Installed apps, and what
/// uninstalling it has to clean up besides Velopack's own files. Also the profile and single-instance naming shared by
/// the widget and the settings window.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Installation
{
    public const string AppId = "io.github.glassweather.widget";
    public const string ShortcutName = "Glass Weather.lnk";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";

    /// <summary>The install folder (the parent of current\), or null when this copy was not installed by Velopack.</summary>
    public static string? Root { get; } = FindRoot(AppContext.BaseDirectory);

    public static InstallKind Kind => Root == null ? InstallKind.None
        : File.Exists(Path.Combine(Root, ".portable")) ? InstallKind.Portable : InstallKind.Installed;

    public static string? UpdateExe => Root == null ? null : Path.Combine(Root, "Update.exe");

    internal static string? FindRoot(string baseDirectory)
    {
        var dir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory));
        return dir.Name.Equals("current", StringComparison.OrdinalIgnoreCase) && dir.Parent is { } parent &&
            File.Exists(Path.Combine(parent.FullName, "Update.exe")) ? parent.FullName : null;
    }

    /// <summary>The package id the setup was built with (the name of the Installed apps entry), from current\sq.version.</summary>
    public static string? PackageId()
    {
        if (Root == null) return null;
        try
        {
            var doc = XDocument.Load(Path.Combine(Root, "current", "sq.version"));
            return doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "id")?.Value is { Length: > 0 } id ? id : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { return null; }
    }

    public static string StandardProfile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "glass-weather");

    /// <summary>
    /// The profile used without --profile. GLASSWEATHER_PROFILE replaces it, so an installed test build can run as the
    /// normal app (tray, notifications, uninstall) next to the user's own copy without touching its data.
    /// </summary>
    public static string DefaultProfile =>
        Environment.GetEnvironmentVariable("GLASSWEATHER_PROFILE") is { Length: > 0 } profile ? Path.GetFullPath(profile) : StandardProfile;

    public static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The widget's single-instance mutex and command pipe: the app id for the standard profile, else one per profile.</summary>
    public static string ChannelName(string profile) => SameFolder(profile, StandardProfile) ? AppId : AppId + "." +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile)).ToUpperInvariant()))[..12]);

    /// <summary>
    /// Points "Uninstall" in Windows' Installed apps at the settings window's uninstall dialog instead of Velopack's silent
    /// uninstall (which stays as QuietUninstallString). Velopack rewrites the entry when it installs and updates, so this runs
    /// on every start and after every update.
    /// </summary>
    public static void PointUninstallAtSettings()
    {
        if (Kind != InstallKind.Installed || PackageId() is not { } id) return;
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey + id, writable: true);
        if (key == null) return;
        var command = $"\"{Path.Combine(Root!, "current", "GlassWeather.Settings.exe")}\" --uninstall";
        if (key.GetValue("UninstallString") as string != command) key.SetValue("UninstallString", command);
    }

    /// <summary>
    /// What uninstalling leaves behind besides Velopack's files: the autostart entry and the shortcuts the settings window
    /// made, but only those that start this copy (a build or another install keeps its own).
    /// </summary>
    public static void RemoveStartupAndShortcuts()
    {
        if (Root is not { } root) return;
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            if (run?.GetValue(AppId) is string value && Inside(value.Trim('"'), root)) run.DeleteValue(AppId, throwOnMissingValue: false);
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs })
        {
            var file = Path.Combine(Environment.GetFolderPath(folder), ShortcutName);
            try
            {
                if (File.Exists(file) && ShortcutTarget(file) is { } target && Inside(target, root)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
        }
    }

    /// <summary>
    /// Moves the autostart entry and the shortcuts over to this install when they start another copy of the widget, such
    /// as a 0.2.x folder unzipped by hand, which stops working once that folder is deleted. Skipped for a test build
    /// (GLASSWEATHER_PROFILE set), which must leave the user's own copy alone.
    /// </summary>
    public static void AdoptStartupAndShortcuts()
    {
        if (Kind != InstallKind.Installed || Root is not { } root ||
            Environment.GetEnvironmentVariable("GLASSWEATHER_PROFILE") is { Length: > 0 }) return;
        var exe = Path.Combine(root, "current", WidgetExeName);
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            if (run?.GetValue(AppId) is string value && Foreign(value.Trim('"'), root)) run.SetValue(AppId, $"\"{exe}\"");
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs })
        {
            var file = Path.Combine(Environment.GetFolderPath(folder), ShortcutName);
            try
            {
                if (!File.Exists(file) || Type.GetTypeFromProgID("WScript.Shell") is not { } shellType) continue;
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic link = shell.CreateShortcut(file);
                if (link.TargetPath is not string target || !Foreign(target, root)) continue;
                link.TargetPath = exe;
                link.WorkingDirectory = Path.GetDirectoryName(exe);
                link.IconLocation = exe + ",0";
                link.Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
        }
    }

    private const string WidgetExeName = "GlassWeather.Widget.exe";

    /// <summary>A path to another copy of the widget's exe (not this install's).</summary>
    internal static bool Foreign(string path, string root) =>
        Path.GetFileName(path).Equals(WidgetExeName, StringComparison.OrdinalIgnoreCase) && !Inside(path, root);

    private static bool Inside(string path, string root)
    {
        try { return Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static string? ShortcutTarget(string file)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return null;
        dynamic shell = Activator.CreateInstance(shellType)!;
        return shell.CreateShortcut(file).TargetPath as string;
    }
}
