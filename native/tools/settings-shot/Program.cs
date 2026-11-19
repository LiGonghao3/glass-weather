// dotnet run --project native/tools/settings-shot -- --profile=<copy of a profile> --shot=<file.png> [--width=680]
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassWeather.Core.Storage;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string Arg(string k) => args.FirstOrDefault(a => a.StartsWith(k + "="))?[(k.Length + 1)..] ?? "";
        var profile = Arg("--profile"); var shot = Arg("--shot");
        var width = int.TryParse(Arg("--width"), out var w) ? w : 680;
        using var config = ConfigStore.OpenAsync(profile, cleanTemps: false).GetAwaiter().GetResult();
        var app = new Application();
        var type = Assembly.Load("GlassWeather.Settings").GetType("GlassWeather.Settings.SettingsWindow", true)!;
        var window = (Window)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [config, true], null)!;
        // render the scrollable page itself at full height, on the window's own background
        // keep the page inside the window (not shown): its styles and brushes live in the window's resources
        var page = (FrameworkElement)(window.Content is ScrollViewer sv ? sv.Content : window.Content);
        // a plain wrapper keeps the page's own margins in the picture (a VisualBrush drops them)
        var host = new Border();
        if (window.Content is ScrollViewer scroller) scroller.Content = null;
        window.Content = host;
        host.Child = page;
        page = host;
        page.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Ceiling(page.DesiredSize.Height);
        page.Arrange(new Rect(0, 0, width, height));
        page.UpdateLayout();
        // let data-bound bits (weather cache) load
        var frame = new System.Windows.Threading.DispatcherFrame();
        _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        page.Measure(new Size(width, double.PositiveInfinity));
        height = Math.Ceiling(page.DesiredSize.Height);
        page.Arrange(new Rect(0, 0, width, height));
        page.UpdateLayout();
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            // the window's "Fallback" brush (what Win10 shows; Mica on Win11 is close to it)
            dc.DrawRectangle(window.TryFindResource("Fallback") as Brush ?? Brushes.WhiteSmoke, null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(background);
        bitmap.Render(page);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shot))!);
        using (var file = File.Create(shot)) png.Save(file);
        Console.WriteLine($"settings {width}x{height} -> {shot}");
        return 0;
    }
}
