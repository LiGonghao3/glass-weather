using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;
using GlassWeather.Settings.Pages;

namespace GlassWeather.Settings;

// The settings window: a navigation column and one page at a time (docs/settings-i18n.md sections 3–4).
// Texts come from GlassWeather.Core/Text/strings; the window rebuilds itself when the language changes.
internal sealed class SettingsWindow : Window
{
    private static readonly (string Id, string Glyph)[] Nav =
        [("locations", ""), ("sources", ""), ("appearance", ""), ("general", ""), ("about", "")];

    private readonly SettingsContext ctx;
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly Dictionary<string, Page> pages = [];
    private readonly StackPanel nav = new() { Margin = new(8, 12, 8, 12) };
    private readonly ScrollViewer scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel content = new() { MaxWidth = 720, Margin = new(28, 24, 28, 40) };
    private readonly Border banner = new() { Padding = new(12, 10, 12, 10), Margin = new(0, 0, 0, 14), CornerRadius = new(8), BorderThickness = new(1) };
    private readonly TextBlock bannerText = Ui.Wrap("", 12.5);
    private readonly ContentControl pageHost = new();
    private string current = "locations";

    public SettingsWindow(ConfigStore config, bool offscreen = false, string? page = null, string? language = null)
    {
        ctx = new SettingsContext(config, offscreen, this);
        Tr.Use(language ?? config.Data.Text("language"));
        if (page != null && Nav.Any(n => n.Id == page)) current = page;
        Width = 860; Height = 640; MinWidth = 640; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GlassWeather.Settings;component/SettingsTheme.xaml") });
        var dark = SettingsTheme.Dark;
        SettingsTheme.Apply(Resources, dark);
        SetResourceReference(BackgroundProperty, "Fallback");
        SetResourceReference(ForegroundProperty, "Fg");
        FontSize = 13.5;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SourceInitialized += (_, _) => SettingsTheme.UseBackdrop(this, dark);

        banner.SetResourceReference(Border.BackgroundProperty, "BannerBg");
        banner.SetResourceReference(Border.BorderBrushProperty, "BannerLine");
        banner.Child = bannerText;
        content.Children.Add(banner);
        content.Children.Add(pageHost);
        scroller.Content = content;

        var root = new Grid();
        root.ColumnDefinitions.Add(new() { Width = new(200) });
        root.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Ui.Put(root, nav, 0, nav.Margin);
        Ui.Put(root, scroller, 1, new(0));
        Content = root;

        ctx.ShowError = message => ShowBanner(message, error: true);
        ctx.Saved += AfterSave;
        ctx.LoadCache();
        Rebuild();

        if (!offscreen && Directory.Exists(config.Profile))
        {
            // weather updates from the widget, and toggles changed from the tray or the card
            Watch("weather-cache.json", () => { ctx.LoadCache(); if (pages.TryGetValue(current, out var p)) p.CacheChanged(); return Task.CompletedTask; });
            Watch("config.json", async () => { await config.ReloadAsync(ctx.Token); AfterSave(); });
        }
        Closed += (_, _) => { foreach (var w in watchers) w.Dispose(); ctx.Dispose(); };
    }

    private void AfterSave()
    {
        if (!ctx.Offscreen && Tr.Use(ctx.Cfg.Text("language"))) { Rebuild(); return; }
        RenderBanner();
        if (pages.TryGetValue(current, out var page)) page.Render();
    }

    // Everything that carries text is rebuilt from scratch when the language changes.
    private void Rebuild()
    {
        var lang = Tr.Current;
        Title = Tr.T("app.settingsTitle");
        Language = XmlLanguage.GetLanguage(lang.Culture);
        FontFamily = new FontFamily($"Segoe UI Variable Text, Segoe UI, {lang.Fonts}");
        Resources["TextFont"] = FontFamily;
        Resources["DisplayFont"] = new FontFamily($"Segoe UI Variable Display, Segoe UI, {lang.Fonts}");
        pages.Clear();
        nav.Children.Clear();
        foreach (var (id, glyph) in Nav)
        {
            var item = new RadioButton { Style = (Style)FindResource("NavItem"), GroupName = "nav", IsChecked = id == current, Tag = glyph };
            item.Content = id switch
            {
                "locations" => Tr.T("page.locations"), "sources" => Tr.T("page.sources"), "appearance" => Tr.T("page.appearance"),
                "general" => Tr.T("page.general"), _ => Tr.T("page.about"),
            };
            var target = id;
            item.Checked += (_, _) => Show(target);
            nav.Children.Add(item);
        }
        RenderBanner();
        Show(current);
    }

    private void Show(string id)
    {
        current = id;
        if (!pages.TryGetValue(id, out var page))
        {
            page = id switch
            {
                "locations" => new LocationsPage(ctx), "sources" => new SourcesPage(ctx), "appearance" => new AppearancePage(ctx),
                "general" => new GeneralPage(ctx), _ => new AboutPage(ctx),
            };
            pages[id] = page;
        }
        else page.Render();
        pageHost.Content = page.View;
        scroller.ScrollToTop();
    }

    private void RenderBanner()
    {
        var msg = ctx.Config.Recovered switch
        {
            "backup" => Tr.T("banner.backup"),
            "defaults" => Tr.T("banner.defaults"),
            _ => "",
        };
        ShowBanner(msg, error: false);
    }

    private void ShowBanner(string message, bool error)
    {
        bannerText.Text = message;
        bannerText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Err" : "Fg");
        banner.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Watch(string file, Func<Task> onChange)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += async (_, _) => { timer.Stop(); await ctx.Safe(onChange); };
        var w = new FileSystemWatcher(ctx.Config.Profile, file) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        void Changed(object? _, FileSystemEventArgs __) => Dispatcher.BeginInvoke(() => { timer.Stop(); timer.Start(); });
        w.Changed += Changed; w.Created += Changed; w.Renamed += (s, e) => Changed(s, e);
        w.EnableRaisingEvents = true;
        watchers.Add(w);
    }
}
