// dotnet run --project native/tools/settings-shot -- --profile=<copy of a profile> --shot=<file.png> [--page=locations|sources|appearance|general|about] [--lang=en] [--width=860] [--scale=1]
//     [--confirm=<title key>,<message key>,<action key>]   open the window's confirmation dialog (string keys) and
//                                                            render the window at its own size, 860×640
//     [--confirm=<title key>,<message key>,<action key>,<option key>]   the same dialog with a check box
//     [--edit=<qw|owm|tio|wapi>]   sources page: open that API platform's key editor
//     [--click=<string key>]   press the button with that label and let its animation finish first
//     [--installed]   show the rows of a setup install (updates on About, uninstall on General)
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassWeather.Core.Storage;

static class Program
{
    static Button? Find(DependencyObject at, Func<Button, bool> match)
    {
        if (at is Button b && match(b)) return b;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
            if (Find(VisualTreeHelper.GetChild(at, i), match) is { } found) return found;
        return null;
    }

    [STAThread]
    static int Main(string[] args)
    {
        string Arg(string k) => args.FirstOrDefault(a => a.StartsWith(k + "="))?[(k.Length + 1)..] ?? "";
        var profile = Arg("--profile"); var shot = Arg("--shot");
        var page = Arg("--page") is { Length: > 0 } p ? p : "locations";
        var lang = Arg("--lang") is { Length: > 0 } l ? l : null;
        var width = int.TryParse(Arg("--width"), out var w) ? w : 860;
        var scale = int.TryParse(Arg("--scale"), out var s) ? s : 1;
        using var config = ConfigStore.OpenAsync(profile, cleanTemps: false).GetAwaiter().GetResult();
        var app = new Application();
        if (args.Contains("--installed"))
            Assembly.Load("GlassWeather.Settings").GetType("GlassWeather.Settings.AppInstall", true)!.GetProperty("Kind")!
                .SetValue(null, InstallKind.Installed);
        var type = Assembly.Load("GlassWeather.Settings").GetType("GlassWeather.Settings.SettingsWindow", true)!;
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [config, true, page, lang], null)!;
        // render the whole client area at the full page height, on the window's own background; the content stays inside
        // the window (not shown) because its styles and brushes live in the window's resources
        var confirm = Arg("--confirm").Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (confirm.Length >= 3)
            type.GetMethod(confirm.Length >= 4 ? "ConfirmOption" : "Confirm", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window,
                confirm.Take(4).Select(k => (object)GlassWeather.Core.Text.Tr.T(k)).ToArray());
        if (Arg("--edit") is { Length: > 0 } edit && type.GetField("pages", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)
                is System.Collections.IDictionary pages && pages["sources"] is { } sources)
            sources.GetType().GetMethod("EditPlatform", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sources, [edit]);
        var root = (FrameworkElement)window.Content;
        window.Content = null;
        var host = new Border { Child = root };
        window.Content = host;
        void Layout(out double height)
        {
            host.Measure(new Size(width, confirm.Length >= 3 ? 640 : double.PositiveInfinity));
            height = confirm.Length >= 3 ? 640 : Math.Max(480, Math.Ceiling(host.DesiredSize.Height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();
        }
        Layout(out var height);
        // let loaded handlers (placeholders) run
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        Layout(out height);
        if (Arg("--click") is { Length: > 0 } click)
        {
            var label = GlassWeather.Core.Text.Tr.T(click);
            var button = Find(host, b => b.ActualHeight > 0 && Equals(b.Content, label))!;
            // through the dispatcher, like a real click, so that awaits in the handler come back to this thread
            _ = button.Dispatcher.BeginInvoke(() => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)));
            var wait = new System.Windows.Threading.DispatcherFrame();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => { timer.Stop(); wait.Continue = false; };
            timer.Start();
            System.Windows.Threading.Dispatcher.PushFrame(wait);
            Layout(out height);
        }
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle(window.TryFindResource("Fallback") as Brush ?? Brushes.WhiteSmoke, null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width * scale, (int)height * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(background);
        bitmap.Render(host);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shot))!);
        using (var file = File.Create(shot)) png.Save(file);
        Console.WriteLine($"settings {page} {lang ?? "config"} {width}x{height} -> {shot}");
        return 0;
    }
}
