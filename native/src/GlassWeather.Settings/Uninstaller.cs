using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;

namespace GlassWeather.Settings;

/// <summary>What the settings window shows for this copy; settings-shot sets it to render the install-only rows.</summary>
internal static class AppInstall
{
    public static InstallKind Kind { get; set; } = Installation.Kind;
}

/// <summary>Commands to the running widget of a profile, over its single-instance pipe (InstanceChannel).</summary>
internal static class WidgetChannel
{
    public static async Task<bool> SendAsync(string profile, params string[] args)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var pipe = new NamedPipeClientStream(".", Installation.ChannelName(profile), PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            await JsonSerializer.SerializeAsync(pipe, args, cancellationToken: timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            return true;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// Uninstalling, from the General page or from Windows' Installed apps: one dialog (keep or delete the locations and
/// settings, keep by default), a second one before deleting them, then the widget closes, the autostart entry and our
/// shortcuts go, and Velopack's updater removes the program and its Installed apps entry.
/// </summary>
internal static class Uninstaller
{
    public static async Task<bool> RunAsync(SettingsContext ctx)
    {
        if (AppInstall.Kind != InstallKind.Installed || Installation.UpdateExe is not { } updateExe || !File.Exists(updateExe)) return false;
        var (ok, deleteData) = await ctx.ConfirmOption(Tr.T("uninstall.title"), Tr.T("uninstall.body"), Tr.T("uninstall.action"), Tr.T("uninstall.deleteData"));
        if (!ok) return false;
        if (deleteData && !await ctx.Confirm(Tr.T("uninstall.data.title"), Tr.T("uninstall.data.body"), Tr.T("uninstall.data.action"))) return false;

        var profile = ctx.Config.Profile;
        await WidgetChannel.SendAsync(profile, "--quit");
        await WaitForWidgetExit(TimeSpan.FromSeconds(5));
        Installation.RemoveStartupAndShortcuts();
        if (deleteData)
        {
            if (ctx.Window is SettingsWindow window) window.StopWatching();
            ctx.Config.Dispose();
            await DeleteFolder(profile);
        }
        // Update.exe runs the widget's uninstall hook, stops whatever still runs from the install folder (this window
        // included), deletes the folder and the Installed apps entry
        Process.Start(new ProcessStartInfo(updateExe) { UseShellExecute = false, ArgumentList = { "--uninstall", "--silent" } })?.Dispose();
        Application.Current.Shutdown();
        return true;
    }

    private static async Task WaitForWidgetExit(TimeSpan limit)
    {
        var root = Installation.Root!;
        var deadline = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < deadline)
        {
            var running = Process.GetProcessesByName("GlassWeather.Widget").Where(p => FromRoot(p, root)).ToArray();
            foreach (var p in running) p.Dispose();
            if (running.Length == 0) return;
            await Task.Delay(100);
        }
    }

    private static bool FromRoot(Process process, string root)
    {
        try { return process.MainModule?.FileName.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    // a file the widget or Windows Search still holds for a moment: a few tries, then whatever is left stays
    private static async Task DeleteFolder(string folder)
    {
        for (var attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(200); }
        }
    }
}
