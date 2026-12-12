using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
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
    private readonly StackPanel nav = new();
    private readonly Canvas navOverlay = new() { IsHitTestVisible = false };
    private readonly Border indicator = new() { Width = 3, Height = IndicatorHeight, CornerRadius = Radii.NavIndicator, Visibility = Visibility.Hidden };
    private const double IndicatorHeight = 16;
    private readonly ScrollViewer scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel content = new() { MaxWidth = 720, Margin = new(28, 24, 28, 40) };
    private readonly Border banner = new() { Padding = new(12, 10, 12, 10), Margin = new(0, 0, 0, 14), CornerRadius = Radii.Card, BorderThickness = new(1) };
    private readonly TextBlock bannerText = Ui.Wrap("", Ramp.Body);
    private readonly ContentControl pageHost = new();
    private readonly Grid dialogLayer = new() { Visibility = Visibility.Collapsed };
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
        FontSize = Ramp.Body;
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
        // the navigation and, over it, the selected-page bar
        var navHost = new Grid();
        navHost.Children.Add(nav);
        navHost.Children.Add(navOverlay);
        navOverlay.Children.Add(indicator);
        indicator.SetResourceReference(Border.BackgroundProperty, "Accent");
        Ui.Put(root, navHost, 0, new(8, 12, 8, 12));
        Ui.Put(root, scroller, 1, new(0));
        Grid.SetColumnSpan(dialogLayer, 2);
        dialogLayer.SetResourceReference(Panel.BackgroundProperty, "Scrim");
        root.Children.Add(dialogLayer);
        Content = root;

        ctx.ShowError = message => ShowBanner(message, error: true);
        ctx.Confirmer = Confirm;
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
        FontFamily = new FontFamily(UiFonts.WpfStack(UiFonts.Text, lang));
        Resources["SmallFont"] = new FontFamily(UiFonts.WpfStack(UiFonts.Small, lang));
        Resources["TextFont"] = FontFamily;
        Resources["DisplayFont"] = new FontFamily(UiFonts.WpfStack(UiFonts.Display, lang));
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
            // build the page first, so building it does not eat the first frames of the slide
            item.Checked += (_, _) => { Show(target); MoveIndicator(item, animate: true); };
            nav.Children.Add(item);
        }
        RenderBanner();
        Show(current);
        // place the bar once the items have their positions
        Dispatcher.BeginInvoke(() =>
        {
            if (nav.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) is { } selected) MoveIndicator(selected, animate: false);
        }, DispatcherPriority.Loaded);
    }

    // The bar sits vertically centred on the item. Moving, the leading end goes first and the bar stretches on the way
    // (Motion.NavLead / NavTrail of the distance at the halfway point), then it settles at its own length.
    private void MoveIndicator(FrameworkElement item, bool animate)
    {
        var to = item.TranslatePoint(new Point(0, 0), navOverlay).Y + (item.ActualHeight - IndicatorHeight) / 2;
        var from = Canvas.GetTop(indicator);
        indicator.Visibility = Visibility.Visible;
        if (!animate || double.IsNaN(from) || from == to || !SystemParameters.ClientAreaAnimation)
        {
            indicator.BeginAnimation(Canvas.TopProperty, null);
            indicator.BeginAnimation(HeightProperty, null);
            Canvas.SetTop(indicator, to);
            indicator.Height = IndicatorHeight;
            return;
        }
        var d = to - from;
        var down = d > 0;
        var lead = from + (down ? IndicatorHeight : 0) + d * Motion.NavLead;   // leading end at halfway
        var trail = from + (down ? 0 : IndicatorHeight) + d * Motion.NavTrail; // trailing end at halfway
        var midTop = Math.Min(lead, trail);
        var midHeight = Math.Abs(lead - trail);
        var half = KeyTime.FromTimeSpan(Motion.NavIndicator / 2);
        var end = KeyTime.FromTimeSpan(Motion.NavIndicator);
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        DoubleAnimationUsingKeyFrames Frames(double start, double mid, double stop) => new()
        {
            KeyFrames =
            {
                new EasingDoubleKeyFrame(start, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                new EasingDoubleKeyFrame(mid, half, ease),
                new EasingDoubleKeyFrame(stop, end, ease),
            },
        };
        // starts from where the bar is now, also halfway through a previous slide; the animations hold their end values
        // (the base values stay put, so no frame shows the bar at the end before it starts moving)
        var startTop = Canvas.GetTop(indicator);
        var startHeight = indicator.ActualHeight > 0 ? indicator.ActualHeight : IndicatorHeight;
        indicator.BeginAnimation(Canvas.TopProperty, Frames(startTop, midTop, to));
        indicator.BeginAnimation(HeightProperty, Frames(startHeight, midHeight, IndicatorHeight));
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

    // A confirmation inside the window in the settings style, not a system message box: the window dims, a card shows a
    // title, the message, the action and Cancel. Cancel is the blue button and has the focus, so Enter does not confirm by
    // accident; the action is a plain button. Esc cancels.
    // Clicking the dimmed area does nothing: one of the two buttons has to be chosen.
    private Task<bool> Confirm(string title, string message, string action)
    {
        var done = new TaskCompletionSource<bool>();
        var previous = Keyboard.FocusedElement as IInputElement;
        var ok = new Button { Content = action, MinWidth = 96 };
        var cancel = new Button { Content = Tr.T("common.cancel"), MinWidth = 96, Margin = new(8, 0, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 24, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var heading = new TextBlock { Text = title, FontSize = Ramp.Subtitle, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        var body = new StackPanel();
        body.Children.Add(heading);
        body.Children.Add(Ui.Wrap(message, Ramp.Body, "Fg", new(0, 12, 0, 0)));
        body.Children.Add(buttons);

        var card = new Border
        {
            Width = 420, Padding = new(24, 22, 24, 22), CornerRadius = Radii.Card, BorderThickness = new(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Opacity = .3 }
        };
        card.SetResourceReference(Border.BackgroundProperty, "Menu");
        card.SetResourceReference(Border.BorderBrushProperty, "MenuLine");
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);

        EventHandler? closed = null;
        void Close(bool result)
        {
            if (done.Task.IsCompleted) return;
            Closed -= closed;
            dialogLayer.Children.Clear();
            dialogLayer.Visibility = Visibility.Collapsed;
            previous?.Focus();
            done.SetResult(result);
        }
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        card.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(false); } };
        closed = (_, _) => Close(false);
        Closed += closed;

        dialogLayer.Children.Clear();
        dialogLayer.Children.Add(card);
        dialogLayer.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() => cancel.Focus(), DispatcherPriority.Input);
        return done.Task;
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
